using System.Net;
using ShiroBot.Model.Telegram;
using TL;
using WTelegram;

namespace ShiroBot.TgMtProto;

internal enum OutgoingMediaKind { Photo, Video, Audio, Voice, Document, Animation, Sticker }

/// <summary>一个已登录的 MTProto 连接。</summary>
internal sealed class MtprotoSession : IAsyncDisposable
{
    private const long PhotoMaxBytes = 10L * 1024 * 1024;
    internal static readonly TimeSpan UpdateCatchUpInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DownloadRetention = TimeSpan.FromDays(1);

    private readonly string _statePath;
    private readonly string _downloadDirectory;
    private readonly SemaphoreSlim _downloadGate = new(4, 4);

    private MtprotoSession(Client client, PeerStore peers, string statePath, string downloadDirectory, HttpClient downloads)
    {
        Client = client;
        Peers = peers;
        _statePath = statePath;
        _downloadDirectory = downloadDirectory;
        Downloads = downloads;
    }

    public Client Client { get; }
    public PeerStore Peers { get; }
    public UpdateManager Updates { get; private set; } = null!;
    public User Self { get; private set; } = null!;
    public HttpClient Downloads { get; }

    /// <summary>本机媒体服务；它发出的链接在发送时还原为原文件直接转发。</summary>
    public MediaServer? Media { get; set; }

    public long SelfChatId => Self.id;

