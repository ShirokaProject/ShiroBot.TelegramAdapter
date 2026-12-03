using System.Collections.Concurrent;
using ShiroBot.TgMtProto;
using TL;
using WTelegram;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

internal sealed record LargeFileButton(string Text, string? Url, string? CallbackData);

/// <summary>经 MTProto 发送的一条媒体消息。ChatId 是 Bot API 的 chat_id。</summary>
internal sealed record LargeFileMessage(long ChatId, int? ThreadId, int? ReplyTo, OutgoingMediaKind Kind, string? Caption, string? ParseMode,
    IReadOnlyList<IReadOnlyList<LargeFileButton>>? Keyboard);

/// <summary>
///     Bot API 连接方式的大文件通道：超过 Bot API 上限（上传 50 MB、下载 20 MB）的文件改由 MTProto 收发，上限 2000 MB。
///     这个会话只在第一次用到时登录，所有请求都用 invokeWithoutUpdates 发出，不接收更新，消息仍全部由 Bot API 长轮询接收。
///     同一个机器人如果有接收更新的 MTProto 会话，Bot API 会收不到或很晚才收到消息。
/// </summary>
internal sealed class MtprotoFileTransport : IAsyncDisposable
{
    public const long MaxBytes = 2000L * 1024 * 1024;
    private const long ChannelIdOffset = 1_000_000_000_000;
    private static readonly TimeSpan DownloadRetention = TimeSpan.FromDays(1);

    private readonly MtprotoAdapterConfig _config;
    private readonly long _botId;
    private readonly string _directory;
    private readonly string _downloadDirectory;
    private readonly Action<string> _logWarning;
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly ConcurrentDictionary<long, long> _channelHashes = new();
    private readonly MediaServer _media;
    private Client? _client;

    private MtprotoFileTransport(MtprotoAdapterConfig config, long botId, string directory, Action<string> logWarning)
    {
        _config = config;
        _botId = botId;
        _directory = directory;
        _downloadDirectory = Path.Combine(directory, "file-downloads");
        _logWarning = logWarning;
        _media = MediaServer.Start(DownloadAsync, logWarning);
    }

    /// <summary>只检查配置、启动本机下载服务，不连接 Telegram。</summary>
    public static MtprotoFileTransport Create(MtprotoAdapterConfig config, string dataDirectory, Action<string> logWarning)
    {
        if (config.ApiId <= 0 || string.IsNullOrWhiteSpace(config.ApiHash))
            throw new InvalidOperationException("大文件走 MTProto 需要填写 API ID 和 API Hash（在 https://my.telegram.org 的 API development tools 创建应用获得）。");
        var token = config.BotToken.Trim();
        var colon = token.IndexOf(':');
        if (colon <= 0 || !long.TryParse(token[..colon], out var botId))
            throw new InvalidOperationException("Bot Token 格式不正确，应形如 123456789:AA…。");
        var directory = Path.Combine(dataDirectory, botId.ToString());
        Directory.CreateDirectory(directory);
        // WTelegramClient 默认把协议日志写到控制台；文件通道只关心错误。
        Helpers.Log = (level, text) => { if (level >= 4 && !IsRoutine(text)) logWarning("MTProto: " + text); };
        return new MtprotoFileTransport(config, botId, directory, logWarning);
    }

    /// <summary>数据中心跳转（303 *_MIGRATE_*）、短 FLOOD_WAIT 和服务器 salt 更新由 WTelegramClient 自动处理，不算错误。</summary>
    internal static bool IsRoutine(string text) =>
        text.Contains("RpcError 303 ", StringComparison.Ordinal) || text.Contains("FLOOD_WAIT", StringComparison.Ordinal)
        || text.Contains("Server salt has changed", StringComparison.Ordinal);

    // ─── 发送 ───

