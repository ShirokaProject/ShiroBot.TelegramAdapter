using ShiroBot.Model.Telegram;
using ShiroBot.SDK.Models;
using TL;
using Sdk = ShiroBot.SDK.Models;
using TgUser = TL.User;
using Channel = TL.Channel;

namespace ShiroBot.TgMtProto;

/// <summary>MTProto TL 对象 ↔ ShiroBot 核心模型和 Telegram Model。会话 ID 一律使用 Bot API 格式。</summary>
internal sealed class MtprotoMapper(PeerStore peers)
{
    public const string PlatformId = "telegram";

    public string? SelfId { get; set; }

    /// <summary>收到的媒体给插件的下载地址（本机媒体服务）；没有时用 <c>tgmt://</c> 引用。ResourceId 始终是引用。</summary>
    public Func<MediaRef, string>? MediaUrl { get; init; }

    private string Url(MediaRef media) => MediaUrl?.Invoke(media) ?? media.Encode();
    public PeerStore Peers => peers;

    /// <summary>非频道消息的 ID 在账号内全局唯一，删除更新不带会话：记住最近消息所在的频道。</summary>
    public BoundedCache<Sdk.Channel> MessageChannels { get; } = new(8192);

    // ─── 会话、用户 ───

    public Sdk.Channel ToChannel(long chatId, int? topicId = null)
    {
        if (chatId > 0) return Sdk.Channel.Direct(chatId.ToString());
        var name = ChatTitle(chatId);
        return topicId is { } topic
            ? new Sdk.Channel($"{chatId}:{topic}", ChannelType.Thread) { Name = name, GuildId = chatId.ToString() }
            : new Sdk.Channel(chatId.ToString(), ChannelType.Group) { Name = name, GuildId = chatId.ToString() };
    }

    private string? ChatTitle(long chatId)
    {
        var (_, id) = TelegramChatIds.ToPeer(chatId);
        return peers.TryGetChat(id, out var chat) ? chat.Title : null;
    }

    /// <summary>SDK 频道 ID：<c>chatId</c> 或 <c>chatId:topicId</c>。</summary>
    public static (long ChatId, int? TopicId) ParseChannelId(string channelId)
    {
        var parts = channelId.Split(':', 2);
        if (!long.TryParse(parts[0], out var chatId) || chatId == 0)
            throw new ArgumentException($"Telegram 平台的 Channel.Id 必须是数字或 '数字:话题ID'，实际为 '{channelId}'。");
        if (parts.Length == 1) return (chatId, null);
        if (!int.TryParse(parts[1], out var topic) || topic <= 0) throw new ArgumentException("Telegram 话题 ID 必须是正整数。", nameof(channelId));
        return (chatId, topic);
    }

    public static int ParseMessageId(string id) =>
        int.TryParse(id, out var value) && value > 0 ? value : throw new ArgumentException($"Telegram 消息 ID 必须是正整数，实际为 '{id}'。");

    public static long ParseUserId(string id) =>
        long.TryParse(id, out var value) && value > 0 ? value : throw new ArgumentException($"Telegram 用户 ID 必须是正整数，实际为 '{id}'。");

    public static string DisplayName(TgUser user) =>
        string.Join(" ", new[] { user.first_name, user.last_name }.Where(v => !string.IsNullOrWhiteSpace(v))) is { Length: > 0 } name
            ? name : user.MainUsername ?? user.id.ToString();

    public Sdk.User ToUser(long userId) => peers.TryGetUser(userId, out var user)
        ? ToUser(user)
        : new Sdk.User(userId.ToString());

    public static Sdk.User ToUser(TgUser user) => new(user.id.ToString()) { Name = DisplayName(user), IsBot = user.IsBot };

    public Sdk.User ToSender(Peer? peer)
    {
        if (peer is PeerUser user) return ToUser(user.user_id);
        if (peer is null) return new Sdk.User("0");
        var chatId = PeerStore.ChatId(peer);
        return new Sdk.User(chatId.ToString()) { Name = ChatTitle(chatId) };
    }

