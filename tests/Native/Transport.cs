using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using System.Collections.Concurrent;
namespace SharedRewardRps.Net;
internal static class SidecarProtocol
{
    internal const ushort Version = 6;
    public static readonly ConcurrentQueue<Packet> Captured = new();
    public static bool RouteAvailable = true;
    public static void Register() { }
    public static bool SupportsDraft(ulong id) => true;
    public static bool SendToHost(Packet p) { Captured.Enqueue(SidecarMessages.Decode(SidecarMessages.Encode(p))); return RouteAvailable; }
    public static bool SendToPeer(ulong id, Packet p) => SendToHost(p);
}
internal class LocalPeer(INetClientHandler handler) : NetClient(handler)
{
    public override bool IsConnected => true;
    public override ulong NetId => 2;
    public override ulong HostNetId => 1;
    public override void Update() { }
    public override void SendMessageToHost(byte[] bytes, int length, NetTransferMode mode, int channel = 0) => throw new NotSupportedException();
    public override void DisconnectFromHost(NetError reason, bool now = false) { }
    public override string? GetRawLobbyIdentifier() => null;
}

