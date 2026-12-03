using ShiroBot.Model.Telegram;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using TL;
using Channel = ShiroBot.SDK.Models.Channel;
using User = ShiroBot.SDK.Models.User;

namespace ShiroBot.TgMtProto.Services;

internal sealed class ChannelService(MtprotoSession session, MtprotoMapper mapper) : IChannelService
{
    /// <summary>GetMembersAsync 最多返回的成员数，避免大群一次拉取过多。</summary>
    internal const int MaxMembers = 10_000;

    public async Task<IReadOnlyList<Channel>> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        if (!session.IsUser) throw new NotSupportedException("Telegram 机器人账号不能列出所在的会话。");
        return (await UserAccountApi.GetDialogIdsAsync(session, int.MaxValue, cancellationToken))
            .Select(id => mapper.ToChannel(id)).ToArray();
    }

    public async Task<Channel?> GetChannelAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channelId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            switch (kind)
            {
                case TelegramPeerKind.User:
                    // 没见过的用户没有 access_hash，无法查询。
                    if (!session.Peers.TryGetUser(id, out _)) return null;
                    session.Peers.Collect((await session.Client.Users_GetUsers([session.Peers.InputUser(id)])).OfType<TL.User>());
                    break;
                case TelegramPeerKind.BasicGroup:
                    session.Peers.Collect((await session.Client.Messages_GetChats([id])).chats.Values);
                    break;
                default:
                    session.Peers.Collect((await session.Client.Channels_GetChannels([session.Peers.InputChannel(id)])).chats.Values);
                    break;
            }
        }
        catch (RpcException error) when (error.Code == 400) { return null; }
        if (kind == TelegramPeerKind.User)
            return Channel.Direct(chatId.ToString()) with { Name = mapper.ToUser(id).Name };
        return mapper.ToChannel(chatId, topic);
    }

    public async Task<IReadOnlyList<Member>> GetMembersAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channelId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        switch (kind)
        {
            case TelegramPeerKind.User:
                return [new Member(mapper.ToUser(session.SelfChatId)), new Member(mapper.ToUser(id))];
            case TelegramPeerKind.BasicGroup:
            {
                var full = await session.Client.Messages_GetFullChat(id);
                session.Peers.Collect(full.users.Values);
                return full.full_chat is ChatFull { participants: ChatParticipants participants }
                    ? participants.participants.Select(ToMember).ToArray()
                    : throw new NotSupportedException("Telegram 没有返回这个群的成员列表。");
            }
            default:
            {
                var channel = session.Peers.InputChannel(id);
                var members = new List<Member>();
                while (members.Count < MaxMembers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = await session.Client.Channels_GetParticipants(channel, new ChannelParticipantsRecent(), members.Count, 200);
                    if (page is null || page.participants.Length == 0) break;
                    session.Peers.Collect(page.users.Values);
                    members.AddRange(page.participants.Select(ToMember).OfType<Member>());
                    if (members.Count >= page.count) break;
                }
                return members;
            }
        }
    }

    public async Task<Member?> GetMemberAsync(string channelId, string userId, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channelId);
        var user = MtprotoMapper.ParseUserId(userId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        cancellationToken.ThrowIfCancellationRequested();
        switch (kind)
        {
            case TelegramPeerKind.User:
                return user == id || user == session.SelfChatId ? new Member(mapper.ToUser(user)) : null;
            case TelegramPeerKind.BasicGroup:
                return (await GetMembersAsync(channelId, cancellationToken)).FirstOrDefault(m => m.User.Id == userId);
            default:
                try
                {
                    var result = await session.Client.Channels_GetParticipant(session.Peers.InputChannel(id), session.InputPeer(user));
                    session.Peers.Collect(result.users.Values);
                    return ToMember(result.participant);
                }
                catch (RpcException error) when (error.Message == "USER_NOT_PARTICIPANT") { return null; }
        }
    }

    private Member ToMember(ChatParticipantBase participant) => new(mapper.ToUser(participant.UserId))
    {
        Nick = string.IsNullOrEmpty(participant.Rank) ? null : participant.Rank,
        Role = participant switch
        {
            ChatParticipantCreator => MemberRole.Owner,
            ChatParticipantAdmin => MemberRole.Admin,
            _ => MemberRole.Member
        }
    };

    private Member? ToMember(ChannelParticipantBase participant) => participant switch
    {
        ChannelParticipantLeft => null,
        ChannelParticipantBanned { banned_rights.flags: var flags } when flags.HasFlag(ChatBannedRights.Flags.view_messages) => null,
        ChannelParticipantCreator creator => new Member(mapper.ToUser(creator.user_id)) { Role = MemberRole.Owner, Nick = Rank(creator.rank) },
        ChannelParticipantAdmin admin => new Member(mapper.ToUser(admin.user_id)) { Role = MemberRole.Admin, Nick = Rank(admin.rank) },
        ChannelParticipantBanned { peer: PeerUser banned } => new Member(mapper.ToUser(banned.user_id)),
        _ when participant.UserId != 0 => new Member(mapper.ToUser(participant.UserId)),
        _ => null
    };

    private static string? Rank(string? rank) => string.IsNullOrEmpty(rank) ? null : rank;

    public async Task SetChannelNameAsync(string channelId, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var (chatId, topic) = MtprotoMapper.ParseChannelId(channelId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        cancellationToken.ThrowIfCancellationRequested();
        if (topic is { } topicId)
        {
            await session.Client.Messages_EditForumTopic(session.InputPeer(chatId), topicId, title: name);
            return;
        }
        switch (kind)
        {
            case TelegramPeerKind.BasicGroup: await session.Client.Messages_EditChatTitle(id, name); break;
            case TelegramPeerKind.Channel: await session.Client.Channels_EditTitle(session.Peers.InputChannel(id), name); break;
            default: throw new NotSupportedException("私聊没有可修改的名称。");
        }
    }

    public async Task KickMemberAsync(string channelId, string userId, CancellationToken cancellationToken = default)
    {
        var (kind, id, user) = Target(channelId, userId);
        cancellationToken.ThrowIfCancellationRequested();
        if (kind == TelegramPeerKind.BasicGroup)
        {
            await session.Client.Messages_DeleteChatUser(id, session.Peers.InputUser(user));
            return;
        }
        // 封禁后立即解除：移出群，但允许之后重新加入。
        var channel = session.Peers.InputChannel(id);
        await session.Client.Channels_EditBanned(channel, session.InputPeer(user), new ChatBannedRights { flags = ChatBannedRights.Flags.view_messages });
        await session.Client.Channels_EditBanned(channel, session.InputPeer(user), new ChatBannedRights());
    }

    public async Task MuteMemberAsync(string channelId, string userId, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (duration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        var (kind, id, user) = Target(channelId, userId);
        if (kind != TelegramPeerKind.Channel) throw new NotSupportedException("普通群不支持禁言，请先升级为超级群组。");
        cancellationToken.ThrowIfCancellationRequested();
        // Telegram 把 30 秒以内或 366 天以上视为永久；解除禁言传空权限。
        var rights = duration == TimeSpan.Zero
            ? new ChatBannedRights()
            : new ChatBannedRights
            {
                flags = MuteFlags,
                until_date = DateTime.UtcNow + (duration < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : duration)
            };
        await session.Client.Channels_EditBanned(session.Peers.InputChannel(id), session.InputPeer(user), rights);
    }

    internal const ChatBannedRights.Flags MuteFlags = ChatBannedRights.Flags.send_messages | ChatBannedRights.Flags.send_media
        | ChatBannedRights.Flags.send_stickers | ChatBannedRights.Flags.send_gifs | ChatBannedRights.Flags.send_games
        | ChatBannedRights.Flags.send_inline | ChatBannedRights.Flags.send_polls | ChatBannedRights.Flags.send_photos
        | ChatBannedRights.Flags.send_videos | ChatBannedRights.Flags.send_roundvideos | ChatBannedRights.Flags.send_audios
        | ChatBannedRights.Flags.send_voices | ChatBannedRights.Flags.send_docs | ChatBannedRights.Flags.send_plain;

    public async Task BanMemberAsync(string channelId, string userId, CancellationToken cancellationToken = default)
    {
        var (kind, id, user) = Target(channelId, userId);
        cancellationToken.ThrowIfCancellationRequested();
        if (kind == TelegramPeerKind.BasicGroup)
        {
            // 普通群没有封禁列表，只能移出。
            await session.Client.Messages_DeleteChatUser(id, session.Peers.InputUser(user));
            return;
        }
        await session.Client.Channels_EditBanned(session.Peers.InputChannel(id), session.InputPeer(user),
            new ChatBannedRights { flags = ChatBannedRights.Flags.view_messages });
    }

    public async Task UnbanMemberAsync(string channelId, string userId, CancellationToken cancellationToken = default)
    {
        var (kind, id, user) = Target(channelId, userId);
        if (kind == TelegramPeerKind.BasicGroup) return;
        cancellationToken.ThrowIfCancellationRequested();
        await session.Client.Channels_EditBanned(session.Peers.InputChannel(id), session.InputPeer(user), new ChatBannedRights());
    }

    public async Task LeaveChannelAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channelId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        cancellationToken.ThrowIfCancellationRequested();
        switch (kind)
        {
            case TelegramPeerKind.BasicGroup: await session.Client.Messages_DeleteChatUser(id, new InputUserSelf()); break;
            case TelegramPeerKind.Channel: await session.Client.Channels_LeaveChannel(session.Peers.InputChannel(id)); break;
            default: throw new NotSupportedException("不能退出私聊。");
        }
    }

    private static (TelegramPeerKind Kind, long Id, long UserId) Target(string channelId, string userId)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(channelId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        if (kind == TelegramPeerKind.User) throw new NotSupportedException("私聊没有成员管理。");
        return (kind, id, MtprotoMapper.ParseUserId(userId));
    }
}

