using ShiroBot.Model.Telegram;
using TL;
using WTelegram;
using Channel = ShiroBot.SDK.Models.Channel;

namespace ShiroBot.TgMtProto.Services;

/// <summary>
///     Telegram Model 的 MTProto 实现（机器人账号）。没有 Bot API 透传（ITelegramBotApi）、inline 和支付接口；
///     这些以后需要时再按 MTProto 方法补上。
/// </summary>
internal sealed class ModelApi(MtprotoSession session, MtprotoMapper mapper, InteractionService? interactions)
    : ITelegramClientApi, ITelegramMessageApi, ITelegramChatApi
{
    private const long MaxFileBytes = ResourceReader.MaxBytes;

    // ─── ITelegramClientApi ───

    public TelegramAccountKind AccountKind => session.IsUser ? TelegramAccountKind.User : TelegramAccountKind.Bot;
    public TelegramTransport Transport => TelegramTransport.Mtproto;
    public long MaxUploadBytes => MaxFileBytes;
    public long MaxDownloadBytes => MaxFileBytes;

    public Task<TelegramUser> GetMeAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(MtprotoMapper.ToPlatformUser(session.Self));

    public TelegramUser? FindKnownUser(string userId) =>
        long.TryParse(userId, out var id) && session.Peers.TryGetUser(id, out var user) ? MtprotoMapper.ToPlatformUser(user) : null;

    // ─── 文本 ───

    private (string Text, MessageEntity[]? Entities) Format(string text, TelegramParseMode mode)
    {
        switch (mode)
        {
            case TelegramParseMode.MarkdownV2:
            {
                var entities = session.Client.MarkdownToEntities(ref text, users: session.Peers.Users);
                return (text, entities);
            }
            case TelegramParseMode.Html:
            {
                var entities = session.Client.HtmlToEntities(ref text, users: session.Peers.Users);
                return (text, entities);
            }
            default:
                return (text, null);
        }
    }

    private ReplyMarkup? Markup(TelegramReplyMarkup? markup) => markup switch
    {
        null => null,
        _ when session.IsUser => throw new NotSupportedException("个人账号不能发送机器人键盘。"),
        TelegramInlineKeyboard inline => Inline(inline),
        TelegramReplyKeyboard keyboard => new ReplyKeyboardMarkup
        {
            rows = keyboard.Rows.Select(row => new KeyboardButtonRow { buttons = row.Select(KeyboardButton).ToArray() }).ToArray(),
            placeholder = keyboard.InputFieldPlaceholder,
            flags = (keyboard.ResizeKeyboard ? ReplyKeyboardMarkup.Flags.resize : 0)
                    | (keyboard.OneTimeKeyboard ? ReplyKeyboardMarkup.Flags.single_use : 0)
                    | (keyboard.Selective ? ReplyKeyboardMarkup.Flags.selective : 0)
                    | (keyboard.IsPersistent ? ReplyKeyboardMarkup.Flags.persistent : 0)
                    | (keyboard.InputFieldPlaceholder is null ? 0 : ReplyKeyboardMarkup.Flags.has_placeholder)
        },
        TelegramRemoveKeyboard remove => new ReplyKeyboardHide { flags = remove.Selective ? ReplyKeyboardHide.Flags.selective : 0 },
        TelegramForceReply force => new ReplyKeyboardForceReply
        {
            placeholder = force.InputFieldPlaceholder,
            flags = (force.Selective ? ReplyKeyboardForceReply.Flags.selective : 0)
                    | (force.InputFieldPlaceholder is null ? 0 : ReplyKeyboardForceReply.Flags.has_placeholder)
        },
        _ => throw new NotSupportedException("未知的回复键盘类型。")
    };

    private static ReplyInlineMarkup? Inline(TelegramInlineKeyboard? keyboard) => keyboard is null
        ? null
        : new ReplyInlineMarkup
        {
            rows = keyboard.Rows.Select(row => new KeyboardInlineButtonRow { buttons = row.Select(InlineButton).ToArray() }).ToArray()
        };

    private static KeyboardInlineButton InlineButton(TelegramInlineButton button) => new()
    {
        text = button.Text,
        type = button switch
        {
            { Url: { } url } => new InlineButtonTypeUrl { url = url },
            { CallbackData: { } data } => MessageService.CallbackType(data),
            { CopyText: { } copy } => new InlineButtonTypeCopy { copy_text = copy },
            { SwitchInlineQuery: { } query } => new InlineButtonTypeSwitchInline { query = query },
            { SwitchInlineQueryCurrentChat: { } current } => new InlineButtonTypeSwitchInline
                { query = current, flags = InlineButtonTypeSwitchInline.Flags.same_peer },
            _ => throw new NotSupportedException("MTProto 适配器暂不支持该内联按钮类型（WebApp/支付）。")
        }
    };

    private static TL.KeyboardButton KeyboardButton(TelegramKeyboardButton button)
    {
        if (button.WebAppUrl is not null) throw new NotSupportedException("MTProto 适配器暂不支持 WebApp 键盘按钮。");
        ButtonType? type = button switch
        {
            { RequestContact: true } => new ButtonTypeRequestPhone(),
            { RequestLocation: true } => new ButtonTypeRequestGeoLocation(),
            { RequestPoll: true } => new ButtonTypeRequestPoll
            {
                quiz = button.RequestPollType == TelegramPollType.Quiz,
                flags = button.RequestPollType is null ? 0 : ButtonTypeRequestPoll.Flags.has_quiz
            },
            _ => null
        };
        return new TL.KeyboardButton { text = button.Text, type = type };
    }

    // ─── ITelegramMessageApi ───

    public async Task<IReadOnlyList<TelegramSentMessage>> SendAsync(Channel channel, TelegramOutgoingContent content,
        TelegramSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        options ??= new TelegramSendOptions();
        if (options.BusinessConnectionId is not null) throw new NotSupportedException("MTProto 适配器不支持 Business 连接。");
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channel.Id);
        var peer = session.InputPeer(chatId);
        var reply = MessageService.ReplyTo(options.ReplyToMessageId is null ? null : MtprotoMapper.ParseMessageId(options.ReplyToMessageId), topic);
        var markup = Markup(options.ReplyMarkup);
        long? effect = options.MessageEffectId is null ? null : long.Parse(options.MessageEffectId);
        var silent = options.DisableNotification;
        var protect = options.ProtectContent;
        cancellationToken.ThrowIfCancellationRequested();

        UpdatesBase updates;
        long[] randomIds;
        if (content is TelegramMediaGroupContent { Items.Count: > 1 } group)
        {
            if (group.Items.Count > 10) throw new NotSupportedException("Telegram 相册最多 10 项。");
            var items = new List<InputSingleMedia>();
            foreach (var item in group.Items)
            {
                var media = await session.PrepareMediaAsync(Kind(item.Kind), item.Uri, item.FileName, null, item.HasSpoiler, cancellationToken);
                media = await session.UploadForAlbumAsync(peer, media, cancellationToken);
                var (text, entities) = Format(item.Caption ?? "", item.ParseMode);
                items.Add(new InputSingleMedia
                {
                    media = media, random_id = Helpers.RandomLong(), message = text, entities = entities,
                    flags = entities is null ? 0 : InputSingleMedia.Flags.has_entities
                });
            }
            randomIds = items.Select(i => i.random_id).ToArray();
            updates = await session.Client.Messages_SendMultiMedia(peer, [.. items], reply, effect: effect, silent: silent, noforwards: protect);
        }
        else
        {
            var randomId = Helpers.RandomLong();
            randomIds = [randomId];
            if (content is TelegramTextContent text)
            {
                var (body, entities) = Format(text.Text, text.ParseMode);
                updates = await session.Client.Messages_SendMessage(peer, body, randomId, reply, markup, entities, effect: effect,
                    no_webpage: text.DisableLinkPreview, silent: silent, noforwards: protect);
            }
            else
            {
                var (media, caption, entities) = await MediaAsync(content, cancellationToken);
                updates = await session.Client.Messages_SendMedia(peer, media, caption, randomId, reply, markup, entities, effect: effect,
                    silent: silent, noforwards: protect);
            }
        }

        return session.SentMessages(updates, chatId, randomIds).Select(sent =>
        {
            mapper.MessageChannels.Set(sent.id.ToString(), channel);
            return new TelegramSentMessage
            {
                MessageId = sent.id.ToString(), Channel = channel, Timestamp = MtprotoMapper.Utc(sent.date),
                MediaGroupId = sent.grouped_id == 0 ? null : sent.grouped_id.ToString()
            };
        }).ToArray();
    }

    private static OutgoingMediaKind Kind(TelegramMediaKind kind) => kind switch
    {
        TelegramMediaKind.Photo => OutgoingMediaKind.Photo,
        TelegramMediaKind.Video => OutgoingMediaKind.Video,
        TelegramMediaKind.Audio => OutgoingMediaKind.Audio,
        _ => OutgoingMediaKind.Document
    };

    private async Task<(InputMedia Media, string Caption, MessageEntity[]? Entities)> MediaAsync(TelegramOutgoingContent content,
        CancellationToken token)
    {
        switch (content)
        {
            case TelegramMediaGroupContent { Items: [var item] }:
            {
                var media = await session.PrepareMediaAsync(Kind(item.Kind), item.Uri, item.FileName, null, item.HasSpoiler, token);
                var (caption, entities) = Format(item.Caption ?? "", item.ParseMode);
                return (media, caption, entities);
            }
            case TelegramMediaGroupContent:
                throw new ArgumentException("相册至少需要一项。");
            case TelegramLocationContent location:
                if (location.LivePeriod is not null) throw new NotSupportedException("MTProto 适配器暂不支持实时位置。");
                return (new InputMediaGeoPoint { geo_point = Geo(location.Latitude, location.Longitude, location.HorizontalAccuracy) }, "", null);
            case TelegramVenueContent venue:
                return (new InputMediaVenue
                {
                    geo_point = Geo(venue.Latitude, venue.Longitude, null), title = venue.Title, address = venue.Address,
                    provider = venue.FoursquareId is not null ? "foursquare" : venue.GooglePlaceId is not null ? "gplaces" : "",
                    venue_id = venue.FoursquareId ?? venue.GooglePlaceId ?? "", venue_type = ""
                }, "", null);
            case TelegramContactContent contact:
                return (new InputMediaContact
                {
                    phone_number = contact.PhoneNumber, first_name = contact.FirstName, last_name = contact.LastName ?? "", vcard = contact.VCard ?? ""
                }, "", null);
            case TelegramDiceContent dice:
                return (new InputMediaDice { emoticon = dice.Emoji }, "", null);
            case TelegramStickerContent sticker:
                return (await session.PrepareMediaAsync(OutgoingMediaKind.Sticker, sticker.Sticker, "sticker.webp", null, false, token), "", null);
            case TelegramPollContent poll:
                return (Poll(poll), "", null);
            case TelegramInvoiceContent:
                throw new NotSupportedException("MTProto 适配器暂不支持发送账单。");
            default:
                throw new NotSupportedException($"不支持的内容类型 {content.GetType().Name}。");
        }
    }

    private static InputGeoPoint Geo(double lat, double lon, double? accuracy) => new()
    {
        lat = lat, lon = lon, accuracy_radius = (int)(accuracy ?? 0),
        flags = accuracy is null ? 0 : InputGeoPoint.Flags.has_accuracy_radius
    };

    private static InputMediaPoll Poll(TelegramPollContent poll)
    {
        if (poll.Options.Count is < 2 or > 12) throw new ArgumentException("投票选项数量必须在 2 到 12 之间。");
        var flags = (poll.IsAnonymous ? 0 : TL.Poll.Flags.public_voters)
                    | (poll.AllowsMultipleAnswers ? TL.Poll.Flags.multiple_choice : 0)
                    | (poll.Type == TelegramPollType.Quiz ? TL.Poll.Flags.quiz : 0)
                    | (poll.OpenPeriod is null ? 0 : TL.Poll.Flags.has_close_period)
                    | (poll.CloseDate is null ? 0 : TL.Poll.Flags.has_close_date);
        var result = new InputMediaPoll
        {
            poll = new TL.Poll
            {
                question = new TextWithEntities { text = poll.Question, entities = [] },
                answers = poll.Options.Select((option, index) => (PollAnswerBase)new PollAnswer
                {
                    text = new TextWithEntities { text = option, entities = [] }, option = index.ToString()
                }).ToArray(),
                flags = flags, close_period = (int)(poll.OpenPeriod?.TotalSeconds ?? 0), close_date = poll.CloseDate?.UtcDateTime ?? default
            }
        };
        if (poll.CorrectOptionIds is { Count: > 0 } correct)
        {
            result.correct_answers = [.. correct];
            result.flags |= InputMediaPoll.Flags.has_correct_answers;
        }
        if (poll.Explanation is { } explanation)
        {
            result.solution = explanation;
            result.solution_entities = [];
            result.flags |= InputMediaPoll.Flags.has_solution;
        }
        return result;
    }

    public async Task EditTextAsync(Channel channel, string messageId, string text, TelegramParseMode parseMode = TelegramParseMode.None,
        TelegramInlineKeyboard? replyMarkup = null, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var (body, entities) = Format(text, parseMode);
        cancellationToken.ThrowIfCancellationRequested();
        await MessageService.IgnoreNotModified(session.Client.Messages_EditMessage(session.InputPeer(chatId), MtprotoMapper.ParseMessageId(messageId),
            body, reply_markup: Inline(replyMarkup), entities: entities ?? []));
    }

    public Task EditCaptionAsync(Channel channel, string messageId, string? caption, TelegramParseMode parseMode = TelegramParseMode.None,
        TelegramInlineKeyboard? replyMarkup = null, CancellationToken cancellationToken = default) =>
        EditTextAsync(channel, messageId, caption ?? "", parseMode, replyMarkup, cancellationToken);

    public async Task EditReplyMarkupAsync(Channel channel, string messageId, TelegramInlineKeyboard? replyMarkup,
        CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        cancellationToken.ThrowIfCancellationRequested();
        await MessageService.IgnoreNotModified(session.Client.Messages_EditMessage(session.InputPeer(chatId), MtprotoMapper.ParseMessageId(messageId),
            reply_markup: Inline(replyMarkup) ?? new ReplyInlineMarkup { rows = [] }));
    }

    public async Task<TelegramSentMessage> ForwardAsync(Channel target, Channel source, string messageId, bool disableNotification = false,
        CancellationToken cancellationToken = default) =>
        (await ForwardCoreAsync(target, source, messageId, false, disableNotification, false, cancellationToken))[0];

    /// <summary>MTProto 的 drop_author 转发就是复制：不显示来源，媒体不重新上传。</summary>
    public async Task<string> CopyAsync(Channel target, Channel source, string messageId, TelegramSendOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options is { ReplyMarkup: not null } or { ReplyToMessageId: not null })
            throw new NotSupportedException("MTProto 复制消息暂不支持同时设置回复或键盘。");
        return (await ForwardCoreAsync(target, source, messageId, true, options?.DisableNotification == true, options?.ProtectContent == true,
            cancellationToken))[0].MessageId;
    }

    private async Task<IReadOnlyList<TelegramSentMessage>> ForwardCoreAsync(Channel target, Channel source, string messageId, bool dropAuthor,
        bool silent, bool protect, CancellationToken token)
    {
        var (toChat, topic) = MtprotoMapper.ParseChannelId(target.Id);
        var (fromChat, _) = MtprotoMapper.ParseChannelId(source.Id);
        var randomId = Helpers.RandomLong();
        token.ThrowIfCancellationRequested();
        var updates = await session.Client.Messages_ForwardMessages(session.InputPeer(fromChat), [MtprotoMapper.ParseMessageId(messageId)],
            [randomId], session.InputPeer(toChat), topic, silent: silent, drop_author: dropAuthor, noforwards: protect);
        return session.SentMessages(updates, toChat, randomId).Select(sent => new TelegramSentMessage
        {
            MessageId = sent.id.ToString(), Channel = target, Timestamp = MtprotoMapper.Utc(sent.date)
        }).ToArray();
    }

    public async Task SendChatActionAsync(Channel channel, TelegramChatAction action, CancellationToken cancellationToken = default)
    {
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channel.Id);
        SendMessageAction tl = action switch
        {
            TelegramChatAction.Typing => new SendMessageTypingAction(),
            TelegramChatAction.UploadPhoto => new SendMessageUploadPhotoAction(),
            TelegramChatAction.RecordVideo => new SendMessageRecordVideoAction(),
            TelegramChatAction.UploadVideo => new SendMessageUploadVideoAction(),
            TelegramChatAction.RecordVoice => new SendMessageRecordAudioAction(),
            TelegramChatAction.UploadVoice => new SendMessageUploadAudioAction(),
            TelegramChatAction.UploadDocument => new SendMessageUploadDocumentAction(),
            TelegramChatAction.ChooseSticker => new SendMessageChooseStickerAction(),
            TelegramChatAction.FindLocation => new SendMessageGeoLocationAction(),
            TelegramChatAction.RecordVideoNote => new SendMessageRecordRoundAction(),
            TelegramChatAction.UploadVideoNote => new SendMessageUploadRoundAction(),
            _ => new SendMessageTypingAction()
        };
        cancellationToken.ThrowIfCancellationRequested();
        await session.Client.Messages_SetTyping(session.InputPeer(chatId), tl, topic);
    }

    public async Task<TelegramPoll> StopPollAsync(Channel channel, string messageId, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var id = MtprotoMapper.ParseMessageId(messageId);
        var message = await session.GetMessageAsync(chatId, id, cancellationToken);
        if (message?.media is not MessageMediaPoll { poll: var poll }) throw new InvalidOperationException("该消息不是投票。");
        poll.flags |= TL.Poll.Flags.closed;
        var updates = await session.Client.Messages_EditMessage(session.InputPeer(chatId), id, media: new InputMediaPoll { poll = poll });
        session.Peers.Collect(updates);
        var closed = updates.UpdateList.OfType<UpdateMessagePoll>().FirstOrDefault();
        return MtprotoMapper.ToPoll(closed?.poll ?? poll, closed?.results);
    }

    public Task AnswerCallbackAsync(string interactionId, TelegramCallbackAnswer answer, CancellationToken cancellationToken = default) =>
        interactions?.AnswerAsync(interactionId, answer, cancellationToken)
        ?? throw new NotSupportedException("个人账号不能应答机器人回调。");

    public bool AutoAnswersCallbacks => interactions?.AutoAnswer == true;

    // ─── ITelegramChatApi ───

    private async Task<(long ChatId, TelegramPeerKind Kind, long PeerId)> ChatAsync(string chat, CancellationToken token)
    {
        var chatId = chat.Contains(':') && long.TryParse(chat.Split(':')[0], out var withTopic)
            ? withTopic
            : await session.ResolveChatIdAsync(chat, token);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        return (chatId, kind, id);
    }

    private static int? TopicOf(string chat) =>
        chat.Split(':') is [_, var topic] && int.TryParse(topic, out var id) ? id : null;

    private InputChannel Channel(TelegramPeerKind kind, long id) => kind == TelegramPeerKind.Channel
        ? session.Peers.InputChannel(id)
        : throw new NotSupportedException("该操作只支持超级群组和频道；普通群请先升级为超级群组。");

    public async Task<TelegramChat> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (id, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var chat = mapper.ToPlatformChat(id);
        switch (kind)
        {
            case TelegramPeerKind.BasicGroup:
            {
                var full = await session.Client.Messages_GetFullChat(peerId);
                session.Peers.Collect(full.chats.Values);
                session.Peers.Collect(full.users.Values);
                var info = (ChatFull)full.full_chat;
                return mapper.ToPlatformChat(id) with
                {
                    Description = Empty(info.about), InviteLink = (info.exported_invite as ChatInviteExported)?.link
                };
            }
            case TelegramPeerKind.Channel:
            {
                var full = await session.Client.Channels_GetFullChannel(session.Peers.InputChannel(peerId));
                session.Peers.Collect(full.chats.Values);
                session.Peers.Collect(full.users.Values);
                var info = (ChannelFull)full.full_chat;
                return mapper.ToPlatformChat(id) with
                {
                    Description = Empty(info.about), LinkedChatId = info.linked_chat_id == 0 ? null : TelegramChatIds.ToChatId(TelegramPeerKind.Channel, info.linked_chat_id),
                    SlowModeDelay = info.slowmode_seconds == 0 ? null : TimeSpan.FromSeconds(info.slowmode_seconds),
                    InviteLink = (info.exported_invite as ChatInviteExported)?.link
                };
            }
            default:
                if (session.Peers.TryGetUser(peerId, out _))
                {
                    var users = await session.Client.Users_GetUsers([session.Peers.InputUser(peerId)]);
                    session.Peers.Collect(users.OfType<TL.User>());
                    chat = mapper.ToPlatformChat(id);
                }
                return chat;
        }
    }

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    public async Task<int> GetMemberCountAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        return kind switch
        {
            TelegramPeerKind.User => 2,
            TelegramPeerKind.BasicGroup => (await session.Client.Messages_GetFullChat(peerId)).full_chat is ChatFull { participants: ChatParticipants p }
                ? p.participants.Length
                : 0,
            _ => ((ChannelFull)(await session.Client.Channels_GetFullChannel(session.Peers.InputChannel(peerId))).full_chat).participants_count
        };
    }

    public async Task<TelegramChatMember> GetMemberAsync(string chatId, string userId, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var user = MtprotoMapper.ParseUserId(userId);
        switch (kind)
        {
            case TelegramPeerKind.Channel:
                try
                {
                    var result = await session.Client.Channels_GetParticipant(session.Peers.InputChannel(peerId), session.InputPeer(user));
                    session.Peers.Collect(result.users.Values);
                    return Rights.ToChatMember(result.participant, mapper.ToPlatformUser(user));
                }
                catch (RpcException error) when (error.Message == "USER_NOT_PARTICIPANT")
                {
                    return Rights.ToChatMember((ChannelParticipantBase?)null, mapper.ToPlatformUser(user));
                }
            case TelegramPeerKind.BasicGroup:
            {
                var full = await session.Client.Messages_GetFullChat(peerId);
                session.Peers.Collect(full.users.Values);
                var participant = (full.full_chat as ChatFull)?.participants is ChatParticipants p ? p.participants.FirstOrDefault(x => x.UserId == user) : null;
                return Rights.ToChatMember(participant, mapper.ToPlatformUser(user));
            }
            default:
                return new TelegramChatMember { User = mapper.ToPlatformUser(user), Status = TelegramMemberStatus.Member, IsMember = true };
        }
    }

    public async Task<IReadOnlyList<TelegramChatMember>> GetAdministratorsAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        switch (kind)
        {
            case TelegramPeerKind.Channel:
            {
                var page = await session.Client.Channels_GetParticipants(session.Peers.InputChannel(peerId), new ChannelParticipantsAdmins(), 0, 200);
                session.Peers.Collect(page.users.Values);
                return page.participants.Select(p => Rights.ToChatMember(p, mapper.ToPlatformUser(p.UserId))).ToArray();
            }
            case TelegramPeerKind.BasicGroup:
            {
                var full = await session.Client.Messages_GetFullChat(peerId);
                session.Peers.Collect(full.users.Values);
                return (full.full_chat as ChatFull)?.participants is ChatParticipants p
                    ? p.participants.Where(x => x is ChatParticipantAdmin or ChatParticipantCreator)
                        .Select(x => Rights.ToChatMember(x, mapper.ToPlatformUser(x.UserId))).ToArray()
                    : [];
            }
            default:
                throw new NotSupportedException("私聊没有管理员。");
        }
    }

    public async Task BanMemberAsync(string chatId, string userId, DateTimeOffset? until = null, bool revokeMessages = false,
        CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var user = MtprotoMapper.ParseUserId(userId);
        if (kind == TelegramPeerKind.BasicGroup)
        {
            await session.Client.Messages_DeleteChatUser(peerId, session.Peers.InputUser(user), revokeMessages);
            return;
        }
        var channel = Channel(kind, peerId);
        await session.Client.Channels_EditBanned(channel, session.InputPeer(user),
            new ChatBannedRights { flags = ChatBannedRights.Flags.view_messages, until_date = until?.UtcDateTime ?? default });
        if (revokeMessages) await session.Client.Channels_DeleteParticipantHistory(channel, session.InputPeer(user));
    }

    public async Task UnbanMemberAsync(string chatId, string userId, bool onlyIfBanned = true, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        if (kind == TelegramPeerKind.BasicGroup) return;
        await session.Client.Channels_EditBanned(Channel(kind, peerId), session.InputPeer(MtprotoMapper.ParseUserId(userId)), new ChatBannedRights());
    }

    public async Task RestrictMemberAsync(string chatId, string userId, TelegramChatPermissions permissions, DateTimeOffset? until = null,
        CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Channels_EditBanned(Channel(kind, peerId), session.InputPeer(MtprotoMapper.ParseUserId(userId)),
            Rights.ToBanned(permissions, until));
    }

    public async Task PromoteMemberAsync(string chatId, string userId, TelegramAdminRights rights, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var user = MtprotoMapper.ParseUserId(userId);
        if (kind == TelegramPeerKind.BasicGroup)
        {
            await session.Client.Messages_EditChatAdmin(peerId, session.Peers.InputUser(user), Rights.ToAdmin(rights).flags != 0);
            return;
        }
        await session.Client.Channels_EditAdmin(Channel(kind, peerId), session.Peers.InputUser(user), Rights.ToAdmin(rights), "");
    }

    /// <summary>MTProto 的头衔随管理员权限一起设置：保留现有权限，只改头衔。</summary>
    public async Task SetAdministratorTitleAsync(string chatId, string userId, string title, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var user = MtprotoMapper.ParseUserId(userId);
        var channel = Channel(kind, peerId);
        var current = await session.Client.Channels_GetParticipant(channel, session.InputPeer(user));
        if (current.participant is not ChannelParticipantAdmin admin) throw new InvalidOperationException("只能给管理员设置头衔。");
        await session.Client.Channels_EditAdmin(channel, session.Peers.InputUser(user), admin.admin_rights, title);
    }

    public async Task SetPermissionsAsync(string chatId, TelegramChatPermissions permissions, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_EditChatDefaultBannedRights(session.InputPeer(id), Rights.ToBanned(permissions));
    }

    public async Task SetDescriptionAsync(string chatId, string? description, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_EditChatAbout(session.InputPeer(id), description ?? "");
    }

    public async Task SetPhotoAsync(string chatId, string imageUri, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        var file = await ResourceReader.ReadAsync(imageUri, "photo.jpg", session.Downloads, cancellationToken);
        InputFileBase uploaded;
        await using (var stream = file.OpenRead()) uploaded = await session.Client.UploadFileAsync(stream, file.FileName);
        var photo = new InputChatUploadedPhoto { file = uploaded, flags = InputChatUploadedPhoto.Flags.has_file };
        await EditPhotoAsync(kind, peerId, photo);
    }

    public async Task DeletePhotoAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (_, kind, peerId) = await ChatAsync(chatId, cancellationToken);
        await EditPhotoAsync(kind, peerId, null);
    }

    private async Task EditPhotoAsync(TelegramPeerKind kind, long peerId, InputChatPhotoBase? photo)
    {
        if (kind == TelegramPeerKind.BasicGroup) await session.Client.Messages_EditChatPhoto(peerId, photo);
        else await session.Client.Channels_EditPhoto(Channel(kind, peerId), photo);
    }

    public async Task PinMessageAsync(string chatId, string messageId, bool disableNotification = false, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_UpdatePinnedMessage(session.InputPeer(id), MtprotoMapper.ParseMessageId(messageId), silent: disableNotification);
    }

    public async Task UnpinMessageAsync(string chatId, string? messageId = null, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        if (messageId is null)
        {
            await UnpinAllMessagesAsync(chatId, cancellationToken);
            return;
        }
        await session.Client.Messages_UpdatePinnedMessage(session.InputPeer(id), MtprotoMapper.ParseMessageId(messageId), unpin: true);
    }

    public async Task UnpinAllMessagesAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_UnpinAllMessages(session.InputPeer(id), TopicOf(chatId));
    }

    public async Task<string> ExportInviteLinkAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        return await session.Client.Messages_ExportChatInvite(session.InputPeer(id), legacy_revoke_permanent: true) is ChatInviteExported link
            ? link.link
            : throw new InvalidOperationException("Telegram 没有返回邀请链接。");
    }

    public async Task<TelegramInviteLink> CreateInviteLinkAsync(string chatId, TelegramInviteLinkOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        options ??= new TelegramInviteLinkOptions();
        var invite = await session.Client.Messages_ExportChatInvite(session.InputPeer(id), options.ExpireDate?.UtcDateTime, options.MemberLimit,
            options.Name, request_needed: options.CreatesJoinRequest);
        return ToInviteLink(invite);
    }

    public async Task<TelegramInviteLink> EditInviteLinkAsync(string chatId, string link, TelegramInviteLinkOptions options,
        CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        var result = await session.Client.Messages_EditExportedChatInvite(session.InputPeer(id), link, options.ExpireDate?.UtcDateTime,
            options.MemberLimit, options.CreatesJoinRequest, options.Name);
        return ToInviteLink(result);
    }

    public async Task<TelegramInviteLink> RevokeInviteLinkAsync(string chatId, string link, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        return ToInviteLink(await session.Client.Messages_EditExportedChatInvite(session.InputPeer(id), link, revoked: true));
    }

    private TelegramInviteLink ToInviteLink(object result)
    {
        var invite = result switch
        {
            ChatInviteExported exported => exported,
            Messages_ExportedChatInvite { invite: ChatInviteExported exported } => exported,
            Messages_ExportedChatInviteReplaced { invite: ChatInviteExported exported } => exported,
            _ => throw new InvalidOperationException("Telegram 没有返回邀请链接。")
        };
        return new TelegramInviteLink
        {
            Link = invite.link, Name = Empty(invite.title), Creator = invite.admin_id == 0 ? null : mapper.ToPlatformUser(invite.admin_id),
            CreatesJoinRequest = invite.flags.HasFlag(ChatInviteExported.Flags.request_needed),
            IsPrimary = invite.flags.HasFlag(ChatInviteExported.Flags.permanent), IsRevoked = invite.flags.HasFlag(ChatInviteExported.Flags.revoked),
            ExpireDate = invite.expire_date == default ? null : MtprotoMapper.Utc(invite.expire_date),
            MemberLimit = invite.usage_limit == 0 ? null : invite.usage_limit, PendingJoinRequestCount = invite.requested == 0 ? null : invite.requested
        };
    }

    public async Task ApproveJoinRequestAsync(string chatId, string userId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_HideChatJoinRequest(session.InputPeer(id), session.Peers.InputUser(MtprotoMapper.ParseUserId(userId)), true);
    }

    public async Task DeclineJoinRequestAsync(string chatId, string userId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_HideChatJoinRequest(session.InputPeer(id), session.Peers.InputUser(MtprotoMapper.ParseUserId(userId)));
    }

    public async Task<TelegramForumTopic> CreateTopicAsync(string chatId, string name, int? iconColor = null, string? iconCustomEmojiId = null,
        CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        var updates = await session.Client.Messages_CreateForumTopic(session.InputPeer(id), name, Helpers.RandomLong(), iconColor,
            icon_emoji_id: iconCustomEmojiId is null ? null : long.Parse(iconCustomEmojiId));
        session.Peers.Collect(updates);
        var created = updates.UpdateList.OfType<UpdateNewMessage>().Select(u => u.message).OfType<TL.MessageService>()
            .FirstOrDefault(m => m.action is MessageActionTopicCreate) ?? throw new InvalidOperationException("Telegram 没有返回新话题。");
        var action = (MessageActionTopicCreate)created.action;
        return new TelegramForumTopic
        {
            ThreadId = created.id, Name = action.title, IconColor = action.icon_color,
            IconCustomEmojiId = action.icon_emoji_id == 0 ? null : action.icon_emoji_id.ToString()
        };
    }

    public async Task EditTopicAsync(string chatId, long threadId, string? name = null, string? iconCustomEmojiId = null,
        CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_EditForumTopic(session.InputPeer(id), checked((int)threadId), name,
            iconCustomEmojiId is null ? null : long.Parse(iconCustomEmojiId));
    }

    public async Task CloseTopicAsync(string chatId, long threadId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_EditForumTopic(session.InputPeer(id), checked((int)threadId), closed: true);
    }

    public async Task ReopenTopicAsync(string chatId, long threadId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_EditForumTopic(session.InputPeer(id), checked((int)threadId), closed: false);
    }

    public async Task DeleteTopicAsync(string chatId, long threadId, CancellationToken cancellationToken = default)
    {
        var (id, _, _) = await ChatAsync(chatId, cancellationToken);
        await session.Client.Messages_DeleteTopicHistory(session.InputPeer(id), checked((int)threadId));
    }

}

