using System.Buffers.Binary;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>
///     从 MP4/MOV 文件头读取时长和画面尺寸。MTProto 上传视频时客户端要自己填这些属性，
///     不填的话 Telegram 客户端显示时长 00:00。只读 moov 里的 mvhd 和 tkhd，不解码视频。
/// </summary>
internal static class Mp4Info
{
    private const int MaxBoxDepth = 4;

    /// <summary>读不出来（不是 MP4、流不能定位、文件损坏）时返回 null。</summary>
    public static (double Duration, int Width, int Height)? Read(Stream stream)
    {
        if (!stream.CanSeek) return null;
        try
        {
            double? duration = null;
            int width = 0, height = 0;
            Walk(stream, 0, stream.Length, 0, (type, start, length) =>
            {
                if (type == "mvhd") duration = ReadMovieDuration(stream, start, length);
                else if (type == "tkhd" && width == 0 && ReadTrackSize(stream, start, length) is { } size) (width, height) = size;
            });
            return duration is { } seconds ? (seconds, width, height) : null;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static readonly HashSet<string> Containers = ["moov", "trak"];

    private static void Walk(Stream stream, long start, long end, int depth, Action<string, long, long> visit)
    {
        var header = new byte[16];
        var position = start;
        while (position + 8 <= end)
        {
            stream.Position = position;
            stream.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
            var headerLength = 8;
            if (size == 1)
            {
                stream.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerLength = 16;
            }
            else if (size == 0) size = end - position;
            if (size < headerLength || position + size > end) return;
            var bodyStart = position + headerLength;
            var bodyLength = size - headerLength;
            if (Containers.Contains(type) && depth < MaxBoxDepth) Walk(stream, bodyStart, bodyStart + bodyLength, depth + 1, visit);
            else if (depth > 0) visit(type, bodyStart, bodyLength);
            position += size;
        }
    }

    private static byte[] ReadBody(Stream stream, long start, long length, int needed)
    {
        if (length < needed) throw new EndOfStreamException();
        var body = new byte[needed];
        stream.Position = start;
        stream.ReadExactly(body);
        return body;
    }

    private static double? ReadMovieDuration(Stream stream, long start, long length)
    {
        var version = ReadBody(stream, start, length, 1)[0];
        var body = ReadBody(stream, start, length, version == 1 ? 32 : 20);
        var (timescale, duration) = version == 1
            ? (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(20)), (double)BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(24)))
            : (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(12)), BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)));
        return timescale == 0 ? null : duration / timescale;
    }

    /// <summary>音轨的 tkhd 宽高为 0，返回 null 继续找视频轨。</summary>
    private static (int Width, int Height)? ReadTrackSize(Stream stream, long start, long length)
    {
        var version = ReadBody(stream, start, length, 1)[0];
        var offset = version == 1 ? 88 : 76;
        var body = ReadBody(stream, start, length, offset + 8);
        var width = (int)(BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(offset)) >> 16);
        var height = (int)(BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(offset + 4)) >> 16);
        return width > 0 && height > 0 ? (width, height) : null;
    }
}
