using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using ShiroBot.TgOfficialAdapter.Mtproto;

[assembly: RequiresShiroBotPackage("shirobot.model.telegram", MinimumVersion = "1.0.4")]

namespace ShiroBot.TgOfficialAdapter;

/// <summary>
///     Telegram 适配器。按配置选择连接方式：Bot API（HTTP 长轮询，可接自建 Bot API Server）或 MTProto（直连 Telegram，文件最大 2000 MB）。
///     两种方式实现同一个 Telegram Model，插件不用区分。
/// </summary>
[BotAdapter("telegram", Name = "TgOfficialAdapter", Version = "0.1.0", Author = "ShirokaProject",
    Description = "Telegram adapter for ShiroBot (Bot API or MTProto)", Protocol = "telegram")]
public sealed class TgOfficialAdapter : IBotAdapter, IConfigurableAdapter, IConfigurableComponent<TgOfficialAdapterConfig>, ILifetimeAwareAdapter
{
    private readonly RelayEventService _events = new();
    private ITelegramRuntime? _runtime;

    public string Platform => "telegram";
    public IMessageService Message => Runtime.Message;
    public IChannelService Channel => Runtime.Channel;
    public IUserService User => Runtime.User;
    public IEventService Event => _events;
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;
    public IPluginLifetime Lifetime { get; set; } = null!;
    public TgOfficialAdapterConfig CurrentConfigValue { get; private set; } = new();
    ConfigApplyMode IConfigurableAdapter.ApplyMode => ConfigApplyMode.RestartComponent;

    private ITelegramRuntime Runtime => _runtime ?? throw new InvalidOperationException("Telegram 适配器尚未启动。");

    public Task OnConfigLoadedAsync(TgOfficialAdapterConfig config, CancellationToken cancellationToken)
    {
        CurrentConfigValue = config;
        return Task.CompletedTask;
    }

    public Task OnConfigChangedAsync(TgOfficialAdapterConfig previous, TgOfficialAdapterConfig current, CancellationToken cancellationToken)
    {
        CurrentConfigValue = current;
        return Task.CompletedTask;
    }

    /// <summary>Telegram Model 接口由当前连接方式提供：Bot API 方式有 ITelegramBotApi，MTProto 方式可取得 WTelegram.Client。</summary>
    public TService? GetExtension<TService>() where TService : class => this as TService ?? _runtime?.GetExtension<TService>();

    public async Task StartAsync()
    {
        if (_runtime is not null) throw new InvalidOperationException("Telegram 适配器已启动。");
        var config = CurrentConfigValue;
        Logger.Info("连接方式: " + (config.UsesMtproto ? "MTProto" : config.UsesHybrid ? "Bot API，大文件走 MTProto" : "Bot API"));
        ITelegramRuntime runtime = config.UsesMtproto
            ? new MtprotoRuntime(config.ToMtproto()) { Config = Config, Logger = Logger, Lifetime = Lifetime }
            : new BotApiRuntime(config) { Config = Config, Logger = Logger, Lifetime = Lifetime };
        _events.Attach(runtime.Event);
        try
        {
            await runtime.StartAsync();
            _runtime = runtime;
        }
        catch
        {
            _events.Detach();
            throw;
        }
    }

    public async Task StopAsync()
    {
        var runtime = _runtime;
        _runtime = null;
        try
        {
            if (runtime is not null) await runtime.StopAsync();
        }
        finally
        {
            _events.Detach();
        }
    }

    /// <summary>宿主只订阅一次 Event；每次启动时把事件从当前连接方式转发过来。</summary>
    private sealed class RelayEventService : IEventService
    {
        private IEventService? _source;

        public event Func<BotEvent, Task>? EventReceived;

        public void Attach(IEventService source)
        {
            Detach();
            _source = source;
            source.EventReceived += ForwardAsync;
        }

        public void Detach()
        {
            if (_source is not null) _source.EventReceived -= ForwardAsync;
            _source = null;
        }

        private async Task ForwardAsync(BotEvent botEvent)
        {
            if (EventReceived is not { } handlers) return;
            foreach (var handler in handlers.GetInvocationList().Cast<Func<BotEvent, Task>>()) await handler(botEvent);
        }
    }
}

/// <summary>
///     一种连接方式的实现。不能实现 IBotAdapter：宿主会把程序集里所有 IBotAdapter 类型当作适配器入口。
/// </summary>
internal interface ITelegramRuntime
{
    IConfigContext Config { get; set; }
    IConsoleLogger Logger { get; set; }
    IPluginLifetime Lifetime { get; set; }
    IMessageService Message { get; }
    IChannelService Channel { get; }
    IUserService User { get; }
    IEventService Event { get; }
    TService? GetExtension<TService>() where TService : class;
    Task StartAsync();
    Task StopAsync();
}

