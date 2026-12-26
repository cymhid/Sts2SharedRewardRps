using System.Diagnostics;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using SharedRewardRps.Config;
using SharedRewardRps.Net;
using SharedRewardRps.Patches;
using SharedRewardRps.UI;

partial class Cases
{
    static void Stress()
    {
        var rng = new Rng(20261212UL);
        var players = Enumerable.Range(0, 16).ToDictionary(x => x, x => new DraftParticipant(x, (ulong)(x + 1), null!, "p" + x));
        void Check(bool ok, string note) { if (!ok) throw new Exception(note); }
        int count = 0, rounds = 0, fights = 0;
        foreach (var mode in Enum.GetValues<LoserBehavior>())
            for (int n = 2; n <= 16; n++)
                for (int run = 0; run < 100; run++)
                {
                    var seats = Enumerable.Range(0, n).ToArray();
                    var s = new SharedDraftSession<int>(seats, seats, mode, rng);
                    var won = new HashSet<int>(); var items = new HashSet<int>();
                    while (!s.Finished)
                    {
                        foreach (var seat in s.Active) Check(s.TryVote(seat, run % 5 == 0 ? s.Remaining.First() : rng.NextItem(s.Remaining.ToArray())), "vote");
                        var res = s.Resolve(players);
                        Check(res.IsFinal == s.Finished, "finish");
                        foreach (var a in res.Awards) Check(won.Add(a.Seat) && items.Add(a.Item), "duplicate");
                        var packet = new Packet(new(1, 1, 1, 1), DraftKind.Relic, 0, s.Round - 1, RewardDraftFlow.ToWire(res));
                        var wire = SidecarMessages.Encode(packet);
                        Check(wire.SequenceEqual(SidecarMessages.Encode(SidecarMessages.Decode(wire))), "wire");
                        rounds++; fights += res.Fights.Length;
                    }
                    Check(won.Count == n, "lost"); count++;
                }
        Console.WriteLine($"PASS sessions={count} rounds={rounds} fights={fights} n=2..16 modes=2");
        var test = new SharedDraftSession<int>([0, 1], [0, 1], LoserBehavior.RePick, rng);
        Check(test.TryVote(0, 0) && test.TryVote(0, 1) && test.TryVote(1, 0) && !test.TryVote(0, 0), "revote");
        Console.WriteLine("PASS change before everyone voted, lock after");
        var config = new RuntimeConfigSnapshot(true, true, true, false, LoserBehavior.AutoAssign, 15, true);
        foreach (var msg in new IRewardMessage[] { new ConfigSync(config, true), new CancelRequest(), new CommitReady(), new PrepareCommit() })
        {
            var p = new Packet(new(1, 0, 2, 1), DraftKind.Card, 2, 1, msg, 3);
            var wire = SidecarMessages.Encode(p);
            Check(SidecarMessages.Decode(wire) == p, "v6 packet");
            try { SidecarMessages.Decode([.. wire, 0]); throw new Exception("trailing payload accepted"); }
            catch (InvalidDataException) { }
        }
        Check(DraftOverlayText.Columns(6, 5, 2) == 3 && DraftOverlayText.Columns(8, 5, 2) == 4
            && DraftOverlayText.Columns(10, 5, 2) == 5 && DraftOverlayText.Columns(12, 5, 2) == 4, "grid");
        Console.WriteLine("PASS v6 packets, trailing-byte rejection, grid sizing");
    }

    static void Matching()
    {
        var seats = new[] { 0, 1, 2, 3 };
        var ps = seats.ToDictionary(x => x, x => new DraftParticipant(x, (ulong)x, null!, "P"));
        var baseGame = new SharedDraftSession<int>(seats, seats, LoserBehavior.AutoAssign, new Rng(3));
        foreach (int p in seats) baseGame.TryVote(p, 0);
        int winner = baseGame.Resolve(ps).Fights[0].Winner;
        int[] losers = seats.Where(x => x != winner).ToArray();
        for (int mask = 0; mask < 512; mask++)
        {
            bool Eligible(int p, int i) => i == 0 || p == winner || (mask & (1 << (Array.IndexOf(losers, p) * 3 + i - 1))) != 0;
            int Max(int n, int used)
            {
                if (n == 3) return 0;
                int best = Max(n + 1, used);
                for (int i = 1; i <= 3; i++)
                    if ((used & 1 << i) == 0 && Eligible(losers[n], i))
                        best = Math.Max(best, 1 + Max(n + 1, used | 1 << i));
                return best;
            }
            var g = new SharedDraftSession<int>(seats, seats, LoserBehavior.AutoAssign, new Rng(3), Eligible);
            foreach (int p in seats) g.TryVote(p, 0);
            var r = g.Resolve(ps);
            Check(r.Awards.Length == 1 + Max(0,0) && r.Awards.All(a => Eligible(a.Seat, a.Item)), "non-maximal match");
        }
        Console.WriteLine("PASS all 512 three-loser eligibility matrices vs brute force");
    }

