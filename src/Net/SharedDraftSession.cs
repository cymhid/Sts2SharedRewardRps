using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Random;
using SharedRewardRps.Config;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Extensions;

namespace SharedRewardRps.Net;

internal sealed record DraftParticipant(int Seat, ulong? NetId, Player Avatar, string Label, CharacterModel? DisplayCharacter = null);

internal static class DraftChoice
{
    internal const int Skip = -1;
    internal static int AlternativeVote(int index) => -2 - index;
    internal static int AlternativeIndex(int vote) => -2 - vote;
}

internal sealed record DraftFight(int Item, int Winner, int[] Seats, RelicPickingFight Fight);

internal readonly record struct DraftAward(int Item, int Seat, RelicPickingResultType Type);

internal sealed record DraftRound(DraftAward[] Awards, DraftFight[] Fights, int[] AutoSkipped)
{
    internal bool IsFinal => Fights.All(fight => fight.Seats.All(seat =>
        Awards.Any(award => award.Seat == seat) || AutoSkipped.Contains(seat)));
}

// One common slot. Item and seat indices remain stable across all re-picks.
internal sealed class SharedDraftSession<T>(
    IReadOnlyList<T> items,
    IEnumerable<int> seats,
    LoserBehavior loserBehavior,
    Rng rng,
    Func<int, T, bool>? canPick = null,
    Func<int, int>? alternativeCount = null)
{
    private const int Skip = DraftChoice.Skip;
    private static readonly RelicPickingFightMove[] Moves = Enum.GetValues<RelicPickingFightMove>();
    private readonly SortedSet<int> _active = new(seats);
    private readonly SortedSet<int> _remaining = new(Enumerable.Range(0, items.Count));
    private readonly Dictionary<int, int> _votes = new();

    internal int Round { get; private set; }
    internal IReadOnlyCollection<int> Active => _active;
    internal IReadOnlyCollection<int> Remaining => _remaining;
    internal IReadOnlyDictionary<int, int> Votes => _votes;
    internal bool Finished => _active.Count == 0;
    internal bool CanResolve => _active.All(_votes.ContainsKey);

    internal bool TryVote(int seat, int item)
    {
        if (CanResolve || !_active.Contains(seat)
            || (item >= 0 ? !CanPick(seat, item) : item != Skip
                && DraftChoice.AlternativeIndex(item) >= (alternativeCount?.Invoke(seat) ?? 0))
            || (_votes.TryGetValue(seat, out int previous) && previous == item))
            return false;

        _votes[seat] = item;
        return true;
    }

    internal bool HasChoice(int seat) => _remaining.Any(item => CanPick(seat, item))
        || (alternativeCount?.Invoke(seat) ?? 0) > 0;

    internal bool CanPick(int seat, int item) =>
        _remaining.Contains(item) && (canPick?.Invoke(seat, items[item]) ?? true);

    internal bool ForceSkip(int seat, bool replaceVote)
    {
        if (!_active.Contains(seat) || (_votes.TryGetValue(seat, out int vote) && (!replaceVote || vote == Skip)))
            return false;

        _votes[seat] = Skip;
        return true;
    }

    internal DraftRound Resolve(IReadOnlyDictionary<int, DraftParticipant> players)
    {
        if (!CanResolve)
            throw new InvalidOperationException("The draft round is still accepting votes.");

        var awards = new List<DraftAward>();
        var fights = new List<DraftFight>();
        var losers = new SortedSet<int>();
        var autoSkipped = new List<int>();
        foreach (var group in _active.Where(seat => _votes[seat] >= 0).GroupBy(seat => _votes[seat]).OrderBy(g => g.Key))
        {
            int[] contenders = group.ToArray();
            if (contenders.Length == 1)
            {
                awards.Add(new(group.Key, contenders[0], RelicPickingResultType.OnlyOnePlayerVoted));
                continue;
            }

            var fight = Fight(group.Key, contenders, players);
            fights.Add(fight);
            awards.Add(new(group.Key, fight.Winner, RelicPickingResultType.FoughtOver));
            losers.UnionWith(contenders.Where(seat => seat != fight.Winner));
        }

        _remaining.ExceptWith(awards.Select(award => award.Item));
        if (loserBehavior == LoserBehavior.AutoAssign && losers.Count > 0)
        {
            // Keep the native order when everyone is eligible. Only displace an earlier
            // match when that makes room for another loser without costing anyone a prize.
            var consolation = _remaining.ToList().StableShuffle(rng);
            var assigned = new Dictionary<int, int>();
            bool Place(int seat, HashSet<int> visited)
            {
                foreach (int item in consolation)
                {
                    if (!CanPick(seat, item) || assigned.ContainsKey(item))
                        continue;
                    assigned[item] = seat;
                    return true;
                }
                foreach (int item in consolation)
                {
                    if (!CanPick(seat, item) || !visited.Add(item) || !Place(assigned[item], visited))
                        continue;
                    assigned[item] = seat;
                    return true;
                }
                return false;
            }
            foreach (int seat in losers)
                Place(seat, []);
            var prizes = assigned.ToDictionary(pair => pair.Value, pair => pair.Key);
            foreach (int seat in losers)
            {
                int item = prizes.GetValueOrDefault(seat, Skip);
                if (item == Skip)
                {
                    autoSkipped.Add(seat);
                    continue;
                }

                _remaining.Remove(item);
                awards.Add(new(item, seat, RelicPickingResultType.ConsolationPrize));
            }
            losers.Clear();
        }

        _active.Clear();
        foreach (int seat in losers)
        {
            if (HasChoice(seat))
                _active.Add(seat);
            else
                autoSkipped.Add(seat);
        }
        _votes.Clear();
        Round++;
        return new(awards.ToArray(), fights.ToArray(), autoSkipped.ToArray());
    }

    private DraftFight Fight(int item, int[] seats, IReadOnlyDictionary<int, DraftParticipant> players)
    {
        // Match GenerateRelicFight exactly. Seat identity lets simulated teammates reuse a real avatar
        // and allows cards to participate without passing a fabricated RelicModel.
        var fight = new RelicPickingFight();
        fight.playersInvolved.AddRange(seats.Select(seat => players[seat].Avatar));
        bool[] alive = seats.Select(_ => true).ToArray();
        int survivors = seats.Length;
        int shownTies = 0;
        while (survivors > 1)
        {
            var round = new RelicPickingFightRound();
            for (int i = 0; i < seats.Length; i++)
                round.moves.Add(alive[i] ? rng.NextItem(Moves) : null);

            var distinct = round.moves.OfType<RelicPickingFightMove>().Distinct().ToArray();
            if (distinct.Length != 2)
            {
                // Wide fights roll many three-way ties. Keep drawing exactly as vanilla and
                // transmit only a few ties, plus every round that eliminates a contender.
                if (shownTies < SidecarMessages.MaxShownTies)
                {
                    fight.rounds.Add(round);
                    shownTies++;
                }
                continue;
            }

            fight.rounds.Add(round);

            var losing = ((int)distinct[0] + 1) % Moves.Length == (int)distinct[1] ? distinct[0] : distinct[1];
            for (int i = 0; i < seats.Length; i++)
            {
                if (round.moves[i] != losing)
                    continue;

                alive[i] = false;
                survivors--;
            }
        }

        return new(item, seats[Array.IndexOf(alive, true)], seats, fight);
    }
}
