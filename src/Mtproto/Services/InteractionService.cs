using ShiroBot.Model.Telegram;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Models;
using TL;
using Channel = ShiroBot.SDK.Models.Channel;
using ReactionEmoji = ShiroBot.SDK.Models.ReactionEmoji;

namespace ShiroBot.TgOfficialAdapter.Mtproto.Services;

/// <summary>按钮回调的确认。Telegram 每个回调只接受一次回答，重复确认是幂等的。</summary>
/// <param name="autoAnswer">收到回调立即发出空确认；关闭后由插件确认，可附带提示。</param>
internal sealed class InteractionService(MtprotoSession session, bool autoAnswer = true) : IMessageInteractionService
{
    private sealed class Pending(Channel? channel, int? messageId)
    {
        public Channel? Channel { get; } = channel;
        public int? MessageId { get; } = messageId;
        public DateTimeOffset Expires { get; } = DateTimeOffset.UtcNow.AddMinutes(10);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Acknowledged { get; set; }
    }

    private readonly BoundedCache<Pending> _pending = new();

    public bool AutoAnswer => autoAnswer;

    /// <summary>
    ///     登记回调。自动确认在后台发出：这里在 UpdateManager 的串行更新处理里执行，等待网络请求会挡住后面所有更新。
    /// </summary>
    internal void Register(long queryId, Channel? channel, int? messageId, Action<Exception>? onError = null)
    {
        _pending.Set(queryId.ToString(), new Pending(channel, messageId));
        if (!autoAnswer) return;
        _ = Task.Run(async () =>
        {
            try { await AcknowledgeCoreAsync(queryId.ToString(), null, default); }
            catch (Exception ex) { onError?.Invoke(ex); }
        });
    }

    public Task AcknowledgeAsync(InteractionEvent interaction, CancellationToken cancellationToken = default) =>
        AcknowledgeCoreAsync(interaction.InteractionId, null, cancellationToken);

    public Task AnswerAsync(string interactionId, TelegramCallbackAnswer answer, CancellationToken cancellationToken = default) =>
        AcknowledgeCoreAsync(interactionId, answer, cancellationToken);

    private Pending Get(string id)
    {
        if (!_pending.TryGet(id, out var pending) || pending.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Telegram 交互已过期或不属于当前适配器实例。");
        return pending;
    }

    private async Task AcknowledgeCoreAsync(string id, TelegramCallbackAnswer? answer, CancellationToken token)
    {
        var pending = Get(id);
        await pending.Gate.WaitAsync(token);
        try
        {
            if (pending.Acknowledged) return;
            await session.Client.Messages_SetBotCallbackAnswer(long.Parse(id), (int)(answer?.CacheTime?.TotalSeconds ?? 0),
                answer?.Text, answer?.Url, answer?.ShowAlert == true);
            pending.Acknowledged = true;
        }
        catch (RpcException error) when (error.Message == "QUERY_ID_INVALID")
        {
            pending.Acknowledged = true;
            throw new InvalidOperationException("Telegram 交互已过期（回调需要在 10 秒内确认）。", error);
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    internal async Task<int?> ReplyTargetAsync(InteractionReference reference, CancellationToken token)
    {
        var pending = Get(reference.InteractionId);
        if (pending.Channel is null || pending.Channel.Id != reference.Channel.Id || pending.Channel.Type != reference.Channel.Type)
            throw new NotSupportedException("该交互没有可发送回复的会话，或会话不匹配。");
        await AcknowledgeCoreAsync(reference.InteractionId, null, token);
        return pending.MessageId;
    }
}

internal sealed class ReactionService(MtprotoSession session) : IMessageReactionService
{
    public ReactionCapabilities GetReactionCapabilities(Channel channel) => ReactionCapabilities.Unicode | ReactionCapabilities.PlatformEmoji;

    public async Task SetReactionAsync(MessageReference message, ReactionEmoji emoji, bool isAdd = true, CancellationToken cancellationToken = default)
    {
        var (chatId, _) = MtprotoMapper.ParseChannelId(message.Channel.Id);
        Reaction reaction = emoji switch
        {
            UnicodeReactionEmoji unicode => new TL.ReactionEmoji { emoticon = unicode.Value },
            PlatformReactionEmoji custom when string.Equals(custom.InstanceId, message.InstanceId, StringComparison.OrdinalIgnoreCase)
                => new ReactionCustomEmoji { document_id = long.Parse(custom.Id) },
            PlatformReactionEmoji => throw new ArgumentException("平台表情不能跨实例使用。"),
            _ => throw new NotSupportedException("未知 Reaction 类型。")
        };
        cancellationToken.ThrowIfCancellationRequested();
        // 机器人只能设置一个回应；移除时清空机器人自己的回应。
        await session.Client.Messages_SendReaction(session.InputPeer(chatId), MtprotoMapper.ParseMessageId(message.MessageId),
            isAdd ? [reaction] : []);
    }
}
