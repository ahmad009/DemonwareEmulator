using Demonware.Core;
using Demonware.Core.Net;
using Demonware.Core.Store;
using Demonware.Server.ProtocolV2;
using Demonware.Server.Modules.Http;
using DWServer;
using System.Buffers.Binary;
using System.IO;

namespace Demonware.Server.ProtocolV1;

public sealed class ProtocolRouter : IConnectionHandler
{
    private sealed class RoutedSession
    {
        public readonly MemoryStream InitialData = new();
        public V2Session? V2;
        public DWRouter? V1;
        public bool? IsV2;
    }

    private readonly FileStore _store;
    private readonly DashboardState _dashboard;

    public ProtocolRouter(FileStore store, DashboardState dashboard, TitleId title = TitleId.Iw6)
    {
        _store = store;
        _dashboard = dashboard;
        DWRouter.AdminDashboard = dashboard;
        LocalStore.Backend = store;
        DWServer.Program.Game = title switch
        {
            TitleId.T5 => TitleID.T5,
            TitleId.Iw5 => TitleID.IW5,
            _ => TitleID.IW6
        };
        DWRouter.OnStart();
    }

    public void OnConnected(TcpConnection connection)
    {
        TCPHandler.Register(connection);
        connection.State = new RoutedSession();
        _dashboard.ClientConnected(connection.Id, connection.Id, () => connection.Socket.Dispose());
    }

    public void OnData(TcpConnection connection, byte[] data)
    {
        if (connection.State is not RoutedSession routed) return;

        if (routed.IsV2 == true)
        {
            routed.V2!.Handle(connection, data);
            return;
        }

        if (routed.IsV2 == false)
        {
            HandleV1(connection, routed.V1!, data);
            return;
        }

        // V2 always starts with a 200-byte client hello whose first two
        // little-endian uints are both 200. V1 IW6 can also start with a
        // 200-byte connection probe, so the frame length alone is not enough.
        routed.InitialData.Write(data, 0, data.Length);
        var initial = routed.InitialData.ToArray();
        if (initial.Length < 5) return;

        var frameSize = BinaryPrimitives.ReadInt32LittleEndian(initial.AsSpan(0, 4));
        var v2Header = false;
        if (frameSize == 0xC8)
        {
            // Wait for the second uint if TCP split the hello after its size.
            if (initial.Length < 8) return;
            v2Header = BinaryPrimitives.ReadUInt32LittleEndian(initial.AsSpan(4, 4)) == 200;
        }
        else if (initial[4] == 0xAB)
        {
            // Also accept a V2 auth/encrypted record as the first received chunk.
            if (initial.Length < 6) return;
            v2Header = initial[5] is 0x82 or 0x85;
        }
        routed.IsV2 = v2Header;
        _dashboard.ClientProtocol(connection.Id, v2Header ? "V2" : "V1");
        Demonware.Core.Log.Debug(v2Header ? "V2" : "V1",
            $"first frame remote={connection.Id} bytes={Convert.ToHexString(initial.AsSpan(0, Math.Min(initial.Length, 16)))}");
        if (v2Header)
        {
            routed.V2 = new V2Session(_store, _dashboard);
            routed.V2.Handle(connection, initial);
        }
        else
        {
            routed.V1 = new DWRouter();
            HandleV1(connection, routed.V1, initial);
        }
        routed.InitialData.Dispose();
    }

    private static void HandleV1(TcpConnection connection, DWRouter router, byte[] data)
    {
        var packet = new MessageData("none");
        packet["data"] = data;
        packet["cid"] = connection.Id;
        packet["source"] = connection.Socket.RemoteEndPoint;
        packet["time"] = DateTime.Now;
        router.handlePacket(packet);
    }

    public void OnDisconnected(TcpConnection connection)
    {
        _dashboard.ClientDisconnected(connection.Id);
        if (connection.State is RoutedSession { IsV2: false } routed)
        {
            var packet = new MessageData("none");
            packet["cid"] = connection.Id;
            try { DWMatch.Net_TcpDisconnected(packet); } catch { }
            try { DWGroups.Net_TcpDisconnected(packet); } catch { }
            DWRouter.Net_TcpDisconnected(packet);
        }
        if (connection.State is RoutedSession { IsV2: null } pending)
            pending.InitialData.Dispose();
        TCPHandler.Unregister(connection);
        connection.State = null;
    }
}
