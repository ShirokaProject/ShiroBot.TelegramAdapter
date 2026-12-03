using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using ShiroBot.TgMtProto.Services;
using TL;
using MessageService = ShiroBot.TgMtProto.Services.MessageService;
using WTelegram;

namespace ShiroBot.TgMtProto;

/// <summary>MTProto 连接、重连和 SDK 服务的生命周期。</summary>
internal sealed class MtprotoRuntime : ITelegramRuntime
{
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReconnectMax = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(10);

    private readonly EventService _events;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private MtprotoMapper? _mapper;
    private MtprotoSession? _session;
    private InteractionService? _interactions;
    private ReactionService? _reactions;
    private ModelApi? _model;
    private UserAccountApi? _account;
    private BotProfileApi? _botProfile;
    private MessageService? _message;
    private ChannelService? _channel;
    private UserService? _user;
    private CancellationTokenSource? _stopping;
    private MediaServer? _media;
    private Task? _background;
    private int _reconnecting;

    public MtprotoRuntime(MtprotoAdapterConfig config)
    {
        CurrentConfigValue = config;
        _events = new EventService(new MtprotoMapper(new PeerStore(null)), () => _interactions);
    }

    public string Platform => MtprotoMapper.PlatformId;
    public IMessageService Message => _message ?? throw NotStarted();
    public IChannelService Channel => _channel ?? throw NotStarted();
    public IUserService User => _user ?? throw NotStarted();
    public IEventService Event => _events;
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;
    public IPluginLifetime Lifetime { get; set; } = null!;
    public MtprotoAdapterConfig CurrentConfigValue { get; }

    /// <summary>除 SDK 服务和 Telegram Model 接口外，也可取得 <see cref="WTelegram.Client"/> 直接调用 MTProto 方法。</summary>
    public TService? GetExtension<TService>() where TService : class =>
        this as TService ?? _model as TService ?? _account as TService ?? _botProfile as TService
        ?? _message as TService ?? _interactions as TService ?? _reactions as TService
        ?? _session?.Client as TService;

    private string DataDirectory =>
        Path.Combine(Path.GetDirectoryName(Config?.ConfigPath) is { Length: > 0 } dir ? dir : AppContext.BaseDirectory, "mtproto");

