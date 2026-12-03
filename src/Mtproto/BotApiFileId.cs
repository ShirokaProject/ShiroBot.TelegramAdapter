using System.Buffers.Binary;

using ShiroBot.TgMtProto;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>
///     解码 Bot API 的 file_id，得到 MTProto 下载需要的文档 ID、access_hash、file_reference 和数据中心。
///     格式来自 TDLib：base64url → 零字节游程解码 → 末尾版本号 → 类型、DC、file_reference、ID、access_hash。
/// </summary>
internal static class BotApiFileId
{
    private const int WebLocationFlag = 1 << 24;
    private const int FileReferenceFlag = 1 << 25;

    // 照片类（缩略图、头像、照片、壁纸）的位置格式不同，且照片最大 10 MB，Bot API 本身就能下载。
    private static readonly HashSet<int> PhotoTypes = [0, 1, 2, 12];

    /// <summary>解析失败（格式不认识、照片、网页文件）时返回 null。</summary>
    public static MediaRef? ToMediaRef(string fileId, string? fileName = null, long size = 0, string? mimeType = null)
    {
        byte[] data;
        try { data = RleDecode(Base64UrlDecode(fileId)); }
        catch (FormatException) { return null; }
        if (data.Length < 2) return null;
        var version = data[^1];
        var end = version >= 4 ? data.Length - 2 : data.Length - 1;
        if (version < 2) return null;
        var reader = new Reader(data.AsSpan(0, end).ToArray());
        try
        {
            var type = reader.Int32();
            if ((type & WebLocationFlag) != 0) return null;
            var hasReference = (type & FileReferenceFlag) != 0;
            type &= ~(WebLocationFlag | FileReferenceFlag);
            if (PhotoTypes.Contains(type)) return null;
            var dc = reader.Int32();
            var reference = hasReference ? reader.Bytes() : [];
            var id = reader.Int64();
            var accessHash = reader.Int64();
            return new MediaRef(MediaRef.DocumentKind, id, accessHash, reference, dc, size, 0, 0, fileName, mimeType);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static byte[] Base64UrlDecode(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='));
    }

    /// <summary>file_id 把连续的零字节写成 0x00 加个数。</summary>
    internal static byte[] RleDecode(byte[] data)
    {
        var result = new List<byte>(data.Length * 2);
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
            {
                result.Add(data[i]);
                continue;
            }
            if (++i >= data.Length) throw new FormatException("file_id 游程编码不完整。");
            for (var n = 0; n < data[i]; n++) result.Add(0);
        }
        return [.. result];
    }

    internal static byte[] RleEncode(byte[] data)
    {
        var result = new List<byte>(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
            {
                result.Add(data[i]);
                continue;
            }
            var count = 0;
            while (i < data.Length && data[i] == 0 && count < 255) { count++; i++; }
            i--;
            result.Add(0);
            result.Add((byte)count);
        }
        return [.. result];
    }

    private sealed class Reader(byte[] data)
    {
        private int _position;

        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        /// <summary>TL bytes：长度小于 254 时 1 字节长度，否则 0xFE 加 3 字节长度；整体补齐到 4 字节。</summary>
        public byte[] Bytes()
        {
            int length, header;
            if (Peek() < 254) { length = Take(1)[0]; header = 1; }
            else { var h = Take(4); length = h[1] | h[2] << 8 | h[3] << 16; header = 4; }
            var value = Take(length).ToArray();
            var padding = (4 - (header + length) % 4) % 4;
            Take(padding);
            return value;
        }

        private byte Peek() => _position < data.Length ? data[_position] : throw new ArgumentOutOfRangeException(nameof(data));

        private ReadOnlySpan<byte> Take(int count)
        {
            if (_position + count > data.Length) throw new ArgumentOutOfRangeException(nameof(data));
            var span = data.AsSpan(_position, count);
            _position += count;
            return span;
        }
    }
}