[ConfigModel]
public sealed class TgOfficialAdapterConfig
{
    public const string BotApiTransport = "bot_api";
    public const string HybridTransport = "hybrid";
    public const string MtprotoTransport = "mtproto";

    [ConfigField("bot_api：Bot API，HTTP 长轮询，只要 Bot Token；文件上传 50 MB、下载 20 MB，自建 Bot API Server 可到 2000 MB。hybrid：平时和 bot_api 一样，超过上传 50 MB、下载 20 MB 的文件自动改走 MTProto（最大 2000 MB），要另外填 API ID 和 API Hash。mtproto：全部直连 Telegram，文件收发最大 2000 MB，同样要填 API ID 和 API Hash。切换后适配器会重启。",
        Label = "连接方式", Options = [BotApiTransport, HybridTransport, MtprotoTransport], Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 5)]
    public string Transport { get; set; } = BotApiTransport;

    [ConfigField("在 Telegram 与 @BotFather 对话，发送 /newbot 创建机器人后获得，格式如 123456789:AA…。同一个 Token 只能有一个实例在收消息：Bot API 方式如曾设置 webhook 需要先删除。",
        Label = "Bot Token", Type = "password", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 10)]
    public string BotToken { get; set; } = string.Empty;

    [ConfigField("在 https://my.telegram.org 用任意 Telegram 账号登录，进入 API development tools 创建应用获得。",
        Label = "API ID", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 11)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.NotEqual, BotApiTransport)]
    public int ApiId { get; set; }

    [ConfigField("与 API ID 一起获得。", Label = "API Hash", Type = "password", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 12)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.NotEqual, BotApiTransport)]
    public string ApiHash { get; set; } = string.Empty;

    [ConfigField("留空使用官方服务器 https://api.telegram.org。使用自建 Telegram Bot API Server 时填写其地址，例如 http://127.0.0.1:8081。",
        Label = "API Base URL", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 20)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.NotEqual, MtprotoTransport)]
    public string? ApiBaseUrl { get; set; }

    [ConfigField("仅自建 Bot API Server（--local 模式）需要：服务器的数据目录（--dir），例如 /var/lib/telegram-bot-api。--local 模式下收到的文件不经 HTTP 下载，而是直接存在这个目录里。与宿主在同一台机器且路径相同时可以留空。",
        Label = "Bot API Server 文件目录", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 21)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.NotEqual, MtprotoTransport)]
    public string? ServerFileDirectory { get; set; }

    [ConfigField("宿主访问上面那个目录的路径，例如 Docker 挂载到宿主机的目录。两项都填写后，收到的文件解析为本机 file:// 路径；本机读不到时仍返回 HTTP 下载链接。",
        Label = "本机对应目录", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 22)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.NotEqual, MtprotoTransport)]
    public string? LocalFileDirectory { get; set; }

    [ConfigField("访问 Telegram 使用的代理，可带账号，如 socks5://user:pass@127.0.0.1:7891。Bot API 方式支持 http://、https://、socks5://、socks4://，留空使用系统代理；MTProto 方式支持 socks5://、http:// 和 MTProxy 链接（https://t.me/proxy?… 或 tg://proxy?…）。",
        Label = "代理", Group = "connection", GroupLabel = "连接", GroupOrder = 10, Order = 25)]
    public string? Proxy { get; set; }

    [ConfigField("开启时收到按钮回调立即确认，客户端按钮不会转圈。关闭后由插件调用 AnswerCallbackAsync 确认，可附带提示或弹窗；插件未在 10 秒内确认时按钮会一直转圈。",
        Label = "自动确认按钮回调", Group = "behavior", GroupLabel = "行为", GroupOrder = 20, Order = 30)]
    public bool AutoAnswerCallbacks { get; set; } = true;

    [ConfigField("把 MTProto 的完整协议日志追加写入配置目录下的 mtproto/wtelegram.log，排查收不到消息、连接问题时开启。日志会持续增长，排查完请关闭。",
        Label = "MTProto 调试日志", Group = "behavior", GroupLabel = "行为", GroupOrder = 20, Order = 40)]
    [ConfigVisibleWhen("transport", ConfigConditionOperator.Equal, MtprotoTransport)]
    public bool DebugLog { get; set; }

    internal bool UsesMtproto => string.Equals(Transport?.Trim(), MtprotoTransport, StringComparison.OrdinalIgnoreCase);

    /// <summary>Bot API 收发消息，超过 Bot API 上限的文件走 MTProto。</summary>
    internal bool UsesHybrid => string.Equals(Transport?.Trim(), HybridTransport, StringComparison.OrdinalIgnoreCase);

    internal MtprotoAdapterConfig ToMtproto() => new()
    {
        BotToken = BotToken, ApiId = ApiId, ApiHash = ApiHash, Proxy = Proxy, AutoAnswerCallbacks = AutoAnswerCallbacks, DebugLog = DebugLog
    };
}
