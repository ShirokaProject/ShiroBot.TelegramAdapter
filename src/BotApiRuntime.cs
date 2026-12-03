using ShiroBot.TgMtProto;
using ShiroBot.TgOfficialAdapter.Mtproto;
using ShiroBot.TgOfficialAdapter.Services;
using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.TgOfficialAdapter;

/// <summary>Bot API 连接方式：HTTP 长轮询，可接自建 Bot API Server。由 <see cref="TgOfficialAdapter"/> 按配置选用。</summary>
internal sealed class BotApiRuntime : ITelegramRuntime
{
    private MtprotoFileTransport? _largeFiles;
    private readonly TelegramMapper _mapper = new();
    private readonly TelegramEventService _events;
    private TelegramClient? _client;
    private TelegramInteractionService? _interactions;
    private TelegramReactionService? _reactions;
    private TelegramModelApi? _model;
    private CancellationTokenSource? _pollingTokenSource;
    private Task? _pollingTask;
    private IMessageService? _message;
    private IChannelService? _channel;
    private IUserService? _user;

    public BotApiRuntime(TgOfficialAdapterConfig config)
    {
        CurrentConfigValue = config;
        _events = new TelegramEventService(_mapper, () => _interactions);
    }

    public string Platform => TelegramMapper.PlatformId;
    public IMessageService Message => _message ?? throw NotStarted();
    public IChannelService Channel => _channel ?? throw NotStarted();
    public IUserService User => _user ?? throw NotStarted();
    public IEventService Event => _events;
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;

    /// <summary>宿主在每次启动前注入；为空时（如测试中直接构造）适配器自行管理轮询任务。</summary>
    public IPluginLifetime Lifetime { get; set; } = null!;
    public TgOfficialAdapterConfig CurrentConfigValue { get; }

    public TService? GetExtension<TService>() where TService : class => this as TService ?? _client as TService ?? _message as TService ?? _user as TService ?? _interactions as TService ?? _reactions as TService ?? _model as TService;

    public async Task StartAsync()
    {
        if (_pollingTokenSource is not null)
            throw new InvalidOperationException("Telegram 适配器已启动。");
        var config = CurrentConfigValue;
        if (string.IsNullOrWhiteSpace(config.BotToken))
            throw new InvalidOperationException("请在适配器配置中填写 BotToken。");

        try
        {
            _client = new TelegramClient(config.BotToken, config.ApiBaseUrl, proxy: config.Proxy,
                serverFileDirectory: config.ServerFileDirectory, localFileDirectory: config.LocalFileDirectory);
            _interactions = new TelegramInteractionService(_client, config.AutoAnswerCallbacks);
            _model = new TelegramModelApi(_client, _mapper, _interactions);
            _reactions = new TelegramReactionService(_client);
            if (config.UsesHybrid)
            {
                var dataDirectory = Path.Combine(Path.GetDirectoryName(Config?.ConfigPath) is { Length: > 0 } dir ? dir : AppContext.BaseDirectory, "mtproto");
                _largeFiles = MtprotoFileTransport.Create(config.ToMtproto(), dataDirectory, warning => Logger.Warning(warning));
            }
            _message = new TelegramMessageService(_client, _mapper, _interactions) { LargeFiles = _largeFiles };
            _channel = new TelegramChannelService(_client, _mapper);
            _user = new TelegramUserService(_client, _mapper);
            var self = await User.GetSelfAsync();
            _mapper.SelfId = self.Id;
            Logger.Success($"Telegram 登录成功 - {self.Name} ({self.Id})" + (_largeFiles is null ? "" : "，超过 Bot API 上限的文件改走 MTProto"));
            _events.Attach(_client);
            IPluginLifetime? lifetime = Lifetime;
            _pollingTokenSource = lifetime is null
                ? new CancellationTokenSource()
                : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Stopping);
            var client = _client;
            var token = _pollingTokenSource.Token;
            // 交给宿主生命周期登记后，停止或热重载时宿主也会等待轮询结束。
            _pollingTask = lifetime is null
                ? RunPollingLoopAsync(client, token)
                : lifetime.Run(_ => RunPollingLoopAsync(client, token));
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    public async Task StopAsync()
    {
        _pollingTokenSource?.Cancel();
        try
        {
            if (_pollingTask is not null) await _pollingTask;
        }
        finally
        {
            if (_client is not null) _events.Detach(_client);
            _model?.Detach();
            _model = null;
            if (_largeFiles is not null) await _largeFiles.DisposeAsync();
            _largeFiles = null;
            _pollingTokenSource?.Dispose();
            _client?.Dispose();
            _pollingTokenSource = null;
            _pollingTask = null;
            _client = null;
            _message = null;
            _channel = null;
            _user = null;
            _mapper.SelfId = null;
            _mapper.Users.Clear();
            _mapper.Usernames.Clear();
            _mapper.Chats.Clear();
            _mapper.Uploads.Clear();
            _mapper.Files.Clear();
            _interactions = null;
            _reactions = null;
        }
    }

    private async Task RunPollingLoopAsync(TelegramClient client, CancellationToken token)
    {
        var failures = 0;
        var offline = false;
        while (!token.IsCancellationRequested)
        {
            var delay = PollingRetryBase;
            try
            {
                await client.RunLongPollingAsync(token, () =>
                {
                    if (offline) Logger.Success("Telegram 长轮询已恢复。");
                    failures = 0;
                    offline = false;
                });
                if (!token.IsCancellationRequested) Logger.Warning("Telegram 长轮询 连接已断开，准备重连。");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                delay = PollingRetryDelay(failures, ex);
                Logger.Error($"Telegram 长轮询异常{PollingHint(ex)}: {ex.GetType().Name}: {ex.Message}，{delay.TotalSeconds:0} 秒后重试。");
                // 连续失败只上报一次下线，恢复后再失败才再次上报。
                if (!offline)
                {
                    offline = true;
                    await _events.PublishAsync(new ShiroBot.SDK.Models.BotOfflineEvent { Platform = Platform, SelfId = _mapper.SelfId, Reason = ex.GetType().Name });
                }
            }
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    internal static readonly TimeSpan PollingRetryBase = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan PollingRetryMax = TimeSpan.FromMinutes(5);

    /// <summary>连续失败时按 5、10、20… 秒退避，最长 5 分钟；Telegram 给出更长的 retry_after 时按它等待。</summary>
    internal static TimeSpan PollingRetryDelay(int failures, Exception error)
    {
        var backoff = TimeSpan.FromSeconds(Math.Min(PollingRetryMax.TotalSeconds,
            PollingRetryBase.TotalSeconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 16))));
        return error is TelegramApiException { RetryAfter: { } retryAfter } && retryAfter > backoff ? retryAfter : backoff;
    }

    private static string PollingHint(Exception error) => error switch
    {
        TelegramApiException { ErrorCode: 409 } => "（这个 Bot Token 正被另一个实例长轮询，或设置了 webhook：停掉另一个实例，或调用 deleteWebhook）",
        TelegramApiException { ErrorCode: 401 } => "（Bot Token 无效或已在 @BotFather 重置）",
        _ => ""
    };

    private static InvalidOperationException NotStarted() => new("Telegram 适配器尚未启动。");
}