internal sealed class UserService(MtprotoSession session, MtprotoMapper mapper) : IUserService
{
    public Task<User> GetSelfAsync(CancellationToken cancellationToken = default) => Task.FromResult(MtprotoMapper.ToUser(session.Self));

    /// <summary>见过的用户可以向服务器查询最新资料；没见过的用户机器人没有 access_hash，无法查询。</summary>
    public async Task<User?> GetUserAsync(string userId, CancellationToken cancellationToken = default)
    {
        var id = MtprotoMapper.ParseUserId(userId);
        if (!session.Peers.TryGetUser(id, out _)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var users = await session.Client.Users_GetUsers([session.Peers.InputUser(id)]);
        session.Peers.Collect(users.OfType<TL.User>());
        return mapper.ToUser(id);
    }

    public async Task<IReadOnlyList<User>> GetFriendsAsync(CancellationToken cancellationToken = default)
    {
        if (!session.IsUser) throw new NotSupportedException("Telegram 机器人没有好友列表。");
        return (await UserAccountApi.LoadContactsAsync(session, cancellationToken)).Select(MtprotoMapper.ToUser).ToArray();
    }

    public Task AcceptFriendRequestAsync(string token, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Telegram 机器人没有好友申请。");

    public Task RejectFriendRequestAsync(string token, string? reason = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Telegram 机器人没有好友申请。");
}