    sealed class FaultyRelic(Player owner, bool afterAdd) : RelicReward(ModelDb.Relic<Vajra>().ToMutable(), owner)
    {
        public int Calls;
        protected override Task<bool> OnSelect()
        {
            Calls++;
            if (afterAdd) Player.AddRelicInternal(Relic!, silent: true);
            throw new InvalidOperationException("injected test failure");
        }
    }

    static void Faults()
    {
        foreach (bool after in new[] { false, true })
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a,b], seed: "INJECT");
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            var ps = new Dictionary<int, DraftParticipant> { [0] = new(0, 1, a, "A"), [1] = new(1, 2, b, "B") };
            var one = Generated(a); var two = Generated(b);
            var fail = new FaultyRelic(a, after);
            var other = new RelicReward(ModelDb.Relic<OrnamentalFan>().ToMutable(), b);
            one.Rewards.Add(fail); two.Rewards.Add(other);
            DraftItem[][] rows = [[new RelicDraftItem(0, fail, one), new RelicDraftItem(1, other, two)]];
            Task Apply() => RewardAwardExecutor.ApplyRelics(rows, [new DraftSlotCommit([0,1], [])], ps, CancellationToken.None);
            Apply().GetAwaiter().GetResult();
            Check(fail.Calls == 1 && a.Relics.Count(x => x is Vajra) == (after ? 1 : 0), "retry");
            Check(b.Relics.Count(x => x is OrnamentalFan) == 1, "unrelated reward lost");
            Check(one.Rewards.Single() is CardReward && two.Rewards.Single() is CardReward, "personal rewards");
            try { Apply().GetAwaiter().GetResult(); throw new Exception("duplicate accepted"); }
            catch (InvalidDataException) { }
            Check(fail.Calls == 1 && b.Relics.Count(x => x is OrnamentalFan) == 1, "duplicate execution");
        }
        Console.WriteLine("PASS failure before/after grant, later relic and personal cards preserved, replay rejected");
    }

    static void CardsAndReroll()
    {
        foreach (bool reroll in new[] { false, true })
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "SWAP");
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            var sa = Generated(a); var sb = Generated(b);
            var origin = (CardReward)sa.Rewards.Single();
            origin.CanReroll = reroll;
            var pools = CardDraftPool.Build([sa,sb], [0,1], m, new Dictionary<int,CharacterModel>(), null);
            var pool = pools.Single();
            int[] w = Enumerable.Repeat(-1, pool.Items.Length).ToArray();
            int first = Array.FindIndex(pool.Items, i => i.OwnerSeat == 0);
            int other = Array.FindIndex(pool.Items, i => i.OwnerSeat == 1);
            w[first] = 1;
            if (!reroll) w[other] = 0;
            int option = Array.FindIndex(pool.Alternatives(0), CardDraftPool.IsReroll);
            if (reroll) Check(option >= 0, "missing native reroll");
            var plan = new DraftSlotCommit(w, reroll ? [new CardAlternativeChoice(0,option)] : []);
            Check(pool.IsIntact(m), "source cards");
            RewardAwardExecutor.ApplyCards(pools, [plan], m, CancellationToken.None).GetAwaiter().GetResult();
            Check(!pool.IsIntact(m) && sb.Rewards.Count == 0, "stale sources accepted");
            Check(b.Deck.Cards.Single() == pool.Items[first].Card, "wrong transfer");
            if (reroll)
            {
                var fresh = SharedRewardRps.Compat.Sts2ApiCompat.CardResults(origin).ToArray();
                Check(sa.Rewards.Single() == origin && a.Deck.Cards.Count == 0 && fresh.Length > 0
                    && !fresh.Any(c => pool.Items.Any(i => ReferenceEquals(c.Card, i.Card))), "reroll");
            }
            else
                Check(a.Deck.Cards.Single() == pool.Items[other].Card && sa.Rewards.Count == 0, "swap");
        }
        Console.WriteLine("PASS two-way card transfers and personal reroll after sharing");
    }

    static void HostChecks(RunState run, NetClientGameService net, CombatRoom room, RuntimeConfigSnapshot cfg,
        Dictionary<int, DraftParticipant> players, CardDraftItem[] items)
    {
        using var f = new RewardDraftFlow(room, run, net, null, cfg, 0, DraftKind.Card);
        var host = Empty<NetHostGameService>();
        static List<T> EmptyList<T>(IReadOnlyList<T>? _) => new();
        var peers = EmptyList(host.ConnectedPeers);
        peers.Add(new() { peerId = 2, readyForBroadcasting = true });
        Field(host, "_connectedPeers", peers);
        Field(f, "_net", host); Field(f, "_players", players); Field(f, "_localNetId", 1UL);
        Field(f, "_hostOffer", new ConfigSync(cfg, true)); Field(f, "_fingerprint", 11UL);
        Field(f, "_pools", new DraftItem[][] { items });
        Field(f, "_slot", 0); Field(f, "_round", 0); Field(f, "_collecting", true);
        Field(f, "_open", new RoundOpen([0,1],[0,1]));
        Field(f, "_openedAt", Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency);
        var session = new SharedDraftSession<DraftItem>(items, [0,1], LoserBehavior.RePick, new Rng(2));
        Field(f, "_session", session);
        Field(f, "_recipients", new int[][] { [1,-1] });
        Field(f, "_alternatives", new SortedDictionary<int,int>[] { new() });
        SetProp(RunManager.Instance, "NetService", host);
        try
        {
            void Send(IRewardMessage msg, int slot = 0) =>
                f.Receive(2, new Packet(DraftRoom.From(run.RunLocation), DraftKind.Card, slot, slot, msg));
            Send(new Ready(11)); Call(f, "AcceptVote", 0, 0, 0u); Send(new Hello(), -1);
            Check(SidecarProtocol.Captured.Any(p => p.Message is RoundOpen { ElapsedSeconds: >= 2 })
                && SidecarProtocol.Captured.Any(p => p.Message is Vote { Seat: 0, Item: 0 }), "snapshot");
            Check((int)Call(f,"FirstOrphanedSlot")! == -1, "premature redraft");
            peers.Clear();
            Check((int)Call(f,"FirstOrphanedSlot")! == 0, "lost winner");
            Call(f, "ResetFrom", 0);
            Check((int)Call(f,"FirstOrphanedSlot")! == -1, "reset");
            peers.Add(new() { peerId = 2, readyForBroadcasting = true });
            Send(new CancelRequest());
            try { Call(f, "CheckRoundConnections"); throw new Exception("ignored client cancel"); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is InvalidOperationException) { }
        }
        finally
        {
            Field(f, "_net", net);
            SetProp(RunManager.Instance, "NetService", net);
            SidecarProtocol.Captured.Clear();
        }
        Console.WriteLine("PASS host snapshot recovery, disconnected winner reset, client cancel");
    }

    static void Handshake(RunState run, NetClientGameService net, CombatRoom room, RuntimeConfigSnapshot cfg,
        CardDraftPool[] cp, Player a, Player b)
    {
        var config = cfg with { RedistributeDisconnected = true };
        var loc = DraftRoom.From(run.RunLocation);
        var items = cp[0].Items;
        var ps = new Dictionary<int, DraftParticipant> { [0] = new(0, 1, a, "A"), [1] = new(1, 2, b, "B") };
        HostChecks(run, net, room, config, ps, items);
        using var f = new RewardDraftFlow(room, run, net, null, config, 0, DraftKind.Card);
        var assignments = new[] { Enumerable.Repeat(-1, items.Length).ToArray() };
        Field(f, "_players", ps); Field(f, "_pools", new DraftItem[][] { items }); Field(f, "_cardPools", cp);
        Field(f, "_alternatives", new SortedDictionary<int,int>[] { new() });
        Field(f, "_cardClasses", new Dictionary<int, CardPoolModel> { [0] = a.Character.CardPool, [1] = b.Character.CardPool });
        Field(f, "_fingerprint", Finger(cp)); Field(f, "_recipients", assignments);
        void Send(IRewardMessage msg, int gen = 0) => f.Receive(1, new Packet(loc, DraftKind.Card, 0, 0, msg, gen));
        Send(new ConfigSync(config, true));
        var open = new RoundOpen([0,1], Enumerable.Range(0, items.Length).ToArray());
        RoundResolved Result(int p) => new([new DraftAward(0, p, RelicPickingResultType.OnlyOnePlayerVoted)], [], []);
        Send(open); Send(Result(0));
        Send(open,1); Send(Result(0)); // Delayed packet from the abandoned generation.
        Send(Result(1),1); Send(new PrepareCommit()); Send(new PrepareCommit(),1);
        var client = (Task)Call(f, "RunClient")!;
        Check(SidecarProtocol.Captured.Count(p => p.Message is RoundAck) == 2, "missing playback ACK");
        Check(SidecarProtocol.Captured.Single(p => p.Message is CommitReady).Generation == 1, "wrong prepare");
        Check(assignments[0][0] == 1, "redraft result");
        var commit = new DraftCommit(loc, DraftKind.Card, Finger(cp), [new(assignments[0], [])]);
        var decoded = SidecarMessages.DecodeCommit(SidecarMessages.EncodeCommit(commit));
        f.ApplyCommit(2, decoded).GetAwaiter().GetResult();
        Check(b.Deck.Cards.Count == 0, "non-authority commit");
        f.ApplyCommit(1, decoded).GetAwaiter().GetResult();
        f.ApplyCommit(1, decoded).GetAwaiter().GetResult();
        client.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        Check(b.Deck.Cards.Count == 1 && a.Deck.Cards.Count == 0, "duplicate grant");
        var votes = new SharedDraftSession<DraftItem>(items, [0,1], LoserBehavior.RePick, new Rng(1));
        Field(f, "_config", cfg with { PickTimeoutSeconds = 15 }); Field(f, "_session", votes);
        Field(f, "_openedAt", Stopwatch.GetTimestamp() - 16 * Stopwatch.Frequency);
        Call(f, "AcceptVote", 0, 0, 0u); Call(f, "AcceptVote", 1, 1, 1u);
        Check(votes.Votes.Count == 0, "late votes accepted");
        Console.WriteLine("PASS spectator, redraft, stale packets, final ACK, duplicate grant, deadline");
    }
}