internal sealed class BotProfileApi(MtprotoSession session) : ITelegramBotProfileApi
{
    private async Task<BotCommandScope> ScopeAsync(TelegramCommandScope? scope, CancellationToken token)
    {
        scope ??= TelegramCommandScope.Default;
        async Task<InputPeer> Peer() =>
            session.InputPeer(await session.ResolveChatIdAsync(scope.ChatId ?? throw new ArgumentException("该命令范围需要 ChatId。"), token));
        return scope.Kind switch
        {
            TelegramCommandScopeKind.Default => null!, // WTelegramClient 用 null 表示 botCommandScopeDefault
            TelegramCommandScopeKind.AllPrivateChats => new BotCommandScopeUsers(),
            TelegramCommandScopeKind.AllGroupChats => new BotCommandScopeChats(),
            TelegramCommandScopeKind.AllChatAdministrators => new BotCommandScopeChatAdmins(),
            TelegramCommandScopeKind.Chat => new BotCommandScopePeer { peer = await Peer() },
            TelegramCommandScopeKind.ChatAdministrators => new BotCommandScopePeerAdmins { peer = await Peer() },
            TelegramCommandScopeKind.ChatMember => new BotCommandScopePeerUser
            {
                peer = await Peer(),
                user_id = session.Peers.InputUser(MtprotoMapper.ParseUserId(scope.UserId ?? throw new ArgumentException("该命令范围需要 UserId。")))
            },
            _ => throw new NotSupportedException("未知命令范围。")
        };
    }

