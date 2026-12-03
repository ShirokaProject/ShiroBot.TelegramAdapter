using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Plugin;
using ShiroBot.TgMtProto;

[assembly: RequiresShiroBotPackage("shirobot.model.telegram", MinimumVersion = "1.0.4")]

namespace ShiroBot.TgUserAdapter;

[BotAdapter("telegram-user", Name = "TgUserAdapter", Version = "0.1.0", Author = "ShirokaProject",
    Description = "Telegram personal account adapter for ShiroBot", Protocol = "telegram")]
public sealed class TgUserAdapter : IBotAdapter, IConfigurableAdapter, IConfigurableComponent<TgUserAdapterConfig>, ILifetimeAwareAdapter
{
    private readonly RelayEventService _events = new();
    private MtprotoRuntime? _runtime;

    public string Platform => "telegram";
    public IConfigContext Config { get; set; } = null!;
    public IConsoleLogger Logger { get; set; } = null!;
    public IPluginLifetime Lifetime { get; set; } = null!;
    public TgUserAdapterConfig CurrentConfigValue { get; private set; } = new();
    ConfigApplyMode IConfigurableAdapter.ApplyMode => ConfigApplyMode.RestartComponent;
    private MtprotoRuntime Runtime => _runtime ?? throw new InvalidOperationException("Telegram 个人账号尚未连接。");
    public IMessageService Message => Runtime.Message;
    public IChannelService Channel => Runtime.Channel;
    public IUserService User => Runtime.User;
    public IEventService Event => _events;
    public TService? GetExtension<TService>() where TService : class => this as TService ?? _runtime?.GetExtension<TService>();

    public Task OnConfigLoadedAsync(TgUserAdapterConfig config, CancellationToken cancellationToken)
    {
        CurrentConfigValue = config;
        return Task.CompletedTask;
    }

    public Task OnConfigChangedAsync(TgUserAdapterConfig previous, TgUserAdapterConfig current, CancellationToken cancellationToken) =>
        OnConfigLoadedAsync(current, cancellationToken);

    public async Task StartAsync()
    {
        if (_runtime is not null) throw new InvalidOperationException("Telegram 个人账号已启动。");
        var config = CurrentConfigValue;
        if (config.UserId <= 0) throw new InvalidOperationException("请填写 TgUserLogin 输出的 Telegram 用户 ID。");
        var runtime = new MtprotoRuntime(new MtprotoAdapterConfig
        {
            UserId = config.UserId, UserSessionPath = config.SessionPath.Trim(),
            ApiId = config.ApiId, ApiHash = config.ApiHash, Proxy = config.Proxy
        }) { Config = Config, Logger = Logger, Lifetime = Lifetime };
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
}

[ConfigModel]
public sealed class TgUserAdapterConfig
{
    [ConfigField("TgUserLogin 输出的 Telegram 用户 ID。", Label = "用户 ID", Order = 10)]
    public long UserId { get; set; }

    [ConfigField("该实例的 TgUserLogin 授权文件绝对路径。", Label = "会话文件", Order = 20)]
    public string SessionPath { get; set; } = string.Empty;

    [ConfigField("Telegram API development tools 提供的 API ID。", Label = "API ID", Order = 30)]
    public int ApiId { get; set; }

    [ConfigField("与授权时使用的 API Hash 一致。", Label = "API Hash", Type = "password", Order = 40)]
    public string ApiHash { get; set; } = string.Empty;

    [ConfigField("可选的 HTTP、SOCKS5 或 MTProxy。", Label = "代理", Order = 50)]
    public string? Proxy { get; set; }
}
