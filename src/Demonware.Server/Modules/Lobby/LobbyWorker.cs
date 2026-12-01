using Demonware.Core;
using Demonware.Core.Net;
using Demonware.Core.Store;
using Demonware.Core.Monitoring;
using Demonware.Server.ProtocolV1;
using Demonware.Server.Modules.Http;

namespace Demonware.Server.Modules.Lobby;

public sealed class LobbyWorker(IConfiguration config, FileStore store, ServiceHealthRegistry health, DashboardState dashboard) : BackgroundService
{
    private TcpListenerService? _tcp;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = config.GetValue("Ports:LobbyTcp", Ports.LobbyTcp);
        var handler = new ProtocolRouter(store, dashboard, TitleId.Iw6);
        _tcp = new TcpListenerService("V1", port, handler);
        await _tcp.StartAsync(stoppingToken);
        health.Set("Game lobby", "TCP", port, true, "Multiplexed first-frame routing");

        _ = Task.Run(async () =>
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await Task.Delay(3000, stoppingToken); DWServer.DWMatch.CleanSessions(); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Log.Error("V1", ex.Message); }
            }
        }, stoppingToken);

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_tcp is not null) await _tcp.DisposeAsync();
        health.Set("Game lobby", "TCP", config.GetValue("Ports:LobbyTcp", Ports.LobbyTcp), false, "Stopped");
        await base.StopAsync(cancellationToken);
    }
}

public static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton(_ => new FileStore());
        builder.Services.AddHostedService<LobbyWorker>();
        builder.Build().Run();
    }
}
