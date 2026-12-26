using SharedRewardRps.Patches;
using STS2RitsuLib;
using STS2RitsuLib.Networking.Sidecar;

namespace SharedRewardRps.Net;

internal static class SidecarProtocol
{
    internal const ushort Version = 6;
    private static RitsuLibSidecarEndpointHandle _endpoint = null!;

    internal static void Register()
    {
        var descriptor = new RitsuLibSidecarEndpointDescriptor(ModEntry.ModId, "rewards", Version, Version,
            RitsuLibSidecarDeliveryProfile.Control, RitsuLibSidecarEndpointTopology.HostAuthority,
            maxOutboundPacketsPerSecond: 2 * SidecarMessages.MaxSeats * SidecarMessages.MaxSeats);
        _endpoint = RitsuLibSidecarEndpoints.Register(descriptor, Receive);
        RitsuLibSidecarRequiredCapabilities.RegisterRequiredCapability($"shared_reward_rps:v{Version}",
            peer => _endpoint.GetParticipantsSnapshot().Contains(peer));
    }

    internal static bool SupportsDraft(ulong peer) =>
        _endpoint.GetParticipantsSnapshot().Contains(peer)
        && RitsuLibSidecarSessionManager.TryGetPeerFeatures(peer, out var features)
        && (features & RitsuLibSidecarPeerFeatures.ManagedNetActions) != 0;

    internal static bool SendToHost(Packet packet) => _endpoint.SendToHost(SidecarMessages.Encode(packet)).IsAccepted;

    internal static bool SendToPeer(ulong peer, Packet packet) =>
        _endpoint.SendToPeer(peer, SidecarMessages.Encode(packet)).IsAccepted;

    private static void Receive(RitsuLibSidecarEndpointMessage context)
    {
        Packet packet;
        try
        {
            packet = SidecarMessages.Decode(context.Payload.Span);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
        {
            RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] Discarded invalid rewards message: {exception.Message}");
            return;
        }

        RewardsInterceptPatches.Receive(context.OriginalSenderNetId, packet);
    }
}