    public static TelegramUser ToPlatformUser(TgUser user) => new()
    {
        UserId = user.id, FirstName = user.first_name ?? "", LastName = user.last_name, Username = user.MainUsername, IsBot = user.IsBot,
        LanguageCode = user.lang_code, IsPremium = user.flags.HasFlag(TgUser.Flags.premium)
    };

    public TelegramUser ToPlatformUser(long userId) => peers.TryGetUser(userId, out var user)
        ? ToPlatformUser(user)
        : new TelegramUser { UserId = userId, FirstName = "" };

    public TelegramChat ToPlatformChat(long chatId)
    {
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        if (kind == TelegramPeerKind.User)
        {
            var user = peers.TryGetUser(id, out var known) ? known : null;
            return new TelegramChat
            {
                ChatId = chatId, Type = TelegramChatType.Private, FirstName = user?.first_name, LastName = user?.last_name,
                Username = user?.MainUsername
            };
        }
        peers.TryGetChat(id, out var chat);
        return new TelegramChat
        {
            ChatId = chatId,
            Type = kind == TelegramPeerKind.BasicGroup ? TelegramChatType.Group
                : chat is Channel channel && channel.flags.HasFlag(Channel.Flags.broadcast) ? TelegramChatType.Channel : TelegramChatType.Supergroup,
            Title = chat?.Title, Username = chat?.MainUsername,
            IsForum = chat is Channel forum && forum.flags.HasFlag(Channel.Flags.forum)
        };
    }

    // ─── 入站消息 ───

    public static int? TopicOf(Message message) =>
        message.reply_to is MessageReplyHeader header && header.flags.HasFlag(MessageReplyHeader.Flags.forum_topic)
            ? header.reply_to_top_id != 0 ? header.reply_to_top_id : header.reply_to_msg_id
            : null;

    public MessageEvent ToMessageEvent(Message message)
    {
        var chatId = PeerStore.ChatId(message.peer_id);
        var channel = ToChannel(chatId, TopicOf(message));
        if (chatId > 0 || chatId > -1_000_000_000_000) MessageChannels.Set(message.id.ToString(), channel);
        return new MessageEvent
        {
            Platform = PlatformId, SelfId = SelfId, Raw = ToPlatformMessage(message), MessageId = message.id.ToString(), Channel = channel,
            Sender = ToSender(MessageSender(message) ?? message.peer_id), Segments = ToSegments(message, chatId),
            Timestamp = new DateTimeOffset(DateTime.SpecifyKind(message.date, DateTimeKind.Utc))
        };
    }

    private Peer? MessageSender(Message message) =>
        message.from_id ?? (message.peer_id is PeerUser && message.flags.HasFlag(Message.Flags.out_) && long.TryParse(SelfId, out var self)
            ? new PeerUser { user_id = self } : null);

    public TelegramMessage ToPlatformMessage(Message message)
    {
        var chatId = PeerStore.ChatId(message.peer_id);
        var sender = MessageSender(message);
        return new TelegramMessage
        {
            MessageId = message.id, Chat = ToPlatformChat(chatId), ThreadId = TopicOf(message),
            From = sender is PeerUser from ? ToPlatformUser(from.user_id) : chatId > 0 && !message.flags.HasFlag(Message.Flags.out_) ? ToPlatformUser(chatId) : null,
            SenderChat = message.from_id is PeerChannel or PeerChat ? ToPlatformChat(PeerStore.ChatId(message.from_id))
                : message.from_id is null && chatId < 0 ? ToPlatformChat(chatId) : null,
            Date = Utc(message.date), EditDate = message.edit_date == default ? null : Utc(message.edit_date),
            MediaGroupId = message.grouped_id == 0 ? null : message.grouped_id.ToString(),
            ForwardOrigin = ForwardOrigin(message.fwd_from),
            ViaBot = message.via_bot_id == 0 ? null : ToPlatformUser(message.via_bot_id),
            AuthorSignature = message.post_author,
            Json = TlJson.ToElement(message), JsonFormat = TelegramJsonFormat.Mtproto
        };
    }

