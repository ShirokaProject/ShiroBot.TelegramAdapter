using ShiroBot.Model.Telegram;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using TL;
using Channel = ShiroBot.SDK.Models.Channel;

namespace ShiroBot.TgOfficialAdapter.Mtproto.Services;

/// <summary>把 UpdateManager 交来的 MTProto 更新转成 SDK 事件；没有对应模型的更新以 PlatformEvent（Kind 为 TL 类型名）发出。</summary>
internal sealed class EventService(MtprotoMapper mapper, Func<InteractionService?> getInteractions) : IEventService
{
    /// <summary>重新登录后换成新会话的映射器。</summary>
    public MtprotoMapper Mapper { get; set; } = mapper;

    /// <summary>机器人不关心、也不应发给插件的状态类更新。</summary>
    private static readonly HashSet<Type> Ignored =
    [
        typeof(UpdateMessageID), typeof(UpdateReadChannelInbox), typeof(UpdateReadHistoryInbox), typeof(UpdateReadHistoryOutbox),
        typeof(UpdateReadChannelOutbox), typeof(UpdateUserStatus), typeof(UpdateUserTyping), typeof(UpdateChatUserTyping),
        typeof(UpdateChannelUserTyping), typeof(UpdateChannel), typeof(UpdateChat), typeof(UpdateConfig), typeof(UpdatePtsChanged),
        typeof(UpdateUser), typeof(UpdateUserName), typeof(UpdateChannelMessageViews), typeof(UpdateChannelMessageForwards),
        typeof(UpdateChannelTooLong)
    ];

    public event Func<BotEvent, Task>? EventReceived;

