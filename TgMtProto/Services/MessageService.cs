using System.Text;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using TL;
using WTelegram;
using Sdk = ShiroBot.SDK.Models;

namespace ShiroBot.TgMtProto.Services;

/// <summary>SDK 消息与文件服务。文件经 MTProto 收发，单个文件最大 2000 MB。</summary>
internal sealed class MessageService(MtprotoSession session, MtprotoMapper mapper, InteractionService? interactions = null,
    Action<string>? logError = null)
    : IMessageService, IFileService
{
    /// <summary>参数错误、不支持和 Telegram 返回的错误由调用方处理；其他异常是适配器缺陷，记下完整堆栈。</summary>
    private bool LogUnexpected(Exception ex, string action)
    {
        if (ex is not (ArgumentException or NotSupportedException or RpcException or OperationCanceledException))
            logError?.Invoke($"{action}时出现意外异常: {ex}");
        return false;
    }

    public const int MaxTextLength = 4096;
    public const int MaxCaptionLength = 1024;

    public MessageCapabilities GetMessageCapabilities(Sdk.Channel channel) => new()
    {
        NativeFeatures = MessageFeatures.Text | MessageFeatures.Markdown | MessageFeatures.Mention | MessageFeatures.Quote | MessageFeatures.Emoji
                         | MessageFeatures.Image | MessageFeatures.Audio | MessageFeatures.Video | MessageFeatures.File
                         | (interactions is null ? MessageFeatures.None
                             : MessageFeatures.LinkButtons | MessageFeatures.CallbackButtons | MessageFeatures.InteractionReply),
        CanMixMarkdown = true, CanCombineButtonsWithMedia = true,
        MaxMediaSegments = 1, MaxTextLength = MaxTextLength, MaxButtonRows = 100, MaxButtonsPerRow = 8, MaxCallbackDataBytes = 64
    };

    internal sealed record Plan(string Text, MessageEntity[]? Entities, int? ReplyTo, ResourceSegment? Attachment, string? Sticker,
        ReplyInlineMarkup? Keyboard, PreparedMessage Prepared);

    private Plan Prepare(Sdk.Channel channel, OutgoingMessage message)
    {
        MtprotoMapper.ParseChannelId(channel.Id);
        if (message.ReplyTo is { } reply && reply.Channel.Id != channel.Id) throw new ArgumentException("引用来源频道不匹配。");
        if (message.ReplyToInteraction is { } interaction && interaction.Channel.Id != channel.Id) throw new ArgumentException("交互来源频道不匹配。");
        var prepared = MessagePreparation.Prepare(message, GetMessageCapabilities(channel));
        if (message.AllowedFallbacks.HasFlag(MessageFallbackOptions.CardAsMarkdown))
        {
            var converted = prepared.Message.Segments.ToArray();
            var offset = message.ReplyTo is null ? 0 : 1;
            for (var index = 0; index < message.Segments.Count; index++)
                if (message.Segments[index] is CardSegment card)
                    converted[index + offset] = new MarkdownSegment(RenderCardMarkdown(card));
            prepared = prepared with { Message = prepared.Message with { Segments = converted } };
        }

        var segments = prepared.Message.Segments;
        var markdown = segments.Any(s => s is MarkdownSegment || s is MentionSegment m && long.TryParse(m.UserId, out _));
        var text = new StringBuilder();
        int? replyTo = null;
        string? sticker = null;
        var attachments = new List<ResourceSegment>();
        string Plain(string value) => markdown ? Markdown.Escape(value) : value;
        foreach (var segment in segments)
            switch (segment)
            {
                case TextSegment t: text.Append(Plain(t.Text)); break;
                case MarkdownSegment m: text.Append(m.Content); break;
                case MentionSegment mention when long.TryParse(mention.UserId, out var userId):
                    text.Append('[').Append(Markdown.Escape(mention.DisplayName ?? MentionName(userId)))
                        .Append("](tg://user?id=").Append(userId).Append(')');
                    break;
                case MentionSegment mention: text.Append(Plain("@" + mention.UserId.TrimStart('@'))); break;
                case QuoteSegment quote: replyTo = MtprotoMapper.ParseMessageId(quote.MessageId); break;
                case EmojiSegment emoji when MediaRef.IsRef(emoji.Id):
                    if (sticker is not null) throw new NotSupportedException("每条消息只能发送一个贴纸。");
                    sticker = emoji.Id;
                    break;
                case EmojiSegment emoji when !string.IsNullOrEmpty(emoji.Name): text.Append(Plain(emoji.Name)); break;
                case EmojiSegment emoji: text.Append(Plain(emoji.Id)); break;
                case ResourceSegment resource:
                    ResourceOrRef(resource.Uri);
                    if (resource is VideoSegment { ThumbnailUri: { } thumbnail }) ResourceReader.Validate(thumbnail);
                    attachments.Add(resource);
                    break;
                default: throw new NotSupportedException($"Telegram 不支持原生发送 {segment.GetType().Name}。");
            }
        if (attachments.Count > 1) throw new NotSupportedException("单条 Telegram 消息只支持一个媒体；不会隐式拆分为多条消息。");
        if (sticker is not null && (text.Length != 0 || attachments.Count != 0))
            throw new NotSupportedException("Telegram 贴纸不能与正文或媒体一起发送。");

        var body = text.ToString();
        MessageEntity[]? entities = null;
        if (markdown) entities = session.Client.MarkdownToEntities(ref body, session.Peers.Users);
        if (body.Length > (attachments.Count == 0 ? MaxTextLength : MaxCaptionLength))
            throw new NotSupportedException("Telegram 正文或媒体说明超出长度限制。");
        if (body.Length == 0 && attachments.Count == 0 && sticker is null) throw new ArgumentException("没有可发送的内容。");

        ReplyInlineMarkup? keyboard = null;
        if (prepared.Message.Buttons is { } buttons)
        {
            var rows = buttons.Rows.Select(row => new KeyboardInlineButtonRow
            {
                buttons = row.Buttons.Select(button => new KeyboardInlineButton
                {
                    text = button.Label,
                    type = button.Action switch
                    {
                        OpenUrlAction url => new InlineButtonTypeUrl { url = url.Url },
                        CallbackAction callback => CallbackType(ButtonCodec.Encode(button.Id, callback.Data)),
                        _ => throw new NotSupportedException("未知的按钮动作。")
                    }
                }).ToArray()
            }).ToArray();
            if (rows.Sum(r => r.buttons.Length) > 100) throw new NotSupportedException("Telegram 按钮总数超过 100。");
            keyboard = new ReplyInlineMarkup { rows = rows };
        }
        return new Plan(body, entities, replyTo, attachments.FirstOrDefault(), sticker, keyboard, prepared);
    }

    private string MentionName(long userId) => session.Peers.TryGetUser(userId, out var user) ? MtprotoMapper.DisplayName(user) : userId.ToString();

    internal static InlineButtonTypeCallback CallbackType(string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        if (bytes.Length > 64) throw new NotSupportedException("编码后的按钮 ID 和回调数据超过 Telegram 的 64 字节限制。");
        return new InlineButtonTypeCallback { data = bytes };
    }

    private static void ResourceOrRef(string uri)
    {
        if (MediaRef.IsRef(uri)) MediaRef.Decode(uri);
        else ResourceReader.Validate(uri);
    }

    private static string RenderCardMarkdown(CardSegment card)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(card.Title)) lines.Add("**" + Markdown.Escape(card.Title) + "**");
        if (!string.IsNullOrEmpty(card.Description)) lines.Add(Markdown.Escape(card.Description));
        lines.AddRange(card.Fields.Select(field => Markdown.Escape(field.Name + ": " + field.Value)));
        if (card.ImageUrl is not null) lines.Add(Markdown.Escape(card.ImageUrl));
        if (card.Url is not null) lines.Add(Markdown.Escape(card.Url));
        return string.Join("\n\n", lines);
    }

    public MessageSendAssessment AssessMessage(Sdk.Channel channel, OutgoingMessage message)
    {
        try
        {
            var plan = Prepare(channel, message);
            return new MessageSendAssessment { IsSupported = true, Transformations = plan.Prepared.Transformations };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new MessageSendAssessment { Issues = [ex.Message] };
        }
    }

    public Task<SentMessage> SendMessageAsync(Sdk.Channel channel, IReadOnlyList<MessageSegment> segments, CancellationToken cancellationToken = default) =>
        SendMessageAsync(channel, new OutgoingMessage { Segments = segments }, cancellationToken);

    public async Task<SentMessage> SendMessageAsync(Sdk.Channel channel, OutgoingMessage message, CancellationToken cancellationToken = default)
    {
        try { return await SendCoreAsync(channel, message, cancellationToken); }
        catch (Exception ex) when (LogUnexpected(ex, "发送消息")) { throw; }
    }

    private async Task<SentMessage> SendCoreAsync(Sdk.Channel channel, OutgoingMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var plan = Prepare(channel, message);
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channel.Id);
        var replyTo = plan.ReplyTo;
        if (plan.Prepared.Message.ReplyToInteraction is { } interaction)
            replyTo = await (interactions ?? throw new NotSupportedException("交互服务未启动。")).ReplyTargetAsync(interaction, cancellationToken);
        var peer = session.InputPeer(chatId);
        var reply = ReplyTo(replyTo, topic);
        var randomId = Helpers.RandomLong();

        UpdatesBase updates;
        if (plan.Sticker is { } sticker)
            updates = await session.Client.Messages_SendMedia(peer, MediaRef.Decode(sticker).InputMedia(), "", randomId, reply, plan.Keyboard);
        else if (plan.Attachment is { } resource)
        {
            var media = await session.PrepareMediaAsync(KindOf(resource), resource.Uri, resource.FileName,
                (resource as VideoSegment)?.ThumbnailUri, false, cancellationToken);
            updates = await session.Client.Messages_SendMedia(peer, media, plan.Text, randomId, reply, plan.Keyboard, plan.Entities);
        }
        else updates = await session.Client.Messages_SendMessage(peer, plan.Text, randomId, reply, plan.Keyboard, plan.Entities);

        var sent = session.SentMessages(updates, chatId, randomId)[0];
        mapper.MessageChannels.Set(sent.id.ToString(), channel);
        return new SentMessage(sent.id.ToString())
        {
            Timestamp = MtprotoMapper.Utc(sent.date), Transformations = plan.Prepared.Transformations
        };
    }

    internal static InputReplyTo? ReplyTo(int? messageId, int? topic) => (messageId, topic) switch
    {
        (null, null) => null,
        ({ } id, null) => new InputReplyToMessage { reply_to_msg_id = id },
        (null, { } top) => new InputReplyToMessage { reply_to_msg_id = top },
        ({ } id, { } top) => new InputReplyToMessage { reply_to_msg_id = id, top_msg_id = top, flags = InputReplyToMessage.Flags.has_top_msg_id }
    };

    internal static OutgoingMediaKind KindOf(ResourceSegment resource) => resource switch
    {
        ImageSegment => OutgoingMediaKind.Photo,
        VideoSegment => OutgoingMediaKind.Video,
        AudioSegment => OutgoingMediaKind.Audio,
        _ => OutgoingMediaKind.Document
    };

    public async Task DeleteMessageAsync(Sdk.Channel channel, string messageId, CancellationToken cancellationToken = default) =>
        await DeleteMessagesAsync(channel, [messageId], cancellationToken);

    public async Task DeleteMessagesAsync(Sdk.Channel channel, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var ids = messageIds.Select(MtprotoMapper.ParseMessageId).ToArray();
        var (kind, id) = Model.Telegram.TelegramChatIds.ToPeer(chatId);
        foreach (var chunk in ids.Chunk(100))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (kind == Model.Telegram.TelegramPeerKind.Channel) await session.Client.Channels_DeleteMessages(session.Peers.InputChannel(id), chunk);
            else await session.Client.Messages_DeleteMessages(chunk, revoke: true);
        }
    }

    public async Task EditMessageAsync(Sdk.Channel channel, string messageId, OutgoingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        cancellationToken.ThrowIfCancellationRequested();
        if (message.ReplyTo is not null || message.ReplyToInteraction is not null || message.Segments.OfType<QuoteSegment>().Any())
            throw new NotSupportedException("编辑消息不能修改引用或交互回复。");
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var peer = session.InputPeer(chatId);
        var id = MtprotoMapper.ParseMessageId(messageId);
        if (message.Segments.Count == 0)
        {
            // 只换按钮：Buttons 为 null 时移除键盘。
            var keyboard = message.Buttons is null ? new ReplyInlineMarkup { rows = [] }
                : Prepare(channel, message with { Segments = [new TextSegment(" ")] }).Keyboard;
            await IgnoreNotModified(session.Client.Messages_EditMessage(peer, id, reply_markup: keyboard));
            return;
        }
        var plan = Prepare(channel, message);
        if (plan.Sticker is not null) throw new NotSupportedException("Telegram 不能把消息编辑成贴纸。");
        InputMedia? media = null;
        if (plan.Attachment is { } resource)
            media = await session.PrepareMediaAsync(KindOf(resource), resource.Uri, resource.FileName,
                (resource as VideoSegment)?.ThumbnailUri, false, cancellationToken);
        await IgnoreNotModified(session.Client.Messages_EditMessage(peer, id, plan.Text, media,
            plan.Keyboard ?? new ReplyInlineMarkup { rows = [] }, plan.Entities));
    }

    internal static async Task IgnoreNotModified(Task call)
    {
        try { await call; }
        catch (RpcException error) when (error.Message == "MESSAGE_NOT_MODIFIED") { }
    }

    public async Task PinMessageAsync(Sdk.Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        await session.Client.Messages_UpdatePinnedMessage(session.InputPeer(chatId), MtprotoMapper.ParseMessageId(messageId), silent: true);
    }

    public async Task UnpinMessageAsync(Sdk.Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        await session.Client.Messages_UpdatePinnedMessage(session.InputPeer(chatId), MtprotoMapper.ParseMessageId(messageId), unpin: true);
    }

    public async Task SendTypingAsync(Sdk.Channel channel, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channel.Id);
        await session.Client.Messages_SetTyping(session.InputPeer(chatId), new SendMessageTypingAction(), topic);
    }

    /// <summary>MTProto 机器人可以按 ID 读取所在会话的消息（Bot API 不行）。</summary>
    public async Task<MessageEvent?> GetMessageAsync(Sdk.Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var message = await session.GetMessageAsync(chatId, MtprotoMapper.ParseMessageId(messageId), cancellationToken);
        return message is null ? null : mapper.ToMessageEvent(message);
    }

    public async Task<IReadOnlyList<MessageEvent>> GetHistoryMessagesAsync(Sdk.Channel channel, string? beforeMessageId = null,
        int limit = 20, CancellationToken cancellationToken = default)
    {
        if (!session.IsUser) throw new NotSupportedException("Telegram 机器人账号不能读取历史消息。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, topicId) = MtprotoMapper.ParseChannelId(channel.Id);
        var peer = session.InputPeer(chatId);
        var offset = beforeMessageId is null ? 0 : MtprotoMapper.ParseMessageId(beforeMessageId);
        var count = Math.Min(limit, 100);
        var result = topicId is { } topic
            ? await session.Client.Messages_GetReplies(peer, topic, offset_id: offset, limit: count).WaitAsync(cancellationToken)
            : await session.Client.Messages_GetHistory(peer, offset_id: offset, limit: count).WaitAsync(cancellationToken);
        if (result is Messages_Messages messages)
        {
            session.Peers.Collect(messages.users.Values);
            session.Peers.Collect(messages.chats.Values);
        }
        return result.Messages.OfType<Message>().Select(message => mapper.ToMessageEvent(message)).ToArray();
    }

    /// <summary>MTProto 没有文件下载链接：把文件下载到本地缓存，返回 file:// 地址（保留一天）。HTTP(S) 地址原样返回。</summary>
    public async Task<string> GetResourceUrlAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        if (Uri.TryCreate(resourceId, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "file")
        {
            cancellationToken.ThrowIfCancellationRequested();
            return resourceId;
        }
        var media = MediaRef.Decode(resourceId);
        // 本机媒体服务的链接在第一次 GET 时才下载；没有媒体服务时下载到缓存，返回 file:// 地址。
        if (session.Media is { } server) return server.UrlFor(media);
        var path = await session.DownloadAsync(media, cancellationToken);
        return new Uri(path).AbsoluteUri;
    }

    public FileCapabilities GetFileCapabilities(Sdk.Channel channel) => new() { CanUpload = true, UploadPublishes = true };

    /// <summary>作为文件发送；返回的 FileId 是 <c>tgmt://</c> 引用，可以放进资源段再次发送而不重新上传。</summary>
    public async Task<FileUploadResult> UploadAsync(Sdk.Channel channel, FileUploadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);
        ResourceOrRef(request.Uri);
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channel.Id);
        var peer = session.InputPeer(chatId);
        var media = await session.PrepareMediaAsync(OutgoingMediaKind.Document, request.Uri, request.FileName, null, false, cancellationToken);
        var randomId = Helpers.RandomLong();
        var updates = await session.Client.Messages_SendMedia(peer, media, "", randomId, ReplyTo(null, topic));
        var sent = session.SentMessages(updates, chatId, randomId)[0];
        var reference = MediaRef.From(sent.media, chatId, sent.id) ?? throw new InvalidOperationException("Telegram 未返回文件。");
        return new FileUploadResult { FileId = reference.Encode(), IsPublished = true };
    }
}