    public async Task SetCommandsAsync(IReadOnlyList<TelegramBotCommand> commands, TelegramCommandScope? scope = null, string? languageCode = null,
        CancellationToken cancellationToken = default) =>
        await session.Client.Bots_SetBotCommands(await ScopeAsync(scope, cancellationToken), languageCode ?? "",
            commands.Select(c => new BotCommand { command = c.Command, description = c.Description }).ToArray());

    public async Task<IReadOnlyList<TelegramBotCommand>> GetCommandsAsync(TelegramCommandScope? scope = null, string? languageCode = null,
        CancellationToken cancellationToken = default) =>
        (await session.Client.Bots_GetBotCommands(await ScopeAsync(scope, cancellationToken), languageCode ?? ""))
        .Select(c => new TelegramBotCommand(c.command, c.description)).ToArray();

    public async Task DeleteCommandsAsync(TelegramCommandScope? scope = null, string? languageCode = null, CancellationToken cancellationToken = default) =>
        await session.Client.Bots_ResetBotCommands(await ScopeAsync(scope, cancellationToken), languageCode ?? "");

    public async Task SetBotNameAsync(string? name, string? languageCode = null, CancellationToken cancellationToken = default) =>
        await session.Client.Bots_SetBotInfo(languageCode ?? "", name: name ?? "");

    public async Task SetBotDescriptionAsync(string? description, string? languageCode = null, CancellationToken cancellationToken = default) =>
        await session.Client.Bots_SetBotInfo(languageCode ?? "", description: description ?? "");

    public async Task SetBotShortDescriptionAsync(string? description, string? languageCode = null, CancellationToken cancellationToken = default) =>
        await session.Client.Bots_SetBotInfo(languageCode ?? "", about: description ?? "");
}