    public async Task StartAsync()
    {
        if (_stopping is not null) throw new InvalidOperationException("Telegram MTProto 连接已启动。");
        Helpers.Log = WTelegramLog;
        if (CurrentConfigValue.DebugLog)
        {
            Directory.CreateDirectory(DataDirectory);
            var path = Path.Combine(DataDirectory, "wtelegram.log");
            _debugLog = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            Logger.Info("MTProto 调试日志写入 " + path);
        }
        IPluginLifetime? lifetime = Lifetime;
        _stopping = lifetime is null ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(lifetime.Stopping);
        try
        {
            _media = MediaServer.Start(
                (media, token) => (_session ?? throw NotStarted()).DownloadAsync(media, token),
                error => Logger.Warning(error));
            await ConnectAsync();
            var token = _stopping.Token;
            _background = lifetime is null ? SaveLoopAsync(token) : lifetime.Run(_ => SaveLoopAsync(token));
        }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task ConnectAsync()
    {
        var config = CurrentConfigValue;
        if (!config.IsUser && string.IsNullOrWhiteSpace(config.BotToken))
            throw new InvalidOperationException("请在适配器配置中填写 Bot Token。");
        await _sessionGate.WaitAsync();
        try
        {
            var session = await MtprotoSession.StartAsync(config, DataDirectory, OnUpdateAsync, WTelegramLog);
            session.Media = _media;
            var media = _media;
            var mapper = _mapper = new MtprotoMapper(session.Peers)
            {
                SelfId = session.Self.id.ToString(), MediaUrl = media is null ? null : media.UrlFor
            };
            _events.Mapper = mapper;
            session.Client.OnOther += OnOtherAsync;
            _session = session;
            _interactions = session.IsUser ? null : new InteractionService(session, config.AutoAnswerCallbacks);
            _reactions = new ReactionService(session);
            _model = new ModelApi(session, mapper, _interactions);
            _account = session.IsUser ? new UserAccountApi(session, mapper) : null;
            _botProfile = session.IsUser ? null : new BotProfileApi(session);
            _message = new MessageService(session, mapper, _interactions, error => Logger.Error(error));
            _channel = new ChannelService(session, mapper);
            _user = new UserService(session, mapper);
            Logger.Success($"Telegram MTProto 登录成功 - {MtprotoMapper.DisplayName(session.Self)} ({session.Self.id})");
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task OnUpdateAsync(Update update)
    {
        try
        {
            await _events.OnUpdateAsync(update);
        }
        catch (Exception ex)
        {
            Logger.Error($"处理 Telegram 更新 {update.GetType().Name} 失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>WTelegramClient 自动重连用尽后报告 ReactorError：此时客户端已不可用，丢弃后重新登录。</summary>
    private Task OnOtherAsync(IObject other)
    {
        if (other is ReactorError error && _stopping is { IsCancellationRequested: false } stopping
            && Interlocked.Exchange(ref _reconnecting, 1) == 0)
        {
            Logger.Error($"Telegram MTProto 连接中断: {error.Exception.GetType().Name}: {error.Exception.Message}");
            _ = _events.PublishAsync(new BotOfflineEvent { Platform = Platform, SelfId = _mapper?.SelfId, Reason = error.Exception.GetType().Name });
            IPluginLifetime? lifetime = Lifetime;
            _ = lifetime is null ? ReconnectLoopAsync(stopping.Token) : lifetime.Run(_ => ReconnectLoopAsync(stopping.Token));
        }
        return Task.CompletedTask;
    }

    private async Task ReconnectLoopAsync(CancellationToken token)
    {
        try
        {
            for (var failures = 0; !token.IsCancellationRequested; failures++)
            {
                var delay = ReconnectDelay(failures);
                try { await Task.Delay(delay, token); }
                catch (OperationCanceledException) { return; }
                try
                {
                    await DisposeSessionAsync();
                    await ConnectAsync();
                    Logger.Success("Telegram MTProto 连接已恢复。");
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Error($"Telegram MTProto 重连失败: {ex.GetType().Name}: {ex.Message}，{ReconnectDelay(failures + 1).TotalSeconds:0} 秒后重试。");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _reconnecting, 0);
        }
    }

    internal static TimeSpan ReconnectDelay(int failures) =>
        TimeSpan.FromSeconds(Math.Min(ReconnectMax.TotalSeconds, 5 * Math.Pow(2, Math.Clamp(failures, 0, 16))));

    private async Task SaveLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(SaveInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token)) _session?.SaveState();
        }
        catch (OperationCanceledException) { }
    }

    private StreamWriter? _debugLog;
    private readonly Lock _debugLogLock = new();

    private void WTelegramLog(int level, string message)
    {
        if (_debugLog is { } debug)
            lock (_debugLogLock)
            {
                try { debug.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{level}] {message.Trim()}"); }
                catch (ObjectDisposedException) { }
            }
        // WTelegramClient 的级别与 Microsoft.Extensions.Logging 相同：3 警告，4 错误，5 严重；更低的只在调试时有用。
        var logger = Logger;
        if (logger is null) return;
        // 数据中心跳转（303 *_MIGRATE_*）、短 FLOOD_WAIT 和服务器 salt 更新由 WTelegramClient 自动处理，不算错误。
        if (message.Contains("RpcError 303 ", StringComparison.Ordinal) || message.Contains("FLOOD_WAIT", StringComparison.Ordinal)
            || message.Contains("Server salt has changed", StringComparison.Ordinal))
        {
            logger.Info("[MTProto] " + message.Trim());
            return;
        }
        if (level >= 4) logger.Error("[MTProto] " + message.Trim());
        else if (level == 3) logger.Warning("[MTProto] " + message.Trim());
    }

    private async Task DisposeSessionAsync()
    {
        await _sessionGate.WaitAsync();
        try
        {
            var session = _session;
            _session = null;
            _message = null;
            _channel = null;
            _user = null;
            _model = null;
            _account = null;
            _botProfile = null;
            _interactions = null;
            _reactions = null;
            if (session is null) return;
            session.Client.OnOther -= OnOtherAsync;
            try { await session.DisposeAsync().AsTask().WaitAsync(DisposeTimeout); }
            catch (TimeoutException) { Logger.Warning($"Telegram MTProto 连接 {DisposeTimeout.TotalSeconds:0} 秒内没有关闭，已放弃等待。"); }
            catch (Exception ex) { Logger.Warning($"关闭 Telegram MTProto 连接时出错: {ex.Message}"); }
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task StopAsync()
    {
        _stopping?.Cancel();
        try
        {
            if (_background is not null) await _background;
        }
        finally
        {
            await DisposeSessionAsync();
            if (_media is not null) await _media.DisposeAsync();
            _media = null;
            _stopping?.Dispose();
            _stopping = null;
            lock (_debugLogLock)
            {
                _debugLog?.Dispose();
                _debugLog = null;
            }
            _background = null;
            if (_mapper is not null) _mapper.SelfId = null;
        }
    }

    private static InvalidOperationException NotStarted() => new("Telegram MTProto 适配器尚未启动。");
}

internal sealed class MtprotoAdapterConfig
{
    public string BotToken { get; init; } = string.Empty;
    public long UserId { get; init; }
    public string UserSessionPath { get; init; } = string.Empty;
    public bool IsUser => UserId > 0;
    public int ApiId { get; init; }
    public string ApiHash { get; init; } = string.Empty;
    public string? Proxy { get; init; }
    public bool AutoAnswerCallbacks { get; init; } = true;
    public bool DebugLog { get; init; }
}
