using System.Text.Json;
using TL;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>
///     收到的媒体的引用，编码为 <c>tgmt://…</c> 作为资源段的 Uri 和 ResourceId。带上来源会话和消息 ID，
///     file_reference 过期时可以重新获取消息。可以原样放进出站资源段，不重新上传直接转发。
/// </summary>
internal sealed record MediaRef(string Kind, long Id, long AccessHash, byte[] FileReference, int DcId, long Size,
    long ChatId, int MessageId, string? FileName = null, string? MimeType = null, string? ThumbSize = null)
{
    public const string Scheme = "tgmt://";

    public const string PhotoKind = "photo";
    public const string DocumentKind = "document";

    public string Encode() => Scheme + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool IsRef(string uri) => uri.StartsWith(Scheme, StringComparison.Ordinal);

    public static MediaRef Decode(string uri)
    {
        if (!IsRef(uri)) throw new ArgumentException("不是 MTProto 媒体引用。", nameof(uri));
        try
        {
            var text = uri[Scheme.Length..].Replace('-', '+').Replace('_', '/');
            text = text.PadRight((text.Length + 3) / 4 * 4, '=');
            return JsonSerializer.Deserialize<MediaRef>(Convert.FromBase64String(text)) ?? throw new FormatException();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new ArgumentException("MTProto 媒体引用已损坏。", nameof(uri), ex);
        }
    }

    public static MediaRef? From(MessageMedia? media, long chatId, int messageId) => media switch
    {
        MessageMediaPhoto { photo: Photo photo } => FromPhoto(photo, chatId, messageId),
        MessageMediaDocument { document: Document document } => FromDocument(document, chatId, messageId),
        _ => null
    };

    public static MediaRef FromPhoto(Photo photo, long chatId, int messageId)
    {
        var best = photo.sizes.OrderByDescending(SizeOf).FirstOrDefault();
        return new MediaRef(PhotoKind, photo.id, photo.access_hash, photo.file_reference, photo.dc_id, best is null ? 0 : SizeOf(best),
            chatId, messageId, $"photo_{photo.id}.jpg", "image/jpeg", best?.Type);
    }

    public static MediaRef FromDocument(Document document, long chatId, int messageId) =>
        new(DocumentKind, document.id, document.access_hash, document.file_reference, document.dc_id, document.size, chatId, messageId,
            document.attributes.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name, document.mime_type);

    private static long SizeOf(PhotoSizeBase size) => size.FileSize;

    public InputFileLocationBase Location() => Kind == PhotoKind
        ? new InputPhotoFileLocation { id = Id, access_hash = AccessHash, file_reference = FileReference, thumb_size = ThumbSize ?? "" }
        : new InputDocumentFileLocation { id = Id, access_hash = AccessHash, file_reference = FileReference, thumb_size = "" };

    /// <summary>直接转发已有媒体，不重新上传。</summary>
    public InputMedia InputMedia() => Kind == PhotoKind
        ? new InputMediaPhoto { id = new InputPhoto { id = Id, access_hash = AccessHash, file_reference = FileReference } }
        : new InputMediaDocument { id = new InputDocument { id = Id, access_hash = AccessHash, file_reference = FileReference } };
}
