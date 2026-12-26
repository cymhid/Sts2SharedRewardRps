using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rooms;
using SharedRewardRps.Patches;
using STS2RitsuLib.Patching.Core;
using STS2RitsuLib.Patching.Models;

namespace SharedRewardRps.Compat;

internal sealed class Sts2ApiCompat : IPatchMethod
{
    public static string PatchId => "shared_combat_reward_draft";
    public static string Description => "Draft common relic and card slots before offering personal combat rewards";

    public static ModPatchTarget[] GetTargets()
    {
        var target = new ModPatchTarget(typeof(CombatRoom), nameof(CombatRoom.OfferRoomEndRewards), Type.EmptyTypes);
        if (PatchTargetMethodResolver.Resolve(target) is not MethodInfo { IsStatic: false } offer
            || offer.ReturnType != typeof(Task))
            return [];

        var generate = AccessTools.Method(typeof(RewardsCmd), nameof(RewardsCmd.GenerateForRoomEnd),
            [typeof(Player), typeof(AbstractRoom)]);
        var beforeOffer = AccessTools.Method(typeof(Hook), nameof(Hook.BeforeCombatRewardOffered),
            [typeof(RewardsSet), typeof(IRunState), typeof(CombatRoom)]);
        var select = AccessTools.Method(typeof(Reward), nameof(Reward.SelectUnsynchronized), Type.EmptyTypes);
        return generate?.ReturnType == typeof(Task<RewardsSet>) && beforeOffer?.ReturnType == typeof(Task)
            && select?.ReturnType == typeof(Task<bool>) ? [target] : [];
    }

    private static readonly FieldInfo? CardResultsField = AccessTools.Field(typeof(CardReward), "_cards");

    internal static bool CardDraftSupported { get; } = CheckCardApis();

    internal static IEnumerable<CardCreationResult> CardResults(CardReward reward) =>
        CardResultsField?.GetValue(reward) as IEnumerable<CardCreationResult> ?? [];

    private static bool CheckCardApis()
    {
        var add = AccessTools.Method(typeof(CardPileCmd), nameof(CardPileCmd.Add),
            [typeof(CardModel), typeof(PileType), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool)]);
        var transfer = AccessTools.Method(typeof(CardModel), nameof(CardModel.GiveToAnotherPlayer), [typeof(Player)]);
        var alternatives = AccessTools.Method(typeof(CardRewardAlternative), nameof(CardRewardAlternative.Generate),
            [typeof(CardReward)]);
        var clear = AccessTools.Method(typeof(CardModel), nameof(CardModel.ClearEnchantmentInternal), Type.EmptyTypes);
        var downgrade = AccessTools.Method(typeof(CardModel), nameof(CardModel.DowngradeInternal), [typeof(int)]);
        return add?.ReturnType == typeof(Task<CardPileAddResult>) && transfer?.ReturnType == typeof(void)
            && alternatives?.ReturnType == typeof(IReadOnlyList<CardRewardAlternative>)
            && clear?.ReturnType == typeof(void) && downgrade?.ReturnType == typeof(void)
            && CardResultsField is { IsStatic: false }
            && typeof(IEnumerable<CardCreationResult>).IsAssignableFrom(CardResultsField.FieldType);
    }

    internal static bool TryInstall(ModPatcher patcher)
    {
        var patches = IPatchMethod.CreatePatchInfos<Sts2ApiCompat>();
        if (patches.Length == 0)
            return false;

        if (!CardDraftSupported)
            patcher.Logger.Warn("Native card reward APIs differ on this game build. Card rewards will use the personal screen.");

        patcher.RegisterPatches(patches);
        return patcher.PatchAll();
    }

    public static bool Prefix(CombatRoom __instance, ref Task __result) =>
        RewardsInterceptPatches.Prefix(__instance, ref __result);
}