    private TelegramForwardOrigin? ForwardOrigin(MessageFwdHeader? header)
    {
        if (header is null) return null;
        return header.from_id switch
        {
            PeerUser user => new TelegramForwardOrigin { Kind = TelegramForwardOriginKind.User, Date = Utc(header.date), User = ToPlatformUser(user.user_id) },
            PeerChannel channel when header.channel_post != 0 => new TelegramForwardOrigin
            {
                Kind = TelegramForwardOriginKind.Channel, Date = Utc(header.date), Chat = ToPlatformChat(PeerStore.ChatId(channel)),
                MessageId = header.channel_post, AuthorSignature = header.post_author
            },
            Peer peer => new TelegramForwardOrigin
                { Kind = TelegramForwardOriginKind.Chat, Date = Utc(header.date), Chat = ToPlatformChat(PeerStore.ChatId(peer)), AuthorSignature = header.post_author },
            null => new TelegramForwardOrigin { Kind = TelegramForwardOriginKind.HiddenUser, Date = Utc(header.date), SenderName = header.from_name }
        };
    }

    public static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    public IReadOnlyList<MessageSegment> ToSegments(Message message, long chatId)
    {
        var segments = new List<MessageSegment>();
        if (message.reply_to is MessageReplyHeader { reply_to_msg_id: > 0 } reply
            && (!reply.flags.HasFlag(MessageReplyHeader.Flags.forum_topic) || reply.reply_to_top_id != 0))
            segments.Add(new QuoteSegment(reply.reply_to_msg_id.ToString()) { Preview = reply.quote_text });

        if (!string.IsNullOrEmpty(message.message))
        {
            segments.AddRange(TextSegments(message.message, message.entities));
            if (message.entities?.Any(e => e is not (MessageEntityMention or MessageEntityMentionName)) == true)
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.FormattedText,
                    new TelegramFormattedText(message.message, message.entities.Select(ToEntity).ToArray())));
        }

        switch (message.media)
        {
            case MessageMediaPhoto { photo: Photo photo }:
            {
                var media = MediaRef.FromPhoto(photo, chatId, message.id);
                var best = photo.sizes.OrderByDescending(s => s.FileSize).FirstOrDefault();
                segments.Add(new ImageSegment(Url(media)) { ResourceId = media.Encode(), Width = best?.Width, Height = best?.Height });
                break;
            }
            case MessageMediaDocument { document: Document document }:
                segments.Add(DocumentSegment(document, MediaRef.FromDocument(document, chatId, message.id)));
                break;
            case MessageMediaGeo { geo: GeoPoint geo }:
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.Location, new TelegramLocation(geo.lat, geo.lon)
                    { HorizontalAccuracy = geo.accuracy_radius == 0 ? null : geo.accuracy_radius }));
                break;
            case MessageMediaVenue { geo: GeoPoint venueGeo } venue:
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.Venue,
                    new TelegramVenue(new TelegramLocation(venueGeo.lat, venueGeo.lon), venue.title, venue.address)
                        { FoursquareId = venue.provider == "foursquare" ? venue.venue_id : null, GooglePlaceId = venue.provider == "gplaces" ? venue.venue_id : null }));
                break;
            case MessageMediaContact contact:
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.Contact, new TelegramContact(contact.phone_number, contact.first_name)
                    { LastName = NullIfEmpty(contact.last_name), UserId = contact.user_id == 0 ? null : contact.user_id, VCard = NullIfEmpty(contact.vcard) }));
                break;
            case MessageMediaDice dice:
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.Dice, new TelegramDice(dice.emoticon, dice.value)));
                break;
            case MessageMediaPoll poll:
                segments.Add(new RawSegment(PlatformId, TelegramSegmentKinds.Poll, ToPoll(poll.poll, poll.results)));
                break;
            case null:
                break;
            default:
                segments.Add(new RawSegment(PlatformId, message.media.GetType().Name, TlJson.ToElement(message.media)));
                break;
        }
        return segments;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private MessageSegment DocumentSegment(Document document, MediaRef media)
    {
        var reference = media.Encode();
        var uri = Url(media);
        var name = media.FileName;
        // 贴纸的 Id 用引用：插件原样发回时直接转发贴纸。
        if (document.attributes.OfType<DocumentAttributeSticker>().FirstOrDefault() is { } sticker)
            return new EmojiSegment(reference) { Name = sticker.alt };
        if (document.attributes.OfType<DocumentAttributeVideo>().Any() && !document.attributes.OfType<DocumentAttributeAnimated>().Any())
            return new VideoSegment(uri) { ResourceId = reference, FileName = name };
        if (document.attributes.OfType<DocumentAttributeAudio>().FirstOrDefault() is { } audio)
            return new AudioSegment(uri) { ResourceId = reference, FileName = name, Duration = TimeSpan.FromSeconds(audio.duration) };
        return new Sdk.FileSegment(uri) { ResourceId = reference, FileName = name, FileSize = document.size };
    }

    public static TelegramPoll ToPoll(Poll poll, PollResults? results)
    {
        var answers = poll.answers.OfType<PollAnswer>().ToArray();
        return new TelegramPoll
        {
            PollId = poll.id.ToString(), Question = poll.question.text,
            Options = answers.Select(answer => new TelegramPollOption(answer.text.text,
                results?.results?.FirstOrDefault(r => r.option == answer.option)?.voters ?? 0)).ToArray(),
            TotalVoterCount = results?.total_voters ?? 0, IsClosed = poll.flags.HasFlag(Poll.Flags.closed),
            IsAnonymous = !poll.flags.HasFlag(Poll.Flags.public_voters),
            Type = poll.flags.HasFlag(Poll.Flags.quiz) ? TelegramPollType.Quiz : TelegramPollType.Regular,
            AllowsMultipleAnswers = poll.flags.HasFlag(Poll.Flags.multiple_choice),
            Explanation = results?.solution, CloseDate = poll.close_date == default ? null : Utc(poll.close_date)
        };
    }

    /// <summary>按 entities 拆为文本和提及段：@username 解析为已知用户的数字 ID，插件才能判断是否提到了机器人。</summary>
    private IEnumerable<MessageSegment> TextSegments(string text, MessageEntity[]? entities)
    {
        var mentions = entities?.Where(e => e is MessageEntityMention or MessageEntityMentionName).OrderBy(e => e.offset).ToList();
        if (mentions is not { Count: > 0 })
        {
            yield return new TextSegment(text);
            yield break;
        }
        var position = 0;
        foreach (var mention in mentions)
        {
            if (mention.offset < position || mention.offset + mention.length > text.Length) continue;
            if (mention.offset > position) yield return new TextSegment(text[position..mention.offset]);
            var mentionText = text.Substring(mention.offset, mention.length);
            if (mention is MessageEntityMentionName named)
                yield return new MentionSegment(named.user_id.ToString()) { DisplayName = mentionText };
            else
            {
                var username = mentionText.TrimStart('@');
                yield return peers.TryResolveUsername(username, out var id) && id > 0
                    ? new MentionSegment(id.ToString()) { DisplayName = peers.TryGetUser(id, out var user) ? DisplayName(user) : username }
                    : new MentionSegment(username) { DisplayName = username };
            }
            position = mention.offset + mention.length;
        }
        if (position < text.Length) yield return new TextSegment(text[position..]);
    }

    private TelegramTextEntity ToEntity(MessageEntity entity) => entity switch
    {
        MessageEntityTextUrl url => new("text_link", url.offset, url.length) { Url = url.url },
        MessageEntityMentionName named => new("text_mention", named.offset, named.length) { User = ToPlatformUser(named.user_id) },
        MessageEntityPre pre => new("pre", pre.offset, pre.length) { Language = NullIfEmpty(pre.language) },
        MessageEntityCustomEmoji emoji => new("custom_emoji", emoji.offset, emoji.length) { CustomEmojiId = emoji.document_id.ToString() },
        MessageEntityStrike => new("strikethrough", entity.offset, entity.length),
        MessageEntityPhone => new("phone_number", entity.offset, entity.length),
        MessageEntityBlockquote quote => new(quote.flags.HasFlag(MessageEntityBlockquote.Flags.collapsed) ? "expandable_blockquote" : "blockquote",
            entity.offset, entity.length),
        _ => new(SnakeCase(entity.GetType().Name["MessageEntity".Length..]), entity.offset, entity.length)
    };

    private static string SnakeCase(string name) =>
        string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
