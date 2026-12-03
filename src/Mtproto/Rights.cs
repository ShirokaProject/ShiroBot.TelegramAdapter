using ShiroBot.Model.Telegram;
using TL;
using B = TL.ChatBannedRights.Flags;
using A = TL.ChatAdminRights.Flags;

namespace ShiroBot.TgOfficialAdapter.Mtproto;

/// <summary>MTProto 的禁止权限（标志表示“不允许”）与 Bot API 风格的允许权限互相转换。</summary>
internal static class Rights
{
    /// <summary>未提供（null）的权限保持允许，与 Bot API 相同。</summary>
    public static ChatBannedRights ToBanned(TelegramChatPermissions permissions, DateTimeOffset? until = null)
    {
        B flags = 0;
        void Deny(bool? allowed, B flag) { if (allowed == false) flags |= flag; }
        Deny(permissions.CanSendMessages, B.send_plain);
        Deny(permissions.CanSendAudios, B.send_audios);
        Deny(permissions.CanSendDocuments, B.send_docs);
        Deny(permissions.CanSendPhotos, B.send_photos);
        Deny(permissions.CanSendVideos, B.send_videos);
        Deny(permissions.CanSendVideoNotes, B.send_roundvideos);
        Deny(permissions.CanSendVoiceNotes, B.send_voices);
        Deny(permissions.CanSendPolls, B.send_polls);
        Deny(permissions.CanSendOtherMessages, B.send_stickers | B.send_gifs | B.send_games | B.send_inline);
        Deny(permissions.CanAddWebPagePreviews, B.embed_links);
        Deny(permissions.CanReactToMessages, B.send_reactions);
        Deny(permissions.CanChangeInfo, B.change_info);
        Deny(permissions.CanInviteUsers, B.invite_users);
        Deny(permissions.CanPinMessages, B.pin_messages);
        Deny(permissions.CanManageTopics, B.manage_topics);
        return new ChatBannedRights { flags = flags, until_date = until?.UtcDateTime ?? default };
    }

    public static TelegramChatPermissions ToPermissions(ChatBannedRights? rights)
    {
        var f = rights?.flags ?? 0;
        bool Allowed(B flag) => !f.HasFlag(flag);
        return new TelegramChatPermissions
        {
            CanSendMessages = Allowed(B.send_plain) && Allowed(B.send_messages), CanSendAudios = Allowed(B.send_audios),
            CanSendDocuments = Allowed(B.send_docs), CanSendPhotos = Allowed(B.send_photos), CanSendVideos = Allowed(B.send_videos),
            CanSendVideoNotes = Allowed(B.send_roundvideos), CanSendVoiceNotes = Allowed(B.send_voices), CanSendPolls = Allowed(B.send_polls),
            CanSendOtherMessages = Allowed(B.send_stickers) && Allowed(B.send_gifs), CanAddWebPagePreviews = Allowed(B.embed_links),
            CanReactToMessages = Allowed(B.send_reactions), CanChangeInfo = Allowed(B.change_info), CanInviteUsers = Allowed(B.invite_users),
            CanPinMessages = Allowed(B.pin_messages), CanManageTopics = Allowed(B.manage_topics)
        };
    }

    public static ChatAdminRights ToAdmin(TelegramAdminRights rights)
    {
        A flags = 0;
        void Grant(bool value, A flag) { if (value) flags |= flag; }
        Grant(rights.IsAnonymous, A.anonymous);
        Grant(rights.CanManageChat, A.other);
        Grant(rights.CanDeleteMessages, A.delete_messages);
        Grant(rights.CanManageVideoChats, A.manage_call);
        Grant(rights.CanRestrictMembers, A.ban_users);
        Grant(rights.CanPromoteMembers, A.add_admins);
        Grant(rights.CanChangeInfo, A.change_info);
        Grant(rights.CanInviteUsers, A.invite_users);
        Grant(rights.CanPostStories, A.post_stories);
        Grant(rights.CanEditStories, A.edit_stories);
        Grant(rights.CanDeleteStories, A.delete_stories);
        Grant(rights.CanPostMessages, A.post_messages);
        Grant(rights.CanEditMessages, A.edit_messages);
        Grant(rights.CanPinMessages, A.pin_messages);
        Grant(rights.CanManageTopics, A.manage_topics);
        Grant(rights.CanManageDirectMessages, A.manage_direct_messages);
        return new ChatAdminRights { flags = flags };
    }

