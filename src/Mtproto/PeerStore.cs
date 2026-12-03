using System.Collections.Concurrent;
using System.Text.Json;
using ShiroBot.Model.Telegram;
using TL;
using WTelegram;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>
///     见过的用户和会话。MTProto 调用需要 access_hash，机器人无法查询任意 peer，所以在收到的更新和调用结果里收集，
///     并持久化到文件：重启后仍能给之前互动过的用户和群发消息。
/// </summary>
internal sealed class PeerStore : IPeerCollector
{
    private readonly ConcurrentDictionary<long, User> _users = new();
    private readonly ConcurrentDictionary<long, ChatBase> _chats = new();
    private readonly ConcurrentDictionary<string, long> _usernames = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _path;
    private readonly object _saveLock = new();
    private int _dirty;

    public PeerStore(string? path = null)
    {
        _path = path;
        if (path is not null && File.Exists(path)) Load(path);
    }

    public IReadOnlyDictionary<long, User> Users => _users;
    public IReadOnlyDictionary<long, ChatBase> Chats => _chats;

    public void Collect(IEnumerable<User> users)
    {
        foreach (var user in users)
        {
            if (user is null) continue;
            // min 用户的 access_hash 不能用于调用；已有完整资料时只更新名字。
            if (user.flags.HasFlag(User.Flags.min) && _users.TryGetValue(user.id, out var known) && !known.flags.HasFlag(User.Flags.min))
            {
                if (user.first_name is not null) known.first_name = user.first_name;
                if (user.last_name is not null) known.last_name = user.last_name;
                continue;
            }
            _users[user.id] = user;
            if (user.MainUsername is { Length: > 0 } name) _usernames[name] = TelegramChatIds.ToChatId(TelegramPeerKind.User, user.id);
            Interlocked.Exchange(ref _dirty, 1);
        }
    }

    public void Collect(IEnumerable<ChatBase> chats)
    {
        foreach (var chat in chats)
        {
            if (chat is null) continue;
            if (chat is Channel { flags: var flags } && flags.HasFlag(Channel.Flags.min)
                && _chats.TryGetValue(chat.ID, out var known) && known is Channel existing && !existing.flags.HasFlag(Channel.Flags.min))
                continue;
            _chats[chat.ID] = chat;
            if (chat.MainUsername is { Length: > 0 } name) _usernames[name] = ChatId(chat);
            Interlocked.Exchange(ref _dirty, 1);
        }
    }

    public bool HasUser(long id) => _users.TryGetValue(id, out var user) && !user.flags.HasFlag(User.Flags.min);
    public bool HasChat(long id) => _chats.TryGetValue(id, out var chat) && !(chat is Channel channel && channel.flags.HasFlag(Channel.Flags.min));

    public void Collect(UpdatesBase updates)
    {
        Collect(updates.Users.Values);
        Collect(updates.Chats.Values);
    }

    public bool TryGetUser(long id, out User user) => _users.TryGetValue(id, out user!);
    public bool TryGetChat(long id, out ChatBase chat) => _chats.TryGetValue(id, out chat!);
    public bool TryResolveUsername(string username, out long chatId) => _usernames.TryGetValue(username.TrimStart('@'), out chatId);

    public static long ChatId(ChatBase chat) => chat is Channel or ChannelForbidden
        ? TelegramChatIds.ToChatId(TelegramPeerKind.Channel, chat.ID)
        : TelegramChatIds.ToChatId(TelegramPeerKind.BasicGroup, chat.ID);

    public static long ChatId(Peer peer) => peer switch
    {
        PeerUser user => TelegramChatIds.ToChatId(TelegramPeerKind.User, user.user_id),
        PeerChat chat => TelegramChatIds.ToChatId(TelegramPeerKind.BasicGroup, chat.chat_id),
        PeerChannel channel => TelegramChatIds.ToChatId(TelegramPeerKind.Channel, channel.channel_id),
        _ => throw new NotSupportedException("未知的 peer 类型：" + peer?.GetType().Name)
    };

