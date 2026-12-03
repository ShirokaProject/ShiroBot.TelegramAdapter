using System.Text;
using ShiroBot.Model.Telegram;
using TL;
using Channel = ShiroBot.SDK.Models.Channel;

namespace ShiroBot.TgMtProto.Services;

internal sealed class UserAccountApi(MtprotoSession session, MtprotoMapper mapper) : ITelegramAccountApi
{
    internal static async Task<long[]> GetDialogIdsAsync(MtprotoSession session, int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();
        var dialogs = await session.Client.Messages_GetAllDialogs().WaitAsync(token);
        session.Peers.Collect(dialogs.users.Values);
        session.Peers.Collect(dialogs.chats.Values);
        return dialogs.Dialogs.OfType<Dialog>().Take(limit).Select(dialog => PeerStore.ChatId(dialog.peer)).ToArray();
    }

    internal static async Task<User[]> LoadContactsAsync(MtprotoSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await session.Client.Contacts_GetContacts(0).WaitAsync(token);
        if (result is not Contacts_Contacts contacts) return [];
        session.Peers.Collect(contacts.users.Values);
        return contacts.contacts.Select(contact => contacts.users.GetValueOrDefault(contact.user_id)).OfType<User>().ToArray();
    }

    public async Task<IReadOnlyList<TelegramChat>> GetDialogsAsync(int limit = 100, CancellationToken cancellationToken = default) =>
        (await GetDialogIdsAsync(session, limit, cancellationToken)).Select(mapper.ToPlatformChat).ToArray();

    public async Task<IReadOnlyList<TelegramUser>> GetContactsAsync(CancellationToken cancellationToken = default) =>
        (await LoadContactsAsync(session, cancellationToken)).Select(MtprotoMapper.ToPlatformUser).ToArray();

    public async Task<TelegramChat> JoinChatAsync(string inviteLinkOrUsername, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inviteLinkOrUsername);
        cancellationToken.ThrowIfCancellationRequested();
        var target = inviteLinkOrUsername.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Host.Equals("t.me", StringComparison.OrdinalIgnoreCase))
        {
            var path = uri.AbsolutePath.Trim('/');
            var hash = path.StartsWith('+') ? path[1..]
                : path.StartsWith("joinchat/", StringComparison.OrdinalIgnoreCase) ? path[9..] : null;
            if (hash is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(hash);
                var updates = JoinUpdates(await session.Client.Messages_ImportChatInvite(hash));
                session.Peers.Collect(updates);
                var chat = updates.Chats.Values.FirstOrDefault()
                    ?? throw new InvalidOperationException("Telegram 没有返回已加入的群组或频道。");
                var kind = chat is TL.Channel ? TelegramPeerKind.Channel : TelegramPeerKind.BasicGroup;
                return mapper.ToPlatformChat(TelegramChatIds.ToChatId(kind, chat.ID));
            }
            target = path;
        }

        var chatId = await session.ResolveChatIdAsync(target.TrimStart('@'), cancellationToken);
        var (peerKind, peerId) = TelegramChatIds.ToPeer(chatId);
        if (peerKind != TelegramPeerKind.Channel) throw new ArgumentException("请提供群组邀请链接或公开频道的用户名。");
        session.Peers.Collect(JoinUpdates(await session.Client.Channels_JoinChannel(session.Peers.InputChannel(peerId))));
        return mapper.ToPlatformChat(chatId);
    }

    private static UpdatesBase JoinUpdates(Messages_ChatInviteJoinResult result) =>
        result is Messages_ChatInviteJoinResultOk joined ? joined.updates
            : throw new NotSupportedException("这个邀请要求在 Telegram 客户端完成额外验证。");

    public async Task MarkAsReadAsync(Channel channel, string? maxMessageId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, topicId) = MtprotoMapper.ParseChannelId(channel.Id);
        var maxId = maxMessageId is null ? int.MaxValue : MtprotoMapper.ParseMessageId(maxMessageId);
        var (kind, id) = TelegramChatIds.ToPeer(chatId);
        if (topicId is { } topic)
            await session.Client.Messages_ReadDiscussion(session.InputPeer(chatId), topic, maxId);
        else if (kind == TelegramPeerKind.Channel)
            await session.Client.Channels_ReadHistory(session.Peers.InputChannel(id), maxId);
        else
            await session.Client.Messages_ReadHistory(session.InputPeer(chatId), maxId);
    }

    public async Task<string?> PressCallbackButtonAsync(Channel channel, string messageId, string callbackData,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatId, _) = MtprotoMapper.ParseChannelId(channel.Id);
        var response = await session.Client.Messages_GetBotCallbackAnswer(session.InputPeer(chatId),
            MtprotoMapper.ParseMessageId(messageId), Encoding.UTF8.GetBytes(callbackData));
        return response.message;
    }
}
