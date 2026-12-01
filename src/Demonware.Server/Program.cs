using Demonware.Core;
using Demonware.Core.Monitoring;
using Demonware.Core.Store;
using Demonware.Server.Modules.Http;
using Demonware.Server.Modules.Lobby;
using Demonware.Server.Modules.Nat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Demonware.Server;

public static class ServerEntry
{
    public static async Task Main(string[] args)
    {
        Log.Banner();
        var builder = Host.CreateApplicationBuilder(args);
        // Keep console output on the server's own Log class only.
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_ =>
        {
            var store = new FileStore();
            Log.Ok("Store", $"data root: {store.Root}");
            return store;
        });
        builder.Services.AddSingleton<ServiceHealthRegistry>();
        builder.Services.AddSingleton<DashboardState>();
        builder.Services.AddHostedService<StunWorker>();
        builder.Services.AddHostedService<GatewayWorker>();
        builder.Services.AddHostedService<PublicGatewayWorker>();
        builder.Services.AddHostedService<LobbyWorker>();

        var lobbyPort = builder.Configuration.GetValue("Ports:LobbyTcp", Ports.LobbyTcp);
        using var host = builder.Build();
        Log.Ok("Host", $"Game TCP :{lobbyPort} | STUN UDP :{Ports.StunUdp} | HTTP :{Ports.GatewayHttp} | HTTPS :{Ports.GatewayHttps}");
        await host.RunAsync();
    }
}
