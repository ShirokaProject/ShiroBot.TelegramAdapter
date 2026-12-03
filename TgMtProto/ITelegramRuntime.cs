using ShiroBot.SDK.Adapter;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.TgMtProto;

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

/// <summary>宿主订阅一次，连接重启后继续转发事件。</summary>
internal sealed class RelayEventService : IEventService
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