    /// <summary>
    ///     Bot API 格式的会话 ID 转为 InputPeer。用户和超级群组需要见过才有 access_hash；未见过的超级群组用 0 尝试
    ///     （机器人所在的群通常可以），未见过的用户明确报错。
    /// </summary>
    public InputPeer InputPeer(long chatId)
    {
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        return kind switch
        {
            TelegramPeerKind.User => _users.TryGetValue(id, out var user)
                ? new InputPeerUser(id, user.access_hash)
                : throw new InvalidOperationException($"还没有见过用户 {id}：MTProto 需要先收到这个用户的消息或更新，才能给对方发消息或查询对方。"),
            TelegramPeerKind.BasicGroup => new InputPeerChat(id),
            _ => new InputPeerChannel(id, _chats.TryGetValue(id, out var chat) && chat is Channel channel ? channel.access_hash : 0)
        };
    }

    public InputUserBase InputUser(long userId) => _users.TryGetValue(userId, out var user)
        ? new InputUser(userId, user.access_hash)
        : throw new InvalidOperationException($"还没有见过用户 {userId}：MTProto 需要先收到这个用户的消息或更新，才能操作对方。");

    public InputChannel InputChannel(long channelId) =>
        new(channelId, _chats.TryGetValue(channelId, out var chat) && chat is Channel channel ? channel.access_hash : 0);

    /// <summary>有改动时写入文件；可以频繁调用。</summary>
    public void SaveIfDirty()
    {
        if (_path is null || Interlocked.Exchange(ref _dirty, 0) == 0) return;
        lock (_saveLock)
        {
            var data = new StoredPeers(
                _users.Values.Where(u => !u.flags.HasFlag(User.Flags.min)).Select(u => new StoredUser(u.id, u.access_hash, u.first_name, u.last_name,
                    u.MainUsername, u.IsBot)).ToArray(),
                _chats.Values.Select(c => c switch
                {
                    Channel ch when !ch.flags.HasFlag(Channel.Flags.min) => new StoredChat(ch.id, "channel", ch.access_hash, ch.title, ch.MainUsername,
                        ch.flags.HasFlag(Channel.Flags.broadcast), ch.flags.HasFlag(Channel.Flags.forum)),
                    Chat chat => new StoredChat(chat.id, "chat", 0, chat.title, null, false, false),
                    _ => null
                }).OfType<StoredChat>().ToArray());
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(data));
            File.Move(temporary, _path, true);
        }
    }

    private void Load(string path)
    {
        StoredPeers? data;
        try { data = JsonSerializer.Deserialize<StoredPeers>(File.ReadAllText(path)); }
        catch (JsonException) { return; }
        if (data is null) return;
        foreach (var u in data.Users)
        {
            var user = new User
            {
                id = u.Id, access_hash = u.AccessHash, first_name = u.FirstName, last_name = u.LastName, username = u.Username,
                flags = User.Flags.has_access_hash | (u.IsBot ? User.Flags.bot : 0)
            };
            _users[u.Id] = user;
            if (u.Username is { Length: > 0 } name) _usernames[name] = u.Id;
        }
        foreach (var c in data.Chats)
        {
            ChatBase chat = c.Kind == "channel"
                ? new Channel
                {
                    id = c.Id, access_hash = c.AccessHash, title = c.Title, username = c.Username,
                    flags = Channel.Flags.has_access_hash | (c.IsBroadcast ? Channel.Flags.broadcast : Channel.Flags.megagroup)
                            | (c.IsForum ? Channel.Flags.forum : 0)
                }
                : new Chat { id = c.Id, title = c.Title };
            _chats[c.Id] = chat;
            if (c.Username is { Length: > 0 } name) _usernames[name] = ChatId(chat);
        }
    }

    private sealed record StoredPeers(StoredUser[] Users, StoredChat[] Chats);
    private sealed record StoredUser(long Id, long AccessHash, string? FirstName, string? LastName, string? Username, bool IsBot);
    private sealed record StoredChat(long Id, string Kind, long AccessHash, string? Title, string? Username, bool IsBroadcast, bool IsForum);
}
