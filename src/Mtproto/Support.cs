using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

internal sealed class BoundedCache<T>(int capacity = 4096)
{
    private readonly ConcurrentDictionary<string, T> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _keys = new();

    public void Set(string key, T value)
    {
        if (_values.TryAdd(key, value)) _keys.Enqueue(key);
        else _values[key] = value;
        while (_values.Count > capacity && _keys.TryDequeue(out var oldest)) _values.TryRemove(oldest, out _);
    }

    public bool TryGet(string key, out T value) => _values.TryGetValue(key, out value!);
    public void Clear() { _values.Clear(); _keys.Clear(); }
}

/// <summary>按钮 ID 与回调数据编码进 64 字节的 callback data，格式与 Bot API 适配器相同，插件保存的按钮在两种适配器间通用。</summary>
internal static class ButtonCodec
{
    public static string Encode(string id, string data) => "sb:" + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { id, data }))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static (string Id, string Data) Decode(string value)
    {
        if (value.StartsWith("sb:", StringComparison.Ordinal))
        {
            try
            {
                var text = value[3..].Replace('-', '+').Replace('_', '/');
                text = text.PadRight((text.Length + 3) / 4 * 4, '=');
                var pair = JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(text));
                if (pair is { Length: 2 } && pair.All(x => x is not null)) return (pair[0], pair[1]);
            }
            catch (Exception ex) when (ex is FormatException or JsonException) { }
        }
        return (value, value);
    }
}

/// <summary>要上传的资源：本地文件直接读取，远程和 base64 内容先写入临时文件（流关闭时删除）。</summary>
internal sealed class ResourceFile(string path, string fileName, long length, bool temporary)
{
    public string Path { get; } = path;
    public string FileName { get; } = fileName;
    public long Length { get; } = length;

    public Stream OpenRead() => new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
        FileOptions.Asynchronous | FileOptions.SequentialScan | (temporary ? FileOptions.DeleteOnClose : FileOptions.None));

    public ResourceFile WithFileName(string name) => new(Path, name, Length, temporary);

    /// <summary>不打开就丢弃时删除临时文件。</summary>
    public void Discard()
    {
        if (temporary) File.Delete(Path);
    }
}

internal static class ResourceReader
{
    /// <summary>MTProto 机器人单个文件的上传上限。</summary>
    public const long MaxBytes = 2000L * 1024 * 1024;

    public static void Validate(string uri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        if (System.IO.Path.IsPathFullyQualified(uri) || uri.StartsWith("data:", StringComparison.Ordinal)
            || uri.StartsWith("base64://", StringComparison.Ordinal)) return;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" or "file") return;
        throw new NotSupportedException("资源必须是 HTTP(S)、本地绝对路径、file URI、data URI 或 base64:// 数据。");
    }

    /// <summary>读取资源。文件名没有可识别的扩展名时（如 base64 数据），按文件头识别格式并补上扩展名，图片和视频才能按媒体发送。</summary>
    public static async Task<ResourceFile> ReadAsync(string uri, string? fileName, HttpClient downloads, CancellationToken token)
    {
        var file = await ReadCoreAsync(uri, fileName, downloads, token);
        if (MimeTypes.Of(file.FileName) != MimeTypes.Unknown) return file;
        string? extension;
        try { extension = await MimeTypes.SniffExtensionAsync(file.Path, token); }
        catch
        {
            file.Discard();
            throw;
        }
        if (extension is null) return file;
        var current = System.IO.Path.GetExtension(file.FileName);
        var name = current is "" or ".bin" ? System.IO.Path.ChangeExtension(file.FileName, extension) : file.FileName + extension;
        return file.WithFileName(name);
    }

