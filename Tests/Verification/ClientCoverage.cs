using System.Net;
using System.Text;
using ShiroBot.TgOfficialAdapter;

/// <summary>真实格式的 Token（含冒号）、自建 API 地址与代理设置。</summary>
internal static class ClientCoverage
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        var handler = new UriRecorder();
        const string token = "9239778336:AAFq-Example_Token";
        using (var client = new TelegramClient(token, handler: handler))
        {
            await client.CallAsync<System.Text.Json.JsonElement>("getMe");
            Check(handler.Last?.AbsoluteUri == $"https://api.telegram.org/bot{token}/getMe",
                "Token with a colon must stay in the path: " + handler.Last);
            Check(client.GetFileDownloadUrl("photos/a.jpg") == $"https://api.telegram.org/file/bot{token}/photos/a.jpg",
                "File download URL is wrong.");
        }
        using (var client = new TelegramClient(" " + token + " ", "http://127.0.0.1:8081/custom/", handler))
        {
            await client.CallAsync<System.Text.Json.JsonElement>("getMe");
            Check(handler.Last?.AbsoluteUri == $"http://127.0.0.1:8081/custom/bot{token}/getMe", "Custom API root or token trimming lost.");
        }

        // 纯文本发送不能带显式 null 参数（Telegram 拒绝 "parse_mode": null）。
        using (var client = new TelegramClient(token, handler: handler))
        {
            var messages = new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(client);
            await messages.SendMessageAsync(new ShiroBot.SDK.Models.Channel("-1004332876562", ShiroBot.SDK.Models.ChannelType.Group),
                [new ShiroBot.SDK.Models.TextSegment("status")]);
            using var body = System.Text.Json.JsonDocument.Parse(handler.Body!);
            var nulls = body.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Null)
                .Select(p => p.Name).ToArray();
            Check(handler.Last!.AbsolutePath.EndsWith("/sendMessage") && nulls.Length == 0
                  && body.RootElement.GetProperty("text").GetString() == "status",
                "sendMessage sent explicit nulls: " + string.Join(", ", nulls));
        }

        // 错误参数保留限流等待时间与迁移后的 chat_id。
        using (var client = new TelegramClient(token, handler: new ErrorHandler()))
        {
            try
            {
                await client.InvokeAsync("sendMessage", new System.Text.Json.Nodes.JsonObject { ["chat_id"] = 1, ["text"] = "x" });
                throw new Exception("Bot API error ignored.");
            }
            catch (TelegramApiException error)
            {
                Check(error.ErrorCode == 429 && error.RetryAfter == TimeSpan.FromSeconds(3) && error.MigrateToChatId == -1001,
                    "Bot API error parameters lost.");
            }
        }

        // 长轮询订阅全部 Update 种类，原始 Update 先于 SDK 事件触发。
        var polling = new UriRecorder();
        using (var client = new TelegramClient(token, handler: polling))
        {
            using var stop = new CancellationTokenSource();
            string? raw = null;
            client.RawUpdateReceived += update => { raw = update.GetRawText(); stop.Cancel(); return Task.CompletedTask; };
            try { await client.RunLongPollingAsync(stop.Token); }
            catch (OperationCanceledException) { }
            using var request = System.Text.Json.JsonDocument.Parse(polling.Body!);
            var allowed = request.RootElement.GetProperty("allowed_updates").EnumerateArray().Select(u => u.GetString()).ToArray();
            Check(allowed.Length == TelegramClient.UpdateTypes.Count && allowed.Contains("widget_query") && allowed.Contains("business_message")
                  && raw?.Contains("\"update_id\":9") == true, "Polling does not subscribe to every update kind.");
        }

        await LargeFilesAsync(token);
        await LocalServerFilesAsync(token);
        await RateLimitAsync(token);

        var proxy = TelegramClient.CreateProxy("socks5://user:p%40ss@127.0.0.1:7891")!;
        var credentials = (NetworkCredential)proxy.Credentials!;
        Check(proxy.Address!.AbsoluteUri == "socks5://127.0.0.1:7891/" && credentials.UserName == "user" && credentials.Password == "p@ss",
            "SOCKS proxy with credentials not parsed.");
        Check(TelegramClient.CreateProxy("http://127.0.0.1:7890")!.Address!.Port == 7890 && TelegramClient.CreateProxy("  ") is null,
            "HTTP proxy or empty proxy wrong.");
        foreach (var bad in new[] { "127.0.0.1:7890", "ftp://proxy", "socks5://" })
        {
            try { TelegramClient.CreateProxy(bad); throw new Exception("Invalid proxy accepted: " + bad); }
            catch (ArgumentException) { }
        }
        try { using var _ = new TelegramClient("bad token/with space"); throw new Exception("Malformed token accepted."); }
        catch (ArgumentException) { }
        Console.WriteLine("Telegram client: real token URLs, custom API root and proxy settings verified.");
    }

    /// <summary>官方服务器拒绝超过 50 MB 的文件；自建服务器流式上传本地大文件，远程大文件经临时文件上传后删除。</summary>
    private static async Task LargeFilesAsync(string token)
    {
        const long size = 60L * 1024 * 1024;
        var path = Path.Combine(Path.GetTempPath(), "shirobot-verify-" + Guid.NewGuid().ToString("N") + ".mp4");
        await using (var file = File.Create(path)) file.SetLength(size);
        try
        {
            var video = new ShiroBot.SDK.Models.VideoSegment(path);
            var channel = new ShiroBot.SDK.Models.Channel("-100", ShiroBot.SDK.Models.ChannelType.Group);

            using (var official = new TelegramClient(token, handler: new UploadCounter(0)))
            {
                try
                {
                    await new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(official).SendMessageAsync(channel, [video]);
                    throw new Exception("60 MB upload accepted by the official server.");
                }
                catch (NotSupportedException error)
                {
                    Check(error.Message.Contains("60 MB") && error.Message.Contains("API Base URL"), "Oversize message is not actionable: " + error.Message);
                }
            }

            var local = new UploadCounter(size);
            using (var client = new TelegramClient(token, "http://127.0.0.1:8081", local))
                await new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(client).SendMessageAsync(channel, [video]);
            Check(local.UploadedBytes >= size && local.Methods.Contains("sendVideo"), "Large local file not uploaded to the local server.");

            var temporaryBefore = Directory.GetFiles(Path.GetTempPath(), "shirobot-telegram-*").Length;
            var remote = new UploadCounter(size);
            using (var client = new TelegramClient(token, "http://127.0.0.1:8081", remote))
                await new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(client).SendMessageAsync(channel,
                    [new ShiroBot.SDK.Models.VideoSegment("https://cdn.example/big.mp4")]);
            Check(remote.UploadedBytes >= size, "Large remote file not uploaded.");
            Check(Directory.GetFiles(Path.GetTempPath(), "shirobot-telegram-*").Length == temporaryBefore, "Temporary download not deleted.");
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    ///     --local 模式的 getFile 返回服务器绝对路径：本机可读时解析为 file://，按目录对应关系换成本机路径，读不到时仍给下载链接；
    ///     Model 接口的 HTTP 资源由适配器下载后上传，不交给 Telegram 拉取。
    /// </summary>
    private static async Task LocalServerFilesAsync(string token)
    {
        var root = Path.Combine(Path.GetTempPath(), "shirobot-verify-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, token, "videos", "file_0.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "video");
        try
        {
            using (var client = new TelegramClient(token, "http://127.0.0.1:8081", new UploadCounter(0)))
            {
                Check(client.ResolveFileLocation("videos/file_0.mp4") == $"http://127.0.0.1:8081/file/bot{token}/videos/file_0.mp4",
                    "Relative file_path must stay a download link.");
                Check(client.ResolveFileLocation(file) == new Uri(file).AbsoluteUri, "Readable server path must become a file URI.");
                Check(client.ResolveFileLocation("/var/lib/telegram-bot-api/x.mp4") ==
                      $"http://127.0.0.1:8081/file/bot{token}/var/lib/telegram-bot-api/x.mp4", "Unreadable server path must fall back to a link.");
            }

            using (var mapped = new TelegramClient(token, "http://127.0.0.1:8081", new UploadCounter(0),
                       serverFileDirectory: "/var/lib/telegram-bot-api/", localFileDirectory: root))
                Check(mapped.ResolveFileLocation($"/var/lib/telegram-bot-api/{token}/videos/file_0.mp4") == new Uri(file).AbsoluteUri,
                    "Server directory not mapped to the local directory.");

            try
            {
                using var _ = new TelegramClient(token, serverFileDirectory: "/var/lib/telegram-bot-api");
                throw new Exception("Half a directory mapping accepted.");
            }
            catch (ArgumentException) { }

            var remote = new UploadCounter(1024);
            using (var client = new TelegramClient(token, "http://127.0.0.1:8081", remote))
            {
                var model = new ShiroBot.TgOfficialAdapter.Services.TelegramModelApi(client, new TelegramMapper());
                await model.SendAsync(new ShiroBot.SDK.Models.Channel("-100", ShiroBot.SDK.Models.ChannelType.Group),
                    new ShiroBot.Model.Telegram.TelegramStickerContent("https://cdn.example/sticker.webp"));
            }
            Check(remote.UploadedBytes >= 1024 && remote.Methods.Contains("sendSticker"), "Model HTTP resource was not downloaded and uploaded.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
        Console.WriteLine("Telegram local server: file paths, directory mapping and Model HTTP uploads verified.");
    }

    /// <summary>429 按 retry_after 等待后重发（含文件上传，重发完整内容）；等待过长或次数用尽时把错误交给调用方；轮询失败指数退避。</summary>
    private static async Task RateLimitAsync(string token)
    {
        var channel = new ShiroBot.SDK.Models.Channel("-100", ShiroBot.SDK.Models.ChannelType.Group);
        var waits = new List<TimeSpan>();
        Task Record(TimeSpan wait, CancellationToken _) { waits.Add(wait); return Task.CompletedTask; }

        var limited = new RateLimited(2, 3);
        using (var client = new TelegramClient(token, handler: limited) { RateLimitDelay = Record })
            await new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(client).SendMessageAsync(channel,
                [new ShiroBot.SDK.Models.TextSegment("hi")]);
        Check(limited.Calls == 3 && waits.SequenceEqual([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3)]),
            $"429 not retried after retry_after: calls={limited.Calls}, waits={string.Join(",", waits)}");

        var path = Path.Combine(Path.GetTempPath(), "shirobot-verify-" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(path, new byte[4096]);
        try
        {
            var upload = new RateLimited(1, 1);
            using (var client = new TelegramClient(token, handler: upload) { RateLimitDelay = Record })
                await new ShiroBot.TgOfficialAdapter.Services.TelegramMessageService(client).SendMessageAsync(channel,
                    [new ShiroBot.SDK.Models.FileSegment(path)]);
            Check(upload.Calls == 2 && upload.BodyLengths.All(length => length > 4096) && upload.BodyLengths.Distinct().Count() == 1,
                "Upload retry did not resend the whole file: " + string.Join(",", upload.BodyLengths));
        }
        finally
        {
            File.Delete(path);
        }

        foreach (var (failures, retryAfter) in new[] { (int.MaxValue, 1), (1, 120) })
        {
            var rejected = new RateLimited(failures, retryAfter);
            waits.Clear();
            using var client = new TelegramClient(token, handler: rejected) { RateLimitDelay = Record };
            try
            {
                await client.CallAsync("getMe");
                throw new Exception("429 swallowed.");
            }
            catch (TelegramApiException error) when (error.ErrorCode == 429) { }
            Check(retryAfter > 60 ? rejected.Calls == 1 : rejected.Calls == 1 + TelegramClient.MaxRateLimitRetries,
                $"Wrong retry count for retry_after={retryAfter}: {rejected.Calls}");
        }

        var generic = new InvalidOperationException();
        Check(BotApiRuntime.PollingRetryDelay(1, generic) == TimeSpan.FromSeconds(5)
              && BotApiRuntime.PollingRetryDelay(3, generic) == TimeSpan.FromSeconds(20)
              && BotApiRuntime.PollingRetryDelay(50, generic) == TimeSpan.FromMinutes(5)
              && BotApiRuntime.PollingRetryDelay(1, new TelegramApiException("getUpdates", 429, "Too Many Requests", 30)) == TimeSpan.FromSeconds(30),
            "Polling backoff is wrong.");
        Console.WriteLine("Telegram rate limits: 429 retries (including uploads), limits and polling backoff verified.");
    }

    /// <summary>前 <c>failures</c> 次返回 429，之后成功；记录每次请求体长度。</summary>
    private sealed class RateLimited(int failures, int retryAfter) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<long> BodyLengths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.Content is not null) BodyLengths.Add((await request.Content.ReadAsByteArrayAsync(token)).LongLength);
            return Calls <= failures
                ? new HttpResponseMessage((HttpStatusCode)429)
                {
                    Content = new StringContent($$$"""{"ok":false,"error_code":429,"description":"Too Many Requests: retry after {{{retryAfter}}}","parameters":{"retry_after":{{{retryAfter}}}}}""",
                        Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"result":{"message_id":1,"date":1,"chat":{"id":-100,"type":"supergroup"},"document":{"file_id":"f","file_unique_id":"u"}}}""",
                        Encoding.UTF8, "application/json")
                };
        }
    }

    /// <summary>为远程下载返回指定大小的内容，统计上传的字节数而不缓存请求体。</summary>
    private sealed class UploadCounter(long downloadSize) : HttpMessageHandler
    {
        public long UploadedBytes { get; private set; }
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "cdn.example")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ZeroStream(downloadSize)) };
            Methods.Add(request.RequestUri.Segments.Last());
            if (request.Content is not null)
            {
                await using var body = await request.Content.ReadAsStreamAsync(token);
                var buffer = new byte[81920];
                int count;
                while ((count = await body.ReadAsync(buffer, token)) != 0) UploadedBytes += count;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":1,"date":1,"chat":{"id":-100,"type":"supergroup"}}}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, read);
            _position += read;
            return read;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ErrorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"ok":false,"error_code":429,"description":"Too Many Requests","parameters":{"retry_after":3,"migrate_to_chat_id":-1001}}""",
                    Encoding.UTF8, "application/json")
            });
    }

    private sealed class UriRecorder : HttpMessageHandler
    {
        public Uri? Last { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Last = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            var path = request.RequestUri!.AbsolutePath;
            var result = path.EndsWith("/sendMessage")
                ? """{"message_id":1,"date":1,"chat":{"id":-1004332876562,"type":"supergroup"}}"""
                : path.EndsWith("/getUpdates")
                    ? """[{"update_id":9,"message":{"message_id":1,"date":1,"chat":{"id":1,"type":"private"},"text":"hi"}}]"""
                    : """{"id":1,"is_bot":true,"first_name":"Bot"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":" + result + "}", Encoding.UTF8, "application/json")
            };
        }
    }
}
