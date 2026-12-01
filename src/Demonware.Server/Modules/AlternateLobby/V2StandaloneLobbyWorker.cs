using Demonware.Core;
using Demonware.Core.Net;
using Demonware.Core.Store;
using Demonware.Server.ProtocolV2;

namespace Demonware.Server.Modules.AlternateLobby;

public sealed class V2StandaloneLobbyWorker(IConfiguration config, FileStore store) : BackgroundService
{
    private TcpListenerService? _tcp;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = config.GetValue("Ports:LobbyTcp", Ports.LobbyTcp);
        var handler = new V2LobbyHandler(store);
        _tcp = new TcpListenerService("V2", port, handler);
        await _tcp.StartAsync(stoppingToken);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_tcp is not null) await _tcp.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}

public static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton(_ => new FileStore());
        builder.Services.AddHostedService<V2StandaloneLobbyWorker>();
        builder.Build().Run();
    }
}
