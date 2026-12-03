using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.Telegram.Model;

namespace ShiroBot.TgOfficialAdapter;

/// <summary>Telegram Bot API HTTP 客户端(长轮询接收 + 方法调用)。</summary>
public sealed class TelegramClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly HttpClient _uploads;
    private readonly HttpClient _downloads;
    private readonly string _token;
    private readonly Uri _apiRoot;
    private readonly string? _serverFileDirectory;
    private readonly string? _localFileDirectory;
    private long _updateOffset;

    public event Func<TgUpdate, Task>? UpdateReceived;

    /// <summary>每个 Update 的原始 JSON，先于 <see cref="UpdateReceived"/> 触发。</summary>
    public event Func<JsonElement, Task>? RawUpdateReceived;

    /// <param name="proxy">代理地址，支持 http、https、socks4、socks4a、socks5，可带 user:password@；留空使用系统代理设置。</param>
    /// <param name="serverFileDirectory">自建 Bot API Server 的数据目录（--dir），getFile 返回的绝对路径以它开头。</param>
    /// <param name="localFileDirectory">本机访问同一目录的路径，与 <paramref name="serverFileDirectory"/> 一起把服务器路径换成本机路径。</param>
    public TelegramClient(string token, string? apiBaseUrl = null, HttpMessageHandler? handler = null, string? proxy = null,
        string? serverFileDirectory = null, string? localFileDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        token = token.Trim();
        if (token.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#'))
            throw new ArgumentException("Bot Token 格式不正确，应形如 123456789:AA…。", nameof(token));
        _token = token;
        if (!Uri.TryCreate((string.IsNullOrWhiteSpace(apiBaseUrl) ? "https://api.telegram.org" : apiBaseUrl.Trim().TrimEnd('/')) + "/",
                UriKind.Absolute, out var root) || root.Scheme is not ("https" or "http"))
            throw new ArgumentException("API Base URL 必须是 HTTP(S) 地址。", nameof(apiBaseUrl));
        _apiRoot = root;
        var webProxy = CreateProxy(proxy);
        _http = handler is null ? new HttpClient(CreateHandler(webProxy)) : new HttpClient(handler, disposeHandler: false);
        // Token 含冒号：用字符串拼接，作为相对 URI 时 "bot123:AA…" 会被当成 URI scheme。
        _http.BaseAddress = new Uri(_apiRoot.AbsoluteUri + "bot" + token + "/");
        _http.Timeout = TimeSpan.FromSeconds(120);
        // 上传可达 2000 MB，耗时取决于带宽：不设总超时，由调用方的取消令牌控制。
        _uploads = handler is null ? new HttpClient(CreateHandler(webProxy)) : new HttpClient(handler, disposeHandler: false);
        _uploads.BaseAddress = _http.BaseAddress;
        _uploads.Timeout = Timeout.InfiniteTimeSpan;
        _serverFileDirectory = NormalizeDirectory(serverFileDirectory);
        _localFileDirectory = NormalizeDirectory(localFileDirectory);
        if ((_serverFileDirectory is null) != (_localFileDirectory is null))
            throw new ArgumentException("Bot API Server 文件目录和本机对应目录需要同时填写或同时留空。", nameof(localFileDirectory));
        _downloads = handler is null ? new HttpClient(CreateHandler(webProxy)) : new HttpClient(handler, disposeHandler: false);
        _downloads.Timeout = TimeSpan.FromMinutes(2);
    }

    /// <summary>上传上限：官方服务器 50 MB，自建 Bot API Server 2000 MB。</summary>
    internal long MaxUploadBytes => _apiRoot.Host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase)
        ? ResourceReader.OfficialMaxBytes
        : ResourceReader.LocalServerMaxBytes;

    /// <summary>getFile 的下载上限：官方服务器 20 MB，自建 Bot API Server 2000 MB。</summary>
    internal long MaxDownloadBytes => MaxUploadBytes == ResourceReader.OfficialMaxBytes
        ? 20L * 1024 * 1024
        : ResourceReader.LocalServerMaxBytes;

    /// <summary>下载资源使用的客户端，与 Bot API 使用同一代理。</summary>
    internal HttpClient Downloads => _downloads;

    public static WebProxy? CreateProxy(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return null;
        if (!Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5") || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("代理地址格式不正确，例如 http://127.0.0.1:7890 或 socks5://127.0.0.1:7891。", nameof(proxy));
        var webProxy = new WebProxy(new UriBuilder(uri) { UserName = "", Password = "" }.Uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            webProxy.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        return webProxy;
    }

    private static SocketsHttpHandler CreateHandler(WebProxy? proxy) => proxy is null
        ? new SocketsHttpHandler()
        : new SocketsHttpHandler { Proxy = proxy, UseProxy = true };

    public void Dispose()
    {
        _http.Dispose();
        _uploads.Dispose();
        _downloads.Dispose();
    }

    public string GetFileDownloadUrl(string filePath) =>
        new Uri(_apiRoot.AbsoluteUri + "file/bot" + _token + "/" + filePath.TrimStart('/')).AbsoluteUri;

    /// <summary>
    ///     getFile 返回的 file_path 转为资源地址。官方服务器返回相对路径，用下载链接；自建服务器 --local 模式返回服务器上的绝对路径，
    ///     按配置的目录对应关系换成本机路径，本机能读到时返回 file:// URI，否则仍返回下载链接（例如由反向代理提供文件下载）。
    /// </summary>
    public string ResolveFileLocation(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!filePath.StartsWith('/') && !Path.IsPathFullyQualified(filePath)) return GetFileDownloadUrl(filePath);
        var local = filePath;
        if (_serverFileDirectory is not null && _localFileDirectory is not null)
        {
            var normalized = filePath.Replace('\\', '/');
            if (normalized.StartsWith(_serverFileDirectory + "/", StringComparison.Ordinal))
                local = Path.Combine(_localFileDirectory, normalized[(_serverFileDirectory.Length + 1)..]);
        }
        return File.Exists(local) ? new Uri(Path.GetFullPath(local)).AbsoluteUri : GetFileDownloadUrl(filePath);
    }

    private static string? NormalizeDirectory(string? directory) =>
        string.IsNullOrWhiteSpace(directory) ? null : directory.Trim().Replace('\\', '/').TrimEnd('/');

    public async Task<T> CallAsync<T>(string method, object? payload = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // WhenWritingNull 不作用于字典条目；Telegram 会拒绝 "parse_mode": null 等显式 null 参数。
        if (payload is IEnumerable<KeyValuePair<string, object?>> entries)
            payload = entries.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value);
        var result = await SendAsync(method, _http,
            () => payload is null ? null : JsonContent.Create(payload, options: JsonOptions), [], cancellationToken);
        return result.Deserialize<T>(JsonOptions) ?? throw new TelegramApiException(method, null, "响应结果为空。");
    }

    internal async Task<T> CallMultipartAsync<T>(string method, IReadOnlyDictionary<string, object?> payload,
        string field, ResourceBytes file, CancellationToken token, ResourceBytes? thumbnail = null)
    {
        // 文件只打开一次：临时文件在流关闭时删除，重试时回到开头重新发送。
        var content = file.OpenRead();
        var thumbnailContent = thumbnail?.OpenRead();
        try
        {
            Stream[] streams = thumbnailContent is null ? [content] : [content, thumbnailContent];
            var result = await SendAsync(method, _uploads, () =>
            {
                var form = new MultipartFormDataContent();
                foreach (var (name, value) in payload)
                {
                    if (value is null || name == field) continue;
                    var text = value is string str ? str : JsonSerializer.Serialize(value, JsonOptions);
                    form.Add(new StringContent(text, Encoding.UTF8), name);
                }
                form.Add(new StreamContent(content, 81920), field, file.FileName);
                if (thumbnailContent is not null) form.Add(new StreamContent(thumbnailContent, 81920), "thumbnail", thumbnail!.FileName);
                return form;
            }, streams, token);
            return result.Deserialize<T>(JsonOptions) ?? throw new TelegramApiException(method, null, "响应结果为空。");
        }
        finally
        {
            await content.DisposeAsync();
            if (thumbnailContent is not null) await thumbnailContent.DisposeAsync();
        }
    }

    public Task CallAsync(string method, object? payload = null, CancellationToken cancellationToken = default) =>
        CallAsync<JsonElement>(method, payload, cancellationToken);

    /// <summary>Bot API 10.4 的全部 Update 种类，用于 getUpdates 的 allowed_updates。</summary>
    public static IReadOnlyList<string> UpdateTypes { get; } =
    [
        "message", "edited_message", "channel_post", "edited_channel_post", "business_connection", "business_message",
        "edited_business_message", "deleted_business_messages", "guest_message", "message_reaction", "message_reaction_count",
        "inline_query", "chosen_inline_result", "callback_query", "widget_query", "shared_widget_query", "shipping_query",
        "pre_checkout_query", "purchased_paid_media", "poll", "poll_answer", "my_chat_member", "chat_member",
        "chat_join_request", "chat_boost", "removed_chat_boost", "managed_bot", "subscription", "stopped_message_generation"
    ];

    /// <summary>
    ///     调用 Bot API 方法并返回原始 result。值为 null 的参数不发送；有上传文件时改用 multipart，
    ///     字符串参数原样发送，其他参数 JSON 序列化，嵌套对象中的文件以 attach://名称 引用。
    /// </summary>
    public async Task<JsonElement> InvokeAsync(string method, JsonObject? parameters, IReadOnlyList<TelegramUpload>? uploads = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var body = parameters is null ? new JsonObject() : WithoutNulls(parameters);
        if (uploads is not { Count: > 0 })
            return await SendAsync(method, _http,
                () => new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), [], cancellationToken);

        try
        {
            return await SendAsync(method, _uploads, () =>
            {
                var form = new MultipartFormDataContent();
                foreach (var (name, node) in body)
                {
                    var text = node is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String
                        ? scalar.GetValue<string>()
                        : node!.ToJsonString();
                    form.Add(new StringContent(text, Encoding.UTF8), name);
                }
                foreach (var upload in uploads)
                {
                    var part = new StreamContent(upload.Content);
                    part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    form.Add(part, upload.Name, upload.FileName);
                }
                return form;
            }, uploads.Select(upload => upload.Content).ToArray(), cancellationToken);
        }
        finally
        {
            // 与之前一样，上传结束后关闭调用方交来的流。
            foreach (var upload in uploads) await upload.Content.DisposeAsync();
        }
    }

    /// <summary>遇到限流（429）时最多重试的次数。</summary>
    internal const int MaxRateLimitRetries = 3;

    /// <summary>只在 retry_after 不超过这个时长时等待重试，更长的直接把错误交给调用方。</summary>
    internal static readonly TimeSpan MaxRateLimitWait = TimeSpan.FromSeconds(60);

    /// <summary>测试用：替换等待，默认 Task.Delay。</summary>
    internal Func<TimeSpan, CancellationToken, Task> RateLimitDelay { get; set; } = Task.Delay;

    /// <summary>
    ///     发送请求并读取 result。Telegram 返回 429 且 retry_after 不超过 <see cref="MaxRateLimitWait"/> 时，等待后重发，
    ///     最多 <see cref="MaxRateLimitRetries"/> 次；有上传的请求要求流可定位，重发前回到原位置。
    /// </summary>
    private async Task<JsonElement> SendAsync(string method, HttpClient http, Func<HttpContent?> createContent,
        IReadOnlyList<Stream> streams, CancellationToken token)
    {
        var starts = streams.Select(stream => stream.CanSeek ? stream.Position : -1).ToArray();
        for (var attempt = 0; ; attempt++)
        {
            // 请求体不随 HttpClient 释放；不在这里释放它，以免关闭需要重发的文件流（流由调用方关闭）。
            var content = createContent();
            try
            {
                using var response = content is null
                    ? await http.GetAsync(method, token)
                    : await http.PostAsync(method, content, token);
                return await ReadResultAsync(method, response, token);
            }
            catch (TelegramApiException error) when (error.ErrorCode == 429 && error.RetryAfter is { } wait
                                                     && wait <= MaxRateLimitWait && attempt < MaxRateLimitRetries
                                                     && starts.All(start => start >= 0))
            {
                await RateLimitDelay(wait, token);
                for (var i = 0; i < streams.Count; i++) streams[i].Position = starts[i];
            }
            finally
            {
                if (streams.Count == 0) content?.Dispose();
            }
        }
    }

    /// <summary>深拷贝并移除值为 null 的属性：Telegram 会拒绝显式 null 参数。</summary>
    private static JsonObject WithoutNulls(JsonObject source)
    {
        var result = new JsonObject();
        foreach (var (name, node) in source)
            if (node is not null) result[name] = Clean(node);
        return result;

        static JsonNode Clean(JsonNode node) => node switch
        {
            JsonObject child => WithoutNulls(child),
            JsonArray array => new JsonArray(array.Where(item => item is not null).Select(item => (JsonNode?)Clean(item!)).ToArray()),
            _ => node.DeepClone()
        };
    }

    private static async Task<JsonElement> ReadResultAsync(string method, HttpResponseMessage response, CancellationToken token)
    {
        JsonElement body;
        try
        {
            body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, token);
        }
        catch (JsonException)
        {
            throw new TelegramApiException(method, (int)response.StatusCode, $"HTTP {(int)response.StatusCode} 返回了非 JSON 响应。");
        }

        var isObject = body.ValueKind == JsonValueKind.Object;
        if (isObject && body.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && body.TryGetProperty("result", out var result))
            return result.Clone();

        int? code = isObject && body.TryGetProperty("error_code", out var errorCode) && errorCode.TryGetInt32(out var number)
            ? number : (int)response.StatusCode;
        var description = isObject && body.TryGetProperty("description", out var text) ? text.GetString() : response.ReasonPhrase;
        int? retryAfter = null;
        long? migrateTo = null;
        if (isObject && body.TryGetProperty("parameters", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            if (raw.TryGetProperty("retry_after", out var retry) && retry.TryGetInt32(out var seconds)) retryAfter = seconds;
            if (raw.TryGetProperty("migrate_to_chat_id", out var migrate) && migrate.TryGetInt64(out var chatId)) migrateTo = chatId;
        }
        throw new TelegramApiException(method, code, description, retryAfter, migrateTo);
    }

    /// <summary>getUpdates 长轮询循环。每收到一个 Update 依次触发 RawUpdateReceived 和 UpdateReceived。</summary>
    /// <param name="polled">每次 getUpdates 成功返回后调用，用于重置重连退避。</param>
    public async Task RunLongPollingAsync(CancellationToken cancellationToken, Action? polled = null)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var updates = await CallAsync<IReadOnlyList<JsonElement>>("getUpdates", new
            {
                offset = _updateOffset,
                timeout = 50,
                allowed_updates = UpdateTypes
            }, cancellationToken);
            polled?.Invoke();

            foreach (var raw in updates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var update = raw.Deserialize<TgUpdate>(JsonOptions)!;
                _updateOffset = Math.Max(_updateOffset, update.UpdateId + 1);

                if (RawUpdateReceived is { } rawHandlers)
                    foreach (var subscriber in rawHandlers.GetInvocationList().Cast<Func<JsonElement, Task>>())
                        await subscriber(raw);
                if (UpdateReceived is { } handlers)
                    foreach (var subscriber in handlers.GetInvocationList().Cast<Func<TgUpdate, Task>>())
                        await subscriber(update);
            }
        }
    }
}

/// <summary>上传到 Bot API 的文件；Name 为参数名或 attach:// 引用名，内容在请求发送时读取。</summary>
public sealed record TelegramUpload(string Name, string FileName, Stream Content);

/// <summary>Telegram Bot API 返回 ok=false 或非 JSON 响应。</summary>
public sealed class TelegramApiException(string method, int? errorCode, string? description, int? retryAfterSeconds = null,
    long? migrateToChatId = null)
    : InvalidOperationException($"Telegram API {method} 失败: [{errorCode}] {description}")
{
    public string Method { get; } = method;
    public int? ErrorCode { get; } = errorCode;
    public string? Description { get; } = description;

    /// <summary>触发限流时需要等待的时间。</summary>
    public TimeSpan? RetryAfter { get; } = retryAfterSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

    /// <summary>群组已升级为超级群组时的新 chat_id。</summary>
    public long? MigrateToChatId { get; } = migrateToChatId;
}