    /// <summary>上传并发送一条媒体消息，返回消息 ID 和时间（与 Bot API 的 message_id 相同）。</summary>
    public async Task<(int MessageId, DateTime Date)> SendAsync(LargeFileMessage message, ResourceBytes file, ResourceBytes? thumbnail,
        CancellationToken token)
    {
        return await UseClientAsync(async client =>
        {
            var peer = await PeerAsync(client, message.ChatId, token);
            // 时长在同一个流里读：临时文件第一次关闭就会删除，不能打开两次。
            (double, int, int)? video = null;
            InputFileBase uploaded;
            await using (var stream = file.OpenRead())
            {
                if (message.Kind == OutgoingMediaKind.Video) video = Mp4Info.Read(stream);
                stream.Position = 0;
                uploaded = await client.UploadFileAsync(stream, file.FileName);
            }
            InputFileBase? thumb = null;
            if (thumbnail is not null)
            {
                await using var stream = thumbnail.OpenRead();
                thumb = await client.UploadFileAsync(stream, thumbnail.FileName);
            }
            token.ThrowIfCancellationRequested();

            // 照片最大 10 MB，走到这里的图片一律按文件发送。
            var kind = message.Kind == OutgoingMediaKind.Photo ? OutgoingMediaKind.Document : message.Kind;
            var media = MtprotoSession.UploadedDocument(kind, uploaded, file.FileName, MimeTypes.Of(file.FileName), thumb, false, video);
            var text = message.Caption ?? "";
            var entities = message.ParseMode switch
            {
                "MarkdownV2" => client.MarkdownToEntities(ref text),
                "HTML" => client.HtmlToEntities(ref text),
                _ => null
            };
            var request = new TL.Methods.Messages_SendMedia
            {
                peer = peer, media = media, message = text, random_id = Random.Shared.NextInt64(), entities = entities,
                reply_to = ReplyTo(message), reply_markup = Keyboard(message.Keyboard)
            };
            if (request.entities is { Length: > 0 }) request.flags |= TL.Methods.Messages_SendMedia.Flags.has_entities;
            if (request.reply_to is not null) request.flags |= TL.Methods.Messages_SendMedia.Flags.has_reply_to;
            if (request.reply_markup is not null) request.flags |= TL.Methods.Messages_SendMedia.Flags.has_reply_markup;
            return SentMessage(await client.InvokeWithoutUpdates(request));
        }, token);
    }

    internal static InputReplyTo? ReplyTo(LargeFileMessage message)
    {
        if (message.ReplyTo is null && message.ThreadId is null) return null;
        var reply = new InputReplyToMessage { reply_to_msg_id = message.ReplyTo ?? message.ThreadId!.Value };
        if (message.ThreadId is { } thread)
        {
            reply.top_msg_id = thread;
            reply.flags |= InputReplyToMessage.Flags.has_top_msg_id;
        }
        return reply;
    }

    internal static ReplyMarkup? Keyboard(IReadOnlyList<IReadOnlyList<LargeFileButton>>? rows) => rows is null ? null : new ReplyInlineMarkup
    {
        rows = [.. rows.Select(row => new KeyboardInlineButtonRow
        {
            buttons = [.. row.Select(button => new KeyboardInlineButton
            {
                text = button.Text,
                type = button.Url is { } url
                    ? new InlineButtonTypeUrl { url = url }
                    : TgMtProto.Services.MessageService.CallbackType(button.CallbackData ?? "")
            })]
        })]
    };

    internal static (int MessageId, DateTime Date) SentMessage(UpdatesBase updates) => updates switch
    {
        UpdateShortSentMessage sent => (sent.id, sent.date),
        _ => updates.UpdateList.OfType<UpdateNewMessage>().Select(update => update.message).OfType<Message>()
                 .Select(message => (message.id, message.date)).FirstOrDefault() is { id: > 0 } found
            ? found
            : throw new InvalidOperationException("Telegram 没有返回发出的消息。")
    };

    /// <summary>
    ///     把 Bot API 的 chat_id 换成 MTProto 对象。机器人对私聊和普通群不需要 access_hash；
    ///     超级群和频道用 access_hash 0 查询一次即可拿到真实值，这些调用都不会让会话开始接收更新。
    /// </summary>
    private async Task<InputPeer> PeerAsync(Client client, long chatId, CancellationToken token)
    {
        if (chatId > 0) return new InputPeerUser(chatId, 0);
        if (chatId > -ChannelIdOffset) return new InputPeerChat(-chatId);
        var channelId = -chatId - ChannelIdOffset;
        if (_channelHashes.TryGetValue(channelId, out var hash)) return new InputPeerChannel(channelId, hash);
        token.ThrowIfCancellationRequested();
        var chats = await client.InvokeWithoutUpdates(new TL.Methods.Channels_GetChannels { id = [new InputChannel(channelId, 0)] });
        if (chats.chats.GetValueOrDefault(channelId) is not Channel channel)
            throw new InvalidOperationException($"MTProto 找不到群组或频道 {chatId}，机器人可能已不在其中。");
        _channelHashes[channelId] = channel.access_hash;
        return new InputPeerChannel(channelId, channel.access_hash);
    }