    public static async Task<MtprotoSession> StartAsync(MtprotoAdapterConfig config, string dataDirectory, Func<Update, Task> onUpdate,
        Action<int, string> log)
    {
        if (config.ApiId <= 0 || string.IsNullOrWhiteSpace(config.ApiHash))
            throw new InvalidOperationException("请在适配器配置中填写 API ID 和 API Hash（在 https://my.telegram.org 的 API development tools 创建应用获得）。");
        var token = config.BotToken.Trim();
        var accountId = config.UserId;
        if (!config.IsUser)
        {
            var colon = token.IndexOf(':');
            if (colon <= 0 || !long.TryParse(token[..colon], out accountId))
                throw new InvalidOperationException("Bot Token 格式不正确，应形如 123456789:AA…。");
        }
        var directory = config.IsUser
            ? Path.Combine(dataDirectory, "user", accountId.ToString())
            : Path.Combine(dataDirectory, accountId.ToString());
        Directory.CreateDirectory(directory);
        var sessionPath = config.IsUser ? config.UserSessionPath : Path.Combine(directory, "session.dat");
        if (config.IsUser && (!Path.IsPathFullyQualified(sessionPath) || !File.Exists(sessionPath)))
            throw new InvalidOperationException("请先用 TgUserLogin 授权，并填写会话文件的绝对路径。");
        var downloadDirectory = Path.Combine(directory, "downloads");
        Directory.CreateDirectory(downloadDirectory);

        var apiId = config.ApiId.ToString();
        var apiHash = config.ApiHash.Trim();
        var client = new Client(what => what switch
        {
            "api_id" => apiId,
            "api_hash" => apiHash,
            "session_pathname" => sessionPath,
            "bot_token" when !config.IsUser => token,
            "user_id" when config.IsUser => accountId.ToString(),
            "phone_number" or "verification_code" or "password" or "email" or "email_verification_code" or "first_name" or "last_name" when config.IsUser =>
                throw new InvalidOperationException("个人账号会话已失效，请重新用 TgUserLogin 授权。"),
            "device_model" => "ShiroBot",
            "app_version" => typeof(MtprotoSession).Assembly.GetName().Version?.ToString(3),
            _ => null
        });
        var downloads = new HttpClient(CreateHttpHandler(config.Proxy)) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            ConfigureProxy(client, config.Proxy);
            var peers = new PeerStore(Path.Combine(directory, "peers.json"));
            var session = new MtprotoSession(client, peers, Path.Combine(directory, "updates.state"), downloadDirectory, downloads);
            session.Updates = client.WithUpdateManager(onUpdate, session._statePath, peers);
            session.Updates.Log = log;
            // 推送中断时 Telegram 不会通知客户端：空闲超过这个时间就主动补拉一次，最多延迟这么久，不会丢消息。
            session.Updates.InactivityThreshold = UpdateCatchUpInterval;
            session.Self = config.IsUser
                ? await client.LoginUserIfNeeded(reloginOnFailedResume: false)
                : await client.LoginBotIfNeeded(token);
            if (session.Self.id != accountId || session.Self.IsBot == config.IsUser)
                throw new InvalidOperationException("会话文件中的账号与适配器配置不一致。");
            peers.Collect([session.Self]);
            session.CleanDownloads();
            return session;
        }
        catch
        {
            await client.DisposeAsync();
            downloads.Dispose();
            throw;
        }
    }

    public bool IsUser => !Self.IsBot;

    internal static void ConfigureProxy(Client client, string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return;
        if (ProxyConnector.IsMtProxy(proxy))
        {
            client.MTProxyUrl = proxy.Trim();
            return;
        }
        var connector = ProxyConnector.Parse(proxy);
        client.TcpHandler = connector.ConnectAsync;
    }

    /// <summary>下载 HTTP 资源使用的客户端：与 MTProto 使用同一个 SOCKS5/HTTP 代理；MTProxy 只能代理 MTProto，HTTP 下载走系统代理。</summary>
    internal static SocketsHttpHandler CreateHttpHandler(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy) || ProxyConnector.IsMtProxy(proxy)) return new SocketsHttpHandler();
        ProxyConnector.Parse(proxy);
        var uri = new Uri(proxy.Trim());
        var builder = new UriBuilder(uri) { UserName = "", Password = "" };
        if (builder.Scheme == "socks5h") builder.Scheme = "socks5";
        var web = new WebProxy(builder.Uri);
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            web.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        return new SocketsHttpHandler { Proxy = web, UseProxy = true };
    }

    public void SaveState()
    {
        try { Updates.SaveState(_statePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Peers.SaveIfDirty();
    }

    public async ValueTask DisposeAsync()
    {
        SaveState();
        await Client.DisposeAsync();
        Downloads.Dispose();
    }

    // ─── 会话 ───

    public InputPeer InputPeer(long chatId) => Peers.InputPeer(chatId);

    /// <summary>解析会话参数：Bot API 格式的数字 ID 或 @username（必要时向服务器查询）。</summary>
    public async Task<long> ResolveChatIdAsync(string chat, CancellationToken token)
    {
        if (long.TryParse(chat, out var id)) return id;
        var username = chat.Trim().TrimStart('@');
        if (username.Length == 0) throw new ArgumentException("会话 ID 不能为空。", nameof(chat));
        if (Peers.TryResolveUsername(username, out var known)) return known;
        token.ThrowIfCancellationRequested();
        var resolved = await Client.Contacts_ResolveUsername(username);
        Peers.Collect(resolved.users.Values);
        Peers.Collect(resolved.chats.Values);
        return PeerStore.ChatId(resolved.peer);
    }

    // ─── 发送结果 ───

    /// <summary>
    ///     从发送调用返回的 Updates 中取出新消息，按 <paramref name="randomIds"/> 的顺序返回。私聊发送可能只返回
    ///     UpdateShortSentMessage，这时用调用参数补全消息。
    /// </summary>
    public IReadOnlyList<Message> SentMessages(UpdatesBase updates, long chatId, params long[] randomIds)
    {
        Peers.Collect(updates);
        if (updates is UpdateShortSentMessage shortSent)
            return
            [
                new Message
                {
                    id = shortSent.id, date = shortSent.date, media = shortSent.media, entities = shortSent.entities,
                    flags = Message.Flags.out_, peer_id = PeerOf(chatId)
                }
            ];
        var ids = new Dictionary<long, int>();
        var messages = new Dictionary<int, Message>();
        foreach (var update in updates.UpdateList)
            switch (update)
            {
                case UpdateMessageID mapping: ids[mapping.random_id] = mapping.id; break;
                case UpdateNewMessage { message: Message message }: messages[message.id] = message; break;
                case UpdateNewScheduledMessage { message: Message scheduled }: messages[scheduled.id] = scheduled; break;
            }
        var result = new List<Message>();
        foreach (var randomId in randomIds)
            if (ids.TryGetValue(randomId, out var id) && messages.TryGetValue(id, out var message)) result.Add(message);
        if (result.Count == 0 && messages.Count > 0) result.AddRange(messages.Values.OrderBy(m => m.id));
        return result.Count > 0 ? result : throw new InvalidOperationException("Telegram 没有返回发送的消息。");
    }

    public static Peer PeerOf(long chatId)
    {
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        return kind switch
        {
            TelegramPeerKind.User => new PeerUser { user_id = id },
            TelegramPeerKind.BasicGroup => new PeerChat { chat_id = id },
            _ => new PeerChannel { channel_id = id }
        };
    }

    /// <summary>按 ID 读取消息（机器人可以读取自己所在会话的消息，但不能翻历史）。</summary>
    public async Task<Message?> GetMessageAsync(long chatId, int messageId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        var result = kind == TelegramPeerKind.Channel
            ? await Client.Channels_GetMessages(Peers.InputChannel(id), [new InputMessageID { id = messageId }])
            : await Client.Messages_GetMessages([new InputMessageID { id = messageId }]);
        switch (result)
        {
            case Messages_Messages m: Peers.Collect(m.users.Values); Peers.Collect(m.chats.Values); break;
            case Messages_ChannelMessages c: Peers.Collect(c.users.Values); Peers.Collect(c.chats.Values); break;
        }
        return result.Messages.OfType<Message>().FirstOrDefault(m => m.id == messageId
            && (kind == TelegramPeerKind.Channel || PeerStore.ChatId(m.peer_id) == chatId));
    }

    // ─── 上传 ───

    /// <summary>读取资源并上传，返回可发送的 InputMedia。<c>tgmt://</c> 引用直接转发已有媒体。</summary>
    public async Task<InputMedia> PrepareMediaAsync(OutgoingMediaKind kind, string uri, string? fileName, string? thumbnailUri,
        bool spoiler, CancellationToken token)
    {
        if (MediaRef.IsRef(uri)) return MediaRef.Decode(uri).InputMedia();
        if (Media is { } server && server.TryParse(uri, out var local)) return local.InputMedia();
        var file = await ResourceReader.ReadAsync(uri, fileName, Downloads, token);
        // 时长在同一个流里读：临时文件第一次关闭就会删除，不能打开两次。
        (double, int, int)? video = null;
        InputFileBase uploaded;
        await using (var stream = file.OpenRead())
        {
            if (kind == OutgoingMediaKind.Video) video = Mp4Info.Read(stream);
            stream.Position = 0;
            uploaded = await Client.UploadFileAsync(stream, file.FileName);
        }
        token.ThrowIfCancellationRequested();

        var mime = MimeTypes.Of(file.FileName);
        if (kind == OutgoingMediaKind.Photo && (file.Length > PhotoMaxBytes || !mime.StartsWith("image/", StringComparison.Ordinal) || mime == "image/gif"))
            kind = mime == "image/gif" ? OutgoingMediaKind.Animation : OutgoingMediaKind.Document;
        if (kind == OutgoingMediaKind.Photo)
            return new InputMediaUploadedPhoto { file = uploaded, flags = spoiler ? InputMediaUploadedPhoto.Flags.spoiler : 0 };

        InputFileBase? thumb = null;
        if (thumbnailUri is not null && kind is OutgoingMediaKind.Video or OutgoingMediaKind.Document or OutgoingMediaKind.Audio)
        {
            var thumbFile = await ResourceReader.ReadAsync(thumbnailUri, "thumbnail.jpg", Downloads, token);
            await using var thumbStream = thumbFile.OpenRead();
            thumb = await Client.UploadFileAsync(thumbStream, thumbFile.FileName);
        }
        return UploadedDocument(kind, uploaded, file.FileName, mime, thumb, spoiler, video);
    }

    /// <summary>按媒体种类组装上传后的文档：视频、音频、语音等靠文档属性区分。</summary>
    /// <param name="video">视频的时长（秒）和宽高；不填时客户端显示时长 00:00。</param>
    internal static InputMediaUploadedDocument UploadedDocument(OutgoingMediaKind kind, InputFileBase uploaded, string fileName, string mime,
        InputFileBase? thumb, bool spoiler, (double Duration, int Width, int Height)? video = null)
    {
        var attributes = new List<DocumentAttribute> { new DocumentAttributeFilename { file_name = fileName } };
        switch (kind)
        {
            case OutgoingMediaKind.Video:
                attributes.Add(new DocumentAttributeVideo
                {
                    flags = DocumentAttributeVideo.Flags.supports_streaming,
                    duration = video?.Duration ?? 0, w = video?.Width ?? 0, h = video?.Height ?? 0
                });
                if (!mime.StartsWith("video/", StringComparison.Ordinal)) mime = "video/mp4";
                break;
            case OutgoingMediaKind.Audio:
                attributes.Add(new DocumentAttributeAudio { flags = DocumentAttributeAudio.Flags.has_title, title = Path.GetFileNameWithoutExtension(fileName) });
                break;
            case OutgoingMediaKind.Voice:
                attributes.Add(new DocumentAttributeAudio { flags = DocumentAttributeAudio.Flags.voice });
                mime = "audio/ogg";
                break;
            case OutgoingMediaKind.Animation:
                attributes.Add(new DocumentAttributeAnimated());
                break;
            case OutgoingMediaKind.Sticker:
                attributes.Add(new DocumentAttributeSticker { alt = "", stickerset = null });
                if (mime == "application/octet-stream") mime = "image/webp";
                break;
        }
        var flags = (thumb is null ? 0 : InputMediaUploadedDocument.Flags.has_thumb)
                    | (kind == OutgoingMediaKind.Document ? InputMediaUploadedDocument.Flags.force_file : 0)
                    | (spoiler ? InputMediaUploadedDocument.Flags.spoiler : 0);
        return new InputMediaUploadedDocument { file = uploaded, thumb = thumb, mime_type = mime, attributes = [.. attributes], flags = flags };
    }

    /// <summary>相册项必须先上传成服务器上的媒体，再用 sendMultiMedia 一起发送。</summary>
    public async Task<InputMedia> UploadForAlbumAsync(InputPeer peer, InputMedia media, CancellationToken token)
    {
        if (media is InputMediaPhoto or InputMediaDocument) return media;
        token.ThrowIfCancellationRequested();
        return await Client.Messages_UploadMedia(peer, media) switch
        {
            MessageMediaPhoto { photo: Photo photo } => new InputMediaPhoto
                { id = new InputPhoto { id = photo.id, access_hash = photo.access_hash, file_reference = photo.file_reference } },
            MessageMediaDocument { document: Document document } => new InputMediaDocument
                { id = new InputDocument { id = document.id, access_hash = document.access_hash, file_reference = document.file_reference } },
            var other => throw new InvalidOperationException("Telegram 返回了无法用于相册的媒体：" + other?.GetType().Name)
        };
    }

    // ─── 下载 ───

    /// <summary>把媒体下载到本地缓存并返回路径；已下载的直接返回。file_reference 过期时重新获取消息后重试一次。</summary>
    public async Task<string> DownloadAsync(MediaRef media, CancellationToken token)
    {
        var name = $"{media.Kind}_{media.Id}_{ResourceReader.SafeName(media.FileName ?? (media.Kind == MediaRef.PhotoKind ? "photo.jpg" : "file.bin"))}";
        var path = Path.Combine(_downloadDirectory, name);
        if (File.Exists(path) && (media.Size == 0 || new FileInfo(path).Length == media.Size))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }
        await _downloadGate.WaitAsync(token);
        try
        {
            CleanDownloads();
            var partial = path + ".part";
            try
            {
                await DownloadToAsync(media, partial, token);
            }
            catch (RpcException error) when (error.Message.StartsWith("FILE_REFERENCE_", StringComparison.Ordinal))
            {
                var fresh = await RefreshAsync(media, token) ?? throw new InvalidOperationException("文件引用已过期，原消息也无法再读取。", error);
                await DownloadToAsync(fresh, partial, token);
            }
            File.Move(partial, path, true);
            return path;
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private async Task DownloadToAsync(MediaRef media, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await Client.DownloadFileAsync(media.Location(), output, media.DcId, media.Size);
    }

    private async Task<MediaRef?> RefreshAsync(MediaRef media, CancellationToken token)
    {
        if (media.MessageId == 0) return null;
        var message = await GetMessageAsync(media.ChatId, media.MessageId, token);
        return MediaRef.From(message?.media, media.ChatId, media.MessageId) is { } fresh && fresh.Id == media.Id
            ? fresh with { ThumbSize = media.ThumbSize ?? fresh.ThumbSize }
            : null;
    }

    private void CleanDownloads()
    {
        try
        {
            var limit = DateTime.UtcNow - DownloadRetention;
            foreach (var file in new DirectoryInfo(_downloadDirectory).EnumerateFiles())
                if (file.LastWriteTimeUtc < limit) file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