    private static async Task<ResourceFile> ReadCoreAsync(string uri, string? fileName, HttpClient downloads, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Validate(uri);
        if (uri.StartsWith("data:", StringComparison.Ordinal) || uri.StartsWith("base64://", StringComparison.Ordinal))
        {
            var encoded = uri.StartsWith("base64://", StringComparison.Ordinal) ? uri[9..] : DataBody(uri);
            var bytes = Convert.FromBase64String(encoded);
            var temp = TempPath();
            await File.WriteAllBytesAsync(temp, bytes, token);
            return new ResourceFile(temp, SafeName(fileName ?? "upload.bin"), bytes.LongLength, true);
        }
        if (Uri.TryCreate(uri, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https")
        {
            using var response = await downloads.GetAsync(remote, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } announced && announced > MaxBytes) throw TooLarge(announced);
            var name = SafeName(fileName ?? response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? System.IO.Path.GetFileName(remote.LocalPath));
            var temp = TempPath();
            try
            {
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, token)) != 0)
                {
                    total += count;
                    if (total > MaxBytes) throw TooLarge(total);
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
                return new ResourceFile(temp, name, total, true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        var path = uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(uri).LocalPath : uri;
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("资源文件不存在。", path);
        if (info.Length > MaxBytes) throw TooLarge(info.Length);
        return new ResourceFile(info.FullName, SafeName(fileName ?? info.Name), info.Length, false);
    }

    private static string TempPath() => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "shirobot-mtproto-" + Guid.NewGuid().ToString("N"));

    private static NotSupportedException TooLarge(long size) =>
        new($"文件 {(size / 1024d / 1024d):0.#} MB 超过 Telegram 机器人的 2000 MB 上传上限。");

    private static string DataBody(string uri)
    {
        var comma = uri.IndexOf(',');
        if (comma < 0 || !uri[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("data URI 必须使用 base64 编码。");
        return uri[(comma + 1)..];
    }

    internal static string SafeName(string? name)
    {
        name = System.IO.Path.GetFileName((name ?? "").Replace('\\', '/')).Replace("\r", "").Replace("\n", "");
        return string.IsNullOrWhiteSpace(name) ? "upload.bin" : name;
    }
}

internal static class MimeTypes
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".bmp"] = "image/bmp", [".heic"] = "image/heic", [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime",
        [".webm"] = "video/webm", [".mkv"] = "video/x-matroska", [".avi"] = "video/x-msvideo", [".mp3"] = "audio/mpeg",
        [".m4a"] = "audio/mp4", [".aac"] = "audio/aac", [".ogg"] = "audio/ogg", [".oga"] = "audio/ogg", [".opus"] = "audio/ogg",
        [".flac"] = "audio/flac", [".wav"] = "audio/wav", [".pdf"] = "application/pdf", [".zip"] = "application/zip",
        [".txt"] = "text/plain", [".json"] = "application/json", [".tgs"] = "application/x-tgsticker"
    };

    public const string Unknown = "application/octet-stream";

    public static string Of(string fileName) =>
        Known.TryGetValue(Path.GetExtension(fileName), out var type) ? type : Unknown;

    /// <summary>按文件头识别常见的图片、音视频和文档格式，识别不了返回 null。</summary>
    public static async Task<string?> SniffExtensionAsync(string path, CancellationToken token)
    {
        var head = new byte[16];
        int read;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous))
            read = await stream.ReadAtLeastAsync(head, head.Length, false, token);
        return Sniff(head.AsSpan(0, read));
    }

    internal static string? Sniff(ReadOnlySpan<byte> h)
    {
        var bytes = h.ToArray();
        bool At(int offset, string ascii) => bytes.Length >= offset + ascii.Length
                                             && bytes.AsSpan(offset, ascii.Length).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(ascii));
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return ".jpg";
        if (h.Length >= 4 && h[0] == 0x89 && At(1, "PNG")) return ".png";
        if (At(0, "GIF8")) return ".gif";
        if (At(0, "RIFF") && At(8, "WEBP")) return ".webp";
        if (At(0, "RIFF") && At(8, "WAVE")) return ".wav";
        if (At(0, "RIFF") && At(8, "AVI ")) return ".avi";
        if (At(4, "ftyp"))
        {
            if (At(8, "heic") || At(8, "heix") || At(8, "mif1")) return ".heic";
            if (At(8, "qt  ")) return ".mov";
            if (At(8, "M4A ")) return ".m4a";
            return ".mp4";
        }
        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3) return ".webm";
        if (At(0, "OggS")) return ".ogg";
        if (At(0, "fLaC")) return ".flac";
        if (At(0, "ID3") || h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0) return ".mp3";
        if (At(0, "%PDF")) return ".pdf";
        if (h.Length >= 4 && At(0, "PK") && h[2] == 3 && h[3] == 4) return ".zip";
        if (At(0, "BM")) return ".bmp";
        return null;
    }
}

/// <summary>
///     TL 对象转为 JSON：按运行时类型写出公开字段，"_" 为 TL 类型名；flags 写为名称数组，byte[] 为 base64，时间为 ISO 8601。
///     这是 <c>TelegramJsonFormat.Mtproto</c> 的结构。
/// </summary>
internal static class TlJson
{
    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();

    public static JsonElement ToElement(object? value) =>
        JsonSerializer.SerializeToElement(ToNode(value, 0));

    public static JsonNode? ToNode(object? value, int depth = 0)
    {
        if (value is null || depth > 32) return null;
        switch (value)
        {
            case string s: return JsonValue.Create(s);
            case bool b: return JsonValue.Create(b);
            case byte[] bytes: return JsonValue.Create(Convert.ToBase64String(bytes));
            case DateTime time: return time == default ? null : JsonValue.Create(new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)));
            case Enum e:
                return e.GetType().IsDefined(typeof(FlagsAttribute), false)
                    ? new JsonArray(Enum.GetValues(e.GetType()).Cast<Enum>()
                        .Where(flag => Convert.ToUInt64(flag) != 0 && e.HasFlag(flag)).Select(flag => (JsonNode?)JsonValue.Create(flag.ToString())).ToArray())
                    : JsonValue.Create(e.ToString());
            case double or float or decimal: return JsonValue.Create(Convert.ToDouble(value));
            case int or long or short or byte or uint: return JsonValue.Create(Convert.ToInt64(value));
            case ulong u: return JsonValue.Create(u);
            case IDictionary dictionary:
            {
                var array = new JsonArray();
                foreach (DictionaryEntry entry in dictionary) array.Add(ToNode(entry.Value, depth + 1));
                return array;
            }
            case IEnumerable items:
            {
                var array = new JsonArray();
                foreach (var item in items) array.Add(ToNode(item, depth + 1));
                return array;
            }
        }
        var type = value.GetType();
        var result = new JsonObject { ["_"] = type.Name };
        foreach (var field in Fields.GetOrAdd(type, static t => t.GetFields(BindingFlags.Public | BindingFlags.Instance)))
        {
            var node = ToNode(field.GetValue(value), depth + 1);
            if (node is null || node is JsonValue v && v.TryGetValue<long>(out var n) && n == 0 && field.FieldType != typeof(bool)) continue;
            result[field.Name] = node;
        }
        return result;
    }
}