    // ─── 下载 ───

    /// <summary>
    ///     超过 Bot API 下载上限的文件：解码 file_id，返回本机下载链接，插件请求时才经 MTProto 下载。
    ///     无法解码时返回 null（照片等，Bot API 本身就能下载）。
    /// </summary>
    public string? DownloadUrlFor(string fileId, string? fileName, long size, string? mimeType) =>
        BotApiFileId.ToMediaRef(fileId, fileName, size, mimeType) is { } media ? _media.UrlFor(media) : null;

    private async Task<string> DownloadAsync(MediaRef media, CancellationToken token)
    {
        var name = $"document_{media.Id}_{TgMtProto.ResourceReader.SafeName(media.FileName ?? "file.bin")}";
        var path = Path.Combine(_downloadDirectory, name);
        if (File.Exists(path) && (media.Size == 0 || new FileInfo(path).Length == media.Size))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }
        await _downloadGate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(_downloadDirectory);
            CleanDownloads();
            var partial = path + ".part";
            try
            {
                await UseClientAsync(async client =>
                {
                    await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                    await client.DownloadFileAsync(media.Location(), output, media.DcId, media.Size);
                    return 0;
                }, token);
            }
            catch (RpcException error) when (error.Message.StartsWith("FILE_REFERENCE_", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("文件引用已过期，请让对方重新发送这个文件。", error);
            }
            File.Move(partial, path, true);
            return path;
        }
        finally
        {
            _downloadGate.Release();
        }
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

    // ─── 会话 ───

    /// <summary>连接出错（不是 Telegram 返回的业务错误）时丢弃会话，下次调用重新连接。</summary>
    private async Task<T> UseClientAsync<T>(Func<Client, Task<T>> action, CancellationToken token)
    {
        var client = await ClientAsync(token);
        try
        {
            return await action(client);
        }
        catch (Exception ex) when (ex is not (RpcException or OperationCanceledException or InvalidOperationException or ArgumentException))
        {
            await ResetAsync(client);
            throw;
        }
    }

    private async Task<Client> ClientAsync(CancellationToken token)
    {
        if (_client is { } existing) return existing;
        await _loginGate.WaitAsync(token);
        try
        {
            if (_client is { } created) return created;
            var apiId = _config.ApiId.ToString();
            var apiHash = _config.ApiHash.Trim();
            // 不能与纯 MTProto 方式共用 session.dat：那个会话登记过接收更新。
            var sessionPath = Path.Combine(_directory, "files.session");
            var client = new Client(what => what switch
            {
                "api_id" => apiId,
                "api_hash" => apiHash,
                "session_pathname" => sessionPath,
                "device_model" => "ShiroBot",
                "app_version" => typeof(MtprotoFileTransport).Assembly.GetName().Version?.ToString(3),
                _ => null
            });
            try
            {
                MtprotoSession.ConfigureProxy(client, _config.Proxy);
                client.OnOther += other =>
                {
                    if (other is ReactorError error) _logWarning("MTProto 文件通道连接断开，下次收发大文件时重连: " + error.Exception.Message);
                    return Task.CompletedTask;
                };
                await client.ConnectAsync();
                var auth = await client.InvokeWithoutUpdates(new TL.Methods.Auth_ImportBotAuthorization
                    { api_id = _config.ApiId, api_hash = apiHash, bot_auth_token = _config.BotToken.Trim() });
                if ((auth as Auth_Authorization)?.user is { } user && user.ID != _botId)
                    throw new InvalidOperationException("MTProto 登录到了另一个账号，请检查 Bot Token。");
                _client = client;
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task ResetAsync(Client client)
    {
        if (Interlocked.CompareExchange(ref _client, null, client) != client) return;
        try { await client.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _media.DisposeAsync();
        if (Interlocked.Exchange(ref _client, null) is { } client) await client.DisposeAsync();
        _loginGate.Dispose();
        _downloadGate.Dispose();
    }
}
