namespace Demonware.Core;

/// <summary>
/// Well-known listen endpoints.
/// STUN (UDP) and the multiplexed game lobby (TCP) share port 3074.
/// The gateway serves Auth3/Umbrella/Uno/Fileshare over HTTP port 80.
/// </summary>
public static class Ports
{
    public const int StunUdp = 3074;
    public const int LobbyTcp = 3074;
    public const int ProtocolV1Tcp = LobbyTcp;
    public const int ProtocolV2Tcp = LobbyTcp;
    public const int GatewayHttp = 80;
    public const int GatewayBackend = 18080;
    public const int GatewayBackendFallback = 18081;
    public const int GatewayHttps = 443;
}

public enum TitleId : uint
{
    T5 = 18301,
    Iw5 = 18409,
    Iw6 = 0x415608C0
}
