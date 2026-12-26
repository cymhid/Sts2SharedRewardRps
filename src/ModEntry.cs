using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Rooms;
using SharedRewardRps.Compat;
using SharedRewardRps.Config;
using SharedRewardRps.Net;
using SharedRewardRps.Patches;
using STS2RitsuLib;

namespace SharedRewardRps;

[ModInitializer(nameof(Initialize))]
public static class ModEntry
{
    public const string ModId = "SharedRewardRps";

    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized)
            return;

        ModSettingsRegistration.Register();
        var patcher = RitsuLibFramework.CreatePatcher(ModId, "CombatRewards");
        if (!Sts2ApiCompat.TryInstall(patcher))
        {
            patcher.Logger.Warn("CombatRoom.OfferRoomEndRewards() is unavailable. Shared combat rewards are disabled.");
        }
        else
        {
            RewardAwardExecutor.Register();
            SidecarProtocol.Register();
            RitsuLibFramework.SubscribeLifecycle<RunStartedEvent>(_ => RewardsInterceptPatches.Cancel(), false);
            RitsuLibFramework.SubscribeLifecycle<RunLoadedEvent>(_ => RewardsInterceptPatches.Cancel(), false);
            RitsuLibFramework.SubscribeLifecycle<RoomEnteringEvent>(e => RewardsInterceptPatches.EnteringRoom(e.Room), false);
            RitsuLibFramework.SubscribeLifecycle<RoomExitedEvent>(e =>
            {
                if (e.Room is CombatRoom room)
                    RewardsInterceptPatches.Cancel(room);
            }, false);
            RitsuLibFramework.SubscribeLifecycle<RunEndedEvent>(_ => RewardsInterceptPatches.Cancel(), false);
            RitsuLibFramework.SubscribeLifecycle<MainMenuReadyEvent>(_ => RewardsInterceptPatches.Cancel(), false);
        }
        _initialized = true;
    }
}
