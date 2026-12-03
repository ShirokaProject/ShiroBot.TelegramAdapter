using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>通过 SOCKS5 或 HTTP CONNECT 代理建立到 Telegram 数据中心的 TCP 连接。</summary>
internal sealed class ProxyConnector
{
    private readonly Uri _proxy;
    private readonly string? _user;
    private readonly string? _password;

    private ProxyConnector(Uri proxy)
    {
        _proxy = proxy;
        if (!string.IsNullOrEmpty(proxy.UserInfo))
        {
            var parts = proxy.UserInfo.Split(':', 2);
            _user = Uri.UnescapeDataString(parts[0]);
            _password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
        }
    }

    /// <summary>MTProxy 链接（tg://proxy 或 t.me/proxy）返回 true，交给 WTelegramClient 的 MTProxyUrl。</summary>
    public static bool IsMtProxy(string proxy) =>
        proxy.StartsWith("tg://proxy", StringComparison.OrdinalIgnoreCase)
        || proxy.Contains("t.me/proxy?", StringComparison.OrdinalIgnoreCase);

    public static ProxyConnector Parse(string proxy)
    {
        if (!Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("socks5" or "socks5h" or "http")
            || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0)
            throw new ArgumentException("代理地址格式不正确，支持 socks5://、http://（CONNECT）和 MTProxy 链接，例如 socks5://127.0.0.1:7891。", nameof(proxy));
        return new ProxyConnector(uri);
    }

    public async Task<TcpClient> ConnectAsync(string host, int port)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(_proxy.Host, _proxy.Port);
            var stream = tcp.GetStream();
            if (_proxy.Scheme == "http") await HttpConnectAsync(stream, host, port);
            else await Socks5Async(stream, host, port);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private async Task HttpConnectAsync(NetworkStream stream, string host, int port)
    {
        var target = (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{host}]" : host) + ":" + port;
        var request = new StringBuilder($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n");
        if (_user is not null)
            request.Append("Proxy-Authorization: Basic ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(_user + ":" + _password))).Append("\r\n");
        request.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.ToString()));
        // 逐字节读到空行，不能多读：之后的字节属于 MTProto。
        var header = new StringBuilder();
        var one = new byte[1];
        while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one) == 0) throw new IOException("HTTP 代理关闭了连接。");
            header.Append((char)one[0]);
            if (header.Length > 8192) throw new IOException("HTTP 代理响应过长。");
        }
        var status = header.ToString().Split(' ', 3);
        if (status.Length < 2 || status[1] != "200") throw new IOException("HTTP 代理拒绝连接：" + header.ToString().Split('\r')[0]);
    }

    private async Task Socks5Async(NetworkStream stream, string host, int port)
    {
        await stream.WriteAsync(_user is null ? new byte[] { 5, 1, 0 } : new byte[] { 5, 2, 0, 2 });
        var choice = await ReadExactAsync(stream, 2);
        if (choice[0] != 5) throw new IOException("不是 SOCKS5 代理。");
        if (choice[1] == 2)
        {
            var user = Encoding.UTF8.GetBytes(_user ?? "");
            var password = Encoding.UTF8.GetBytes(_password ?? "");
            await stream.WriteAsync((byte[])[1, (byte)user.Length, .. user, (byte)password.Length, .. password]);
            if ((await ReadExactAsync(stream, 2))[1] != 0) throw new IOException("SOCKS5 代理认证失败。");
        }
        else if (choice[1] != 0) throw new IOException("SOCKS5 代理不接受可用的认证方式。");

        byte[] address = IPAddress.TryParse(host, out var ip)
            ? [ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)4 : (byte)1, .. ip.GetAddressBytes()]
            : [3, (byte)Encoding.ASCII.GetByteCount(host), .. Encoding.ASCII.GetBytes(host)];
        var portBytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(portBytes, (ushort)port);
        await stream.WriteAsync((byte[])[5, 1, 0, .. address, .. portBytes]);
        var reply = await ReadExactAsync(stream, 4);
        if (reply[1] != 0) throw new IOException($"SOCKS5 代理连接失败（错误码 {reply[1]}）。");
        var skip = reply[3] switch
        {
            1 => 4,
            4 => 16,
            3 => (await ReadExactAsync(stream, 1))[0],
            _ => throw new IOException("SOCKS5 代理返回了未知的地址类型。")
        };
        await ReadExactAsync(stream, skip + 2);
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer);
        return buffer;
    }
}