    public static TelegramAdminRights ToAdminRights(ChatAdminRights? rights)
    {
        var f = rights?.flags ?? 0;
        return new TelegramAdminRights
        {
            IsAnonymous = f.HasFlag(A.anonymous), CanManageChat = f.HasFlag(A.other), CanDeleteMessages = f.HasFlag(A.delete_messages),
            CanManageVideoChats = f.HasFlag(A.manage_call), CanRestrictMembers = f.HasFlag(A.ban_users), CanPromoteMembers = f.HasFlag(A.add_admins),
            CanChangeInfo = f.HasFlag(A.change_info), CanInviteUsers = f.HasFlag(A.invite_users), CanPostStories = f.HasFlag(A.post_stories),
            CanEditStories = f.HasFlag(A.edit_stories), CanDeleteStories = f.HasFlag(A.delete_stories), CanPostMessages = f.HasFlag(A.post_messages),
            CanEditMessages = f.HasFlag(A.edit_messages), CanPinMessages = f.HasFlag(A.pin_messages), CanManageTopics = f.HasFlag(A.manage_topics),
            CanManageDirectMessages = f.HasFlag(A.manage_direct_messages)
        };
    }

    public static TelegramChatMember ToChatMember(ChannelParticipantBase? participant, TelegramUser user) => participant switch
    {
        ChannelParticipantCreator creator => new TelegramChatMember
        {
            User = user, Status = TelegramMemberStatus.Owner, IsMember = true, CustomTitle = Empty(creator.rank),
            AdminRights = ToAdminRights(creator.admin_rights), IsAnonymous = creator.admin_rights?.flags.HasFlag(A.anonymous) == true
        },
        ChannelParticipantAdmin admin => new TelegramChatMember
        {
            User = user, Status = TelegramMemberStatus.Administrator, IsMember = true, CustomTitle = Empty(admin.rank),
            AdminRights = ToAdminRights(admin.admin_rights), IsAnonymous = admin.admin_rights?.flags.HasFlag(A.anonymous) == true,
            CanBeEdited = admin.flags.HasFlag(ChannelParticipantAdmin.Flags.can_edit)
        },
        ChannelParticipantBanned banned when banned.banned_rights.flags.HasFlag(B.view_messages) => new TelegramChatMember
        {
            User = user, Status = TelegramMemberStatus.Banned, UntilDate = Until(banned.banned_rights.until_date)
        },
        ChannelParticipantBanned restricted => new TelegramChatMember
        {
            User = user, Status = TelegramMemberStatus.Restricted, IsMember = !restricted.flags.HasFlag(ChannelParticipantBanned.Flags.left),
            Permissions = ToPermissions(restricted.banned_rights), UntilDate = Until(restricted.banned_rights.until_date)
        },
        null or ChannelParticipantLeft => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Left },
        _ => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Member, IsMember = true, CustomTitle = Empty(participant.Rank()) }
    };

    public static TelegramChatMember ToChatMember(ChatParticipantBase? participant, TelegramUser user) => participant switch
    {
        null => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Left },
        ChatParticipantCreator => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Owner, IsMember = true, CustomTitle = Empty(participant.Rank) },
        ChatParticipantAdmin => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Administrator, IsMember = true, CustomTitle = Empty(participant.Rank) },
        _ => new TelegramChatMember { User = user, Status = TelegramMemberStatus.Member, IsMember = true, CustomTitle = Empty(participant.Rank) }
    };

    private static string? Rank(this ChannelParticipantBase participant) => participant switch
    {
        ChannelParticipant p => p.rank,
        ChannelParticipantSelf s => s.rank,
        _ => null
    };

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>MTProto 的永久用 0 或很远的时间表示。</summary>
    private static DateTimeOffset? Until(DateTime date) =>
        date == default || date > DateTime.UtcNow.AddYears(1) ? null : MtprotoMapper.Utc(date);
}