    public async Task PublishAsync(BotEvent botEvent)
    {
        if (EventReceived is not { } handlers) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Func<BotEvent, Task>>()) await handler(botEvent);
    }

    public async Task OnUpdateAsync(Update update)
    {
        if (update is UpdateBotCallbackQuery callback && getInteractions() is { } interactions)
        {
            var chatId = PeerStore.ChatId(callback.peer);
            interactions.Register(callback.query_id, Mapper.ToChannel(chatId), callback.msg_id);
        }
        foreach (var botEvent in Map(update)) await PublishAsync(botEvent);
    }

    private PlatformEvent Platform(string kind, object raw, Channel? channel = null) => new()
    {
        Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Kind = kind, Raw = raw, Channel = channel
    };

    private T Payload<T>(T payload, Update update) where T : TelegramEventPayload => payload with
    {
        Json = TlJson.ToElement(update), JsonFormat = TelegramJsonFormat.Mtproto
    };

    internal IEnumerable<BotEvent> Map(Update update)
    {
        switch (update)
        {
            case UpdateNewMessage { message: var message }:
                foreach (var e in MapNewMessage(message)) yield return e;
                break;
            case UpdateEditMessage { message: Message edited }:
            {
                if (edited.flags.HasFlag(Message.Flags.out_)) break;
                var mapped = Mapper.ToMessageEvent(edited);
                yield return new MessageEditedEvent
                {
                    Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = mapped.Raw, MessageId = mapped.MessageId,
                    Channel = mapped.Channel, Sender = mapped.Sender, Segments = mapped.Segments,
                    EditedAt = edited.edit_date == default ? DateTimeOffset.UtcNow : MtprotoMapper.Utc(edited.edit_date)
                };
                break;
            }
            case UpdateDeleteChannelMessages deleted:
            {
                var channel = Mapper.ToChannel(TelegramChatIds.ToChatId(TelegramPeerKind.Channel, deleted.channel_id));
                foreach (var id in deleted.messages)
                    yield return new MessageDeletedEvent
                        { Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = deleted, MessageId = id.ToString(), Channel = channel };
                break;
            }
            case UpdateDeleteMessages deleted:
                // 私聊和普通群的删除更新不带会话，只能用最近收发过的消息来定位。
                foreach (var id in deleted.messages)
                    if (Mapper.MessageChannels.TryGet(id.ToString(), out var channel))
                        yield return new MessageDeletedEvent
                            { Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = deleted, MessageId = id.ToString(), Channel = channel };
                break;
            case UpdateBotCallbackQuery callback:
            {
                var chatId = PeerStore.ChatId(callback.peer);
                var data = callback.data is null ? null : System.Text.Encoding.UTF8.GetString(callback.data);
                var decoded = data is null ? ((string?)null, (string?)null) : ButtonCodec.Decode(data);
                var automatic = getInteractions()?.AutoAnswer == true;
                yield return new InteractionEvent
                {
                    Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = TlJson.ToElement(callback), Kind = "callback_query",
                    Channel = Mapper.ToChannel(chatId), InteractionId = callback.query_id.ToString(), User = Mapper.ToUser(callback.user_id),
                    ButtonId = decoded.Item1, Data = decoded.Item2, MessageId = callback.msg_id.ToString(),
                    Acknowledgement = automatic ? InteractionAcknowledgement.Acknowledged : InteractionAcknowledgement.Pending,
                    IsAutomaticallyAcknowledged = automatic, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
                };
                break;
            }
            case UpdateBotMessageReaction reaction:
                foreach (var e in MapReaction(reaction)) yield return e;
                break;
            case UpdateBotMessageReactions counts:
            {
                var channel = Mapper.ToChannel(PeerStore.ChatId(counts.peer));
                foreach (var count in counts.reactions)
                    if (ToEmoji(count.reaction) is { } emoji)
                        yield return new MessageReactionEvent
                        {
                            Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = TlJson.ToElement(counts), Kind = "reaction_count",
                            Channel = channel, MessageId = counts.msg_id.ToString(), Emoji = emoji, Count = count.count, IsAdded = count.count > 0
                        };
                break;
            }
            case UpdateChannelParticipant participant:
            {
                var chatId = TelegramChatIds.ToChatId(TelegramPeerKind.Channel, participant.channel_id);
                var user = Mapper.ToPlatformUser(participant.user_id);
                yield return Platform(participant.user_id.ToString() == Mapper.SelfId ? TelegramEventKinds.MyChatMemberUpdated : TelegramEventKinds.ChatMemberUpdated,
                    Payload(new TelegramChatMemberUpdated
                    {
                        Time = MtprotoMapper.Utc(participant.date), Chat = Mapper.ToPlatformChat(chatId), Actor = Mapper.ToPlatformUser(participant.actor_id),
                        OldMember = Rights.ToChatMember(participant.prev_participant, user), NewMember = Rights.ToChatMember(participant.new_participant, user),
                        InviteLink = InviteLink(participant.invite)
                    }, update), Mapper.ToChannel(chatId));
                break;
            }
            case UpdateChatParticipant participant:
            {
                var chatId = TelegramChatIds.ToChatId(TelegramPeerKind.BasicGroup, participant.chat_id);
                var user = Mapper.ToPlatformUser(participant.user_id);
                yield return Platform(participant.user_id.ToString() == Mapper.SelfId ? TelegramEventKinds.MyChatMemberUpdated : TelegramEventKinds.ChatMemberUpdated,
                    Payload(new TelegramChatMemberUpdated
                    {
                        Time = MtprotoMapper.Utc(participant.date), Chat = Mapper.ToPlatformChat(chatId), Actor = Mapper.ToPlatformUser(participant.actor_id),
                        OldMember = Rights.ToChatMember(participant.prev_participant, user), NewMember = Rights.ToChatMember(participant.new_participant, user),
                        InviteLink = InviteLink(participant.invite)
                    }, update), Mapper.ToChannel(chatId));
                break;
            }
            case UpdateBotChatInviteRequester request:
            {
                var chatId = PeerStore.ChatId(request.peer);
                yield return Platform(TelegramEventKinds.ChatJoinRequest, Payload(new TelegramChatJoinRequest
                {
                    Time = MtprotoMapper.Utc(request.date), Chat = Mapper.ToPlatformChat(chatId), User = Mapper.ToPlatformUser(request.user_id),
                    UserChatId = request.user_id, Bio = string.IsNullOrEmpty(request.about) ? null : request.about, InviteLink = InviteLink(request.invite)
                }, update), Mapper.ToChannel(chatId));
                break;
            }
            case UpdateMessagePoll poll when poll.poll is not null:
                yield return Platform(TelegramEventKinds.Poll, Payload(new TelegramPollUpdated
                {
                    Time = DateTimeOffset.UtcNow, Poll = MtprotoMapper.ToPoll(poll.poll, poll.results)
                }, update));
                break;
            case UpdateMessagePollVote vote:
                yield return Platform(TelegramEventKinds.PollAnswer, Payload(new TelegramPollAnswer
                {
                    Time = DateTimeOffset.UtcNow, PollId = vote.poll_id.ToString(),
                    User = vote.peer is PeerUser voter ? Mapper.ToPlatformUser(voter.user_id) : null,
                    VoterChat = vote.peer is PeerUser or null ? null : Mapper.ToPlatformChat(PeerStore.ChatId(vote.peer)),
                    OptionIds = vote.positions ?? []
                }, update));
                break;
            default:
                if (!Ignored.Contains(update.GetType())) yield return Platform(update.GetType().Name, TlJson.ToElement(update));
                break;
        }
    }

    private IEnumerable<BotEvent> MapNewMessage(MessageBase message)
    {
        switch (message)
        {
            case Message { flags: var flags } when flags.HasFlag(Message.Flags.out_):
                // 自己发出的消息（含其他会话发出的）不作为入站事件，但要记住所在会话以便识别删除。
                Mapper.MessageChannels.Set(message.ID.ToString(), Mapper.ToChannel(PeerStore.ChatId(message.Peer)));
                break;
            case Message normal:
                yield return Mapper.ToMessageEvent(normal);
                break;
            case TL.MessageService service:
            {
                var chatId = PeerStore.ChatId(service.peer_id);
                var channel = Mapper.ToChannel(chatId);
                var actor = service.from_id is PeerUser from ? from.user_id.ToString() : null;
                switch (service.action)
                {
                    case MessageActionChatAddUser add:
                        foreach (var user in add.users)
                            yield return new MemberJoinedEvent
                            {
                                Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = TlJson.ToElement(service), Channel = channel,
                                UserId = user.ToString(), OperatorId = actor == user.ToString() ? null : actor
                            };
                        break;
                    case MessageActionChatJoinedByLink or MessageActionChatJoinedByRequest when actor is not null:
                        yield return new MemberJoinedEvent
                        {
                            Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = TlJson.ToElement(service), Channel = channel, UserId = actor
                        };
                        break;
                    case MessageActionChatDeleteUser left:
                        yield return new MemberLeftEvent
                        {
                            Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = TlJson.ToElement(service), Channel = channel,
                            UserId = left.user_id.ToString(), OperatorId = actor == left.user_id.ToString() ? null : actor
                        };
                        break;
                    default:
                        yield return Platform(service.action.GetType().Name, TlJson.ToElement(service), channel);
                        break;
                }
                break;
            }
        }
    }

    private IEnumerable<BotEvent> MapReaction(UpdateBotMessageReaction reaction)
    {
        var channel = Mapper.ToChannel(PeerStore.ChatId(reaction.peer));
        var user = reaction.actor is null ? null : Mapper.ToSender(reaction.actor);
        var raw = TlJson.ToElement(reaction);
        var old = reaction.old_reactions ?? [];
        var current = reaction.new_reactions ?? [];
        foreach (var (items, other, added) in new[] { (current, old, true), (old, current, false) })
        foreach (var item in items.Where(r => !other.Any(o => Same(o, r))))
            if (ToEmoji(item) is { } emoji)
                yield return new MessageReactionEvent
                {
                    Platform = MtprotoMapper.PlatformId, SelfId = Mapper.SelfId, Raw = raw, Kind = added ? "reaction_add" : "reaction_remove",
                    Channel = channel, MessageId = reaction.msg_id.ToString(), IsAdded = added, User = user, Emoji = emoji
                };
    }

    private static bool Same(Reaction a, Reaction b) => (a, b) switch
    {
        (TL.ReactionEmoji x, TL.ReactionEmoji y) => x.emoticon == y.emoticon,
        (ReactionCustomEmoji x, ReactionCustomEmoji y) => x.document_id == y.document_id,
        _ => a.GetType() == b.GetType()
    };

    private static ShiroBot.SDK.Models.ReactionEmoji? ToEmoji(Reaction reaction) => reaction switch
    {
        TL.ReactionEmoji emoji => new UnicodeReactionEmoji(emoji.emoticon),
        ReactionCustomEmoji custom => new PlatformReactionEmoji(custom.document_id.ToString(), ""),
        _ => null
    };

    private TelegramInviteLink? InviteLink(ExportedChatInvite? invite) => invite switch
    {
        ChatInviteExported link => new TelegramInviteLink
        {
            Link = link.link, Name = string.IsNullOrEmpty(link.title) ? null : link.title,
            Creator = link.admin_id == 0 ? null : Mapper.ToPlatformUser(link.admin_id),
            CreatesJoinRequest = link.flags.HasFlag(ChatInviteExported.Flags.request_needed),
            IsPrimary = link.flags.HasFlag(ChatInviteExported.Flags.permanent), IsRevoked = link.flags.HasFlag(ChatInviteExported.Flags.revoked),
            ExpireDate = link.expire_date == default ? null : MtprotoMapper.Utc(link.expire_date),
            MemberLimit = link.usage_limit == 0 ? null : link.usage_limit, PendingJoinRequestCount = link.requested == 0 ? null : link.requested
        },
        _ => null
    };
}
