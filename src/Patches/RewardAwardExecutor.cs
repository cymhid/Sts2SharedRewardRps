using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Rewards;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using SharedRewardRps.Net;
using SharedRewardRps.Compat;
using STS2RitsuLib;
using STS2RitsuLib.Networking.ManagedActions;

namespace SharedRewardRps.Patches;

internal abstract record DraftItem(int OwnerSeat);
internal sealed record RelicDraftItem(int OwnerSeat, RelicReward Reward, RewardsSet? Set) : DraftItem(OwnerSeat);

internal static class RewardAwardExecutor
{
    private static readonly RitsuLibManagedNetActionDescriptor<DraftCommit> Action = new(
        ModEntry.ModId, $"award-shared-rewards-v{SidecarProtocol.Version}", SidecarMessages.EncodeCommit, SidecarMessages.DecodeCommit,
        context => RewardsInterceptPatches.Commit(context.Player.NetId, context.Message), GameActionType.NonCombat);

    internal static void Register() => RitsuLibManagedNetActions.Register(Action);

    internal static bool Request(DraftCommit commit) =>
        RitsuLibManagedNetActions.Request(RunManager.Instance, Action, commit);

    internal static bool RelicsIntact(DraftItem[][] pools)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in pools.SelectMany(row => row).Cast<RelicDraftItem>())
        {
            var reward = item.Reward;
            if (reward.SuccessfullySelected || reward.ParentRewardSet is not null
                || reward.Relic is not { IsMutable: true, Owner: null } relic || !seen.Add(relic)
                || (item.Set is { } set && (set.Player != reward.Player || !set.Rewards.Contains(reward))))
                return false;
        }
        return true;
    }

    private static void ReportFailure(string step, int slot, int seat, Exception error) =>
        RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] {step} failed at slot {slot}, seat {seat}. " +
            $"Not replaying possibly applied effects. {error}");

    internal static async Task ApplyRelics(DraftItem[][] pools, DraftSlotCommit[] slots,
        IReadOnlyDictionary<int, DraftParticipant> players, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!RelicsIntact(pools))
            throw new InvalidDataException("The relic sources changed before settlement.");

        for (int slot = 0; slot < pools.Length; slot++)
        {
            for (int index = 0; index < pools[slot].Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var item = (RelicDraftItem)pools[slot][index];
                int seat = slots[slot].Recipients[index];
                // Consume exactly one source immediately before executing it. An Obtain
                // hook may throw after adding the relic, so never re-offer that source.
                item.Set?.Rewards.Remove(item.Reward);
                try
                {
                    if (seat < 0 || players[seat].NetId is null)
                    {
                        if (item.Set is not null)
                            item.Reward.OnSkipped();
                        continue;
                    }
                    var winner = players[seat].Avatar;
                    var reward = winner == item.Reward.Player
                        ? item.Reward : new RelicReward(item.Reward.Relic!, winner);
                    if (!await reward.SelectUnsynchronized())
                        throw new InvalidOperationException("The native reward declined selection.");
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    ReportFailure($"Relic {item.Reward.Relic?.Id} (source {item.OwnerSeat})", slot, seat, error);
                }
            }
        }
    }

    internal static async Task ApplyCards(CardDraftPool[] pools, DraftSlotCommit[] slots, RunState run,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pools.Any(pool => !pool.IsIntact(run)))
            throw new InvalidDataException("The card sources changed before settlement.");
        var decisions = pools.SelectMany((pool, slot) => pool.Sources.Select(source =>
        {
            var commit = slots[slot];
            int item = Array.IndexOf(commit.Recipients, source.Seat);
            int choice = Array.FindIndex(commit.Alternatives, alternative => alternative.Seat == source.Seat);
            return (Slot: slot, Source: source, Item: item < 0 ? null : pool.Items[item],
                Option: choice < 0 ? null : source.Alternatives[commit.Alternatives[choice].Option]);
        })).ToArray();

        var historyStarts = new Dictionary<CardDraftSource, int>();
        foreach (var (slot, source, _, option) in decisions)
        {
            token.ThrowIfCancellationRequested();
            if (CardDraftPool.IsReroll(option))
                continue;
            // Detach RelicObtained and snapshot all original skip histories before
            // changing ownership. Cards can move in cycles between reward sources.
            source.Set.Rewards.Remove(source.Reward);
            try
            {
                var history = run.CurrentMapPointHistoryEntry!.GetEntry(source.Reward.Player.NetId).CardChoices;
                int start = history.Count;
                source.Reward.OnSkipped();
                if (history.Count == start + source.Cards.Length)
                    historyStarts.Add(source, start);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                ReportFailure("Recording card offers", slot, source.Seat, error);
            }
        }

        foreach (var (slot, source, _, option) in decisions.Where(d => CardDraftPool.IsReroll(d.Option)))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await option!.OnSelect();
                var next = Sts2ApiCompat.CardResults(source.Reward).ToArray();
                if (next.Length == 0 || next.Any(r => source.Cards.Contains(r.Card, ReferenceEqualityComparer.Instance)))
                    throw new InvalidOperationException("Reroll did not replace the drafted cards.");
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // The original cards may already belong to other winners.
                source.Set.Rewards.Remove(source.Reward);
                ReportFailure("Card reroll", slot, source.Seat, error);
            }
        }

        foreach (var (slot, source, item, option) in decisions)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var player = source.Reward.Player;
                if (item is not null)
                {
                    // Keep the registered instance and its non-relic state. Owner-relic upgrades and enchantments follow the recipient.
                    var card = run.ContainsCard(item.Card) ? item.Card : run.LoadCard(item.Card.ToSerializable(), player);
                    if (card.Owner != player)
                        card.GiveToAnotherPlayer(player);
                    item.ApplyForCommit(card, player, source);

                    var result = await CardPileCmd.Add(card, PileType.Deck, skipVisuals: true);
                    token.ThrowIfCancellationRequested();
                    if (result.success)
                    {
                        var history = run.CurrentMapPointHistoryEntry!.GetEntry(player.NetId).CardChoices;
                        var picked = new CardChoiceHistoryEntry(result.cardAdded, wasPicked: true);
                        if (item.OwnerSeat == source.Seat && historyStarts.TryGetValue(source, out int start))
                            history[start + Array.IndexOf(source.Cards, item.Card)] = picked;
                        else
                            history.Add(picked);
                    }
                    await Hook.AfterRewardTaken(run, player, source.Reward);
                }
                else if (option is not null && !CardDraftPool.IsReroll(option))
                {
                    await option.OnSelect();
                    token.ThrowIfCancellationRequested();
                    if (option.AfterSelected == PostAlternateCardRewardAction.EndSelectionAndCompleteReward)
                        await Hook.AfterRewardTaken(run, player, source.Reward);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                ReportFailure(item is null ? $"Alternative {option?.OptionId}" : $"Card {item.Card.Id}",
                    slot, source.Seat, error);
            }
        }
    }
}
