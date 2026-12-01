using System.Net;
using System.Net.Sockets;
using Demonware.Core;
using Demonware.Core.Monitoring;

namespace Demonware.Server.Modules.Nat;

public sealed class StunWorker(IConfiguration config, ServiceHealthRegistry health) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = config.GetValue("Ports:Stun", Ports.StunUdp);
        var report = config.GetValue("Ports:Report", Ports.LobbyTcp);
        using var udp = new UdpClient(port);
        health.Set("STUN", "UDP", port, true, $"NAT report {report}");
        Log.Ok("STUN", $"UDP listening on {port} (report {report})");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(stoppingToken);
                if (result.Buffer.Length < 3) continue;
                Log.Debug("STUN", $"type={result.Buffer[0]} from {result.RemoteEndPoint} ({result.Buffer.Length}b)");
                switch (result.Buffer[0])
                {
                    case 30: await SendIp(udp, result.RemoteEndPoint); break;
                    case 20: await SendNat(udp, result.RemoteEndPoint, report); break;
                    default: Log.Debug("STUN", $"ignored type={result.Buffer[0]}"); break;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Log.Error("STUN", ex.Message); }
        }
        health.Set("STUN", "UDP", port, false, "Stopped");
    }

    private static async Task SendIp(UdpClient udp, IPEndPoint ep)
    {
        var ip = BitConverter.ToUInt32(ep.Address.GetAddressBytes(), 0);
        var buf = new byte[9];
        buf[0] = 31; buf[1] = 2;
        Array.Copy(BitConverter.GetBytes(ip), 0, buf, 3, 4);
        Array.Copy(BitConverter.GetBytes((ushort)ep.Port), 0, buf, 7, 2);
        await udp.SendAsync(buf, ep);
    }

    private static async Task SendNat(UdpClient udp, IPEndPoint ep, int report)
    {
        var clientIp = BitConverter.ToUInt32(ep.Address.GetAddressBytes(), 0);
        var clientPort = (ushort)ep.Port;
        var localAddress = GetLocalAddressForRemote(ep.Address);
        var serverIp = BitConverter.ToUInt32(localAddress.GetAddressBytes(), 0);

        var buf = new byte[15];
        buf[0] = 21; buf[1] = 2;
        Array.Copy(BitConverter.GetBytes(clientIp), 0, buf, 3, 4);
        Array.Copy(BitConverter.GetBytes(clientPort), 0, buf, 7, 2);
        Array.Copy(BitConverter.GetBytes(serverIp), 0, buf, 9, 4);
        Array.Copy(BitConverter.GetBytes((ushort)report), 0, buf, 13, 2);
        await udp.SendAsync(buf, ep);
    }

    private static IPAddress GetLocalAddressForRemote(IPAddress remoteAddress)
    {
        if (IPAddress.IsLoopback(remoteAddress)) return IPAddress.Loopback;
        try
        {
            using var routeProbe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            routeProbe.Connect(new IPEndPoint(remoteAddress, 3074));
            if (routeProbe.LocalEndPoint is IPEndPoint local && local.Address.AddressFamily == AddressFamily.InterNetwork)
                return local.Address;
        }
        catch { }
        return IPAddress.Loopback;
    }
}

public static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddHostedService<StunWorker>();
        builder.Build().Run();
    }
}

