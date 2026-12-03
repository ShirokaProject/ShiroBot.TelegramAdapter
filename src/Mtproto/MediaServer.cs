using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>
///     MTProto 文件没有 HTTP 地址。这个只监听 127.0.0.1 的服务给收到的媒体一个普通 http:// 链接，插件像 Bot API 文件链接一样直接 GET；
///     第一次请求时才经 MTProto 下载到本地缓存。路径带随机密钥，本机其他程序猜不到。
/// </summary>
internal sealed class MediaServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly string _prefix;
    private readonly Func<MediaRef, CancellationToken, Task<string>> _download;
    private readonly Action<string> _logError;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _loop;

    private MediaServer(HttpListener listener, string prefix, Func<MediaRef, CancellationToken, Task<string>> download, Action<string> logError)
    {
        _listener = listener;
        _prefix = prefix;
        _download = download;
        _logError = logError;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public static MediaServer Start(Func<MediaRef, CancellationToken, Task<string>> download, Action<string> logError)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        for (var attempt = 0; ; attempt++)
        {
            var prefix = $"http://127.0.0.1:{FreePort()}/{secret}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                return new MediaServer(listener, prefix, download, logError);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
                listener.Close();
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public string UrlFor(MediaRef media) =>
        _prefix + media.Encode()[MediaRef.Scheme.Length..] + "/" + Uri.EscapeDataString(FileName(media));

    /// <summary>识别本服务发出的链接，发送时直接用原文件转发，不用下载再上传。</summary>
    public bool TryParse(string url, out MediaRef media)
    {
        media = null!;
        if (!url.StartsWith(_prefix, StringComparison.Ordinal)) return false;
        var encoded = url[_prefix.Length..].Split('/')[0];
        try
        {
            media = MediaRef.Decode(MediaRef.Scheme + encoded);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string FileName(MediaRef media) =>
        media.FileName ?? (media.Kind == MediaRef.PhotoKind ? $"photo_{media.Id}.jpg" : $"file_{media.Id}");

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(_stopping.Token); }
            catch (Exception) when (_stopping.IsCancellationRequested || !_listener.IsListening) { return; }
            catch (HttpListenerException) { continue; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var request = context.Request;
            var url = request.Url?.GetLeftPart(UriPartial.Path) ?? "";
            if (request.HttpMethod is not ("GET" or "HEAD") || !TryParse(url, out var media))
            {
                response.StatusCode = 404;
                return;
            }
            var path = await _download(media, _stopping.Token);
            var info = new FileInfo(path);
            var name = FileName(media);
            var type = MimeTypes.Of(name);
            response.ContentType = type != MimeTypes.Unknown ? type : media.MimeType ?? MimeTypes.Unknown;
            response.ContentLength64 = info.Length;
            response.AddHeader("Content-Disposition", "inline; filename*=UTF-8''" + Uri.EscapeDataString(name));
            if (request.HttpMethod == "HEAD") return;
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.Asynchronous);
            await file.CopyToAsync(response.OutputStream, _stopping.Token);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // 插件提前断开或适配器停止。
        }
        catch (Exception ex)
        {
            _logError($"本机媒体服务下载失败: {ex.GetType().Name}: {ex.Message}");
            try { response.StatusCode = 502; }
            catch (InvalidOperationException) { }
        }
        finally
        {
            try { response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        try { _listener.Stop(); }
        catch (ObjectDisposedException) { }
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        _listener.Close();
        _stopping.Dispose();
    }
}
