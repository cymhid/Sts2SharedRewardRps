using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.TestSupport;
using SharedRewardRps.Patches;
using MegaCrit.Sts2.Core.Random;
using System.Reflection;
using MegaCrit.Sts2.Core.Multiplayer;
using SharedRewardRps.Config;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using System.Security.Cryptography;
using System.Buffers.Binary;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Map;
using SharedRewardRps.Net;
using SharedRewardRps.UI;
using MegaCrit.Sts2.Core.Platform;
using System.Runtime.CompilerServices;
var alc = Headless.Load();
var asm = alc.LoadFromAssemblyPath(Assembly.GetExecutingAssembly().Location);
asm.GetType("Cases")!.GetMethod("Run")!.Invoke(null, null);
partial class Cases
{
    // 从空的独立随机流开始，模拟人类和一个 AI 争同一张牌，再让输家重选。
    static void SoloWithVotes()
    {
        int wins = 0;
        for (int seed = 0; seed < 200; seed++)
        {
            var p = NewPlayer<Ironclad>(1);
            var run = RunState.CreateForTest([p], seed: "SOLO" + seed);
            run.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            var ai = CardDraftPool.DebugCharacters(p.Character, 1).Single();
            var rng = STS2RitsuLib.RitsuLibFramework.GetModRunRng(run, "SharedRewardRps", "shared_rps");
            var pools = CardDraftPool.Build([Generated(p)], [0], run, new Dictionary<int, CharacterModel> { { 1, ai } }, rng);
            var items = pools.Single().Items;
            Check(items.All(i => i.Card.IsAllowedInRun(run)), $"forbidden card in SOLO{seed}");
            int target = Array.FindIndex(items, i => i.OwnerSeat == 1);
            var ps = new Dictionary<int, DraftParticipant> { { 0, new(0, 1, p, "A") }, { 1, new(1, null, p, "AI") } };
            var session = new SharedDraftSession<CardDraftItem>(items, [0, 1], LoserBehavior.RePick, rng, (seat, item) => CardDraftPool.Eligible(seat, item, seat == 0 ? p.Character.CardPool : ai.CardPool, true));
            Check(session.TryVote(0, target) && session.TryVote(1, target), "target rejected");
            var res = session.Resolve(ps);
            if (res.Fights.Single().Winner != 0) continue;
            int[] w = Enumerable.Repeat(-1, items.Length).ToArray(); w[target] = 0;
            while (!session.Finished)
            {
                var available = session.Remaining.Where(i => session.CanPick(1, i)).ToArray(); Check(session.TryVote(1, rng.NextItem(available)), "ai");
                foreach (var a in session.Resolve(ps).Awards) w[a.Item] = a.Seat;
            }
            Commit(run, pools, w);
            var won = p.Deck.Cards.Single();
            Check(won.IsAllowedInRun(run), "solo restriction");
            wins++;
        }
        Check(wins > 0, "no solo sample found");
        Console.WriteLine($"Solo: 200 seeds filtered, {wins} contested AI rewards entered the deck legally.");
    }
    static void Check(bool ok, string info) { if (!ok) throw new Exception(info); }
    // 原版与模组共用起始种子。先比较赢家和所有保留的出拳，再单独比较补偿顺序。
    static void CompareRules()
    {
        var players = Enumerable.Range(1, 16).Select(i => NewPlayer<Ironclad>((ulong)i)).ToList();
        var participants = players.Select((p, i) => new DraftParticipant(i, p.NetId, p, "P" + i)).ToDictionary(p => p.Seat);
        var modes = Enum.GetValues<RelicPickingFightMove>();
        int compared = 0, total = 0, different = 0, examples = 0;
        for (int n = 2; n <= 16; n++)
        {
            var people = players.Take(n).ToList();
            var seats = Enumerable.Range(0, n).ToArray();
            for (ulong seed = 0; seed < 100; seed++)
            {
                var a = new Rng(seed); var b = new Rng(seed);
                var result = RelicPickingResult.GenerateRelicFight(people, ModelDb.Relic<Vajra>(), 0, () => a.NextItem(modes));
                var s = new SharedDraftSession<int>(seats, seats, LoserBehavior.AutoAssign, b);
                foreach (int seat in seats) Check(s.TryVote(seat, 0), "vote");
                var outcome = s.Resolve(participants);
                var winner = outcome.Fights.Single().Winner;
                Check(winner == players.IndexOf(result.player!), "winner differs");
                int ties = 0;
                var moves = result.fight!.rounds.Where(r => r.moves.OfType<RelicPickingFightMove>().Distinct().Count() == 2 || ties++ < 4).ToList();
                var sent = outcome.Fights[0].Fight.rounds;
                Check(sent.Count == moves.Count && sent.Zip(moves).All(x => x.First.moves.SequenceEqual(x.Second.moves)), "moves differ");
                compared++;
                if (n == 4)
                {
                    var reference = seats.Skip(1).ToList().StableShuffle(a);
                    var mod = outcome.Awards.Skip(1).Select(x => x.Item).ToArray();
                    total++; if (!mod.SequenceEqual(reference)) { different++; if (examples++ == 0) Console.WriteLine($"n=4 seed={seed} expected shuffle=[{string.Join(",", reference)}] mod=[{string.Join(",", mod)}]"); }
                }
            }
        }
        Check(different == 0, "native consolation order");
        Console.WriteLine($"RPS native/mod matching winners+shown moves {compared}, n=4 consolation orders different={different}/{total}");
    }
    // 这里指定三件真实遗物和两名已有同名遗物的角色，不假定它们在实盘中的出现概率。
    static void Relics()
    {
        var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2); var c = NewPlayer<Regent>(3);
        var players = new[] { a, b, c };
        var state = RunState.CreateForTest(players, seed: "relictest");
        var room = Empty<CombatRoom>(); state.PushRoom(room);
        var net = Empty<NetClientGameService>(); net.Initialize(new LocalPeer(net), default);
        var cfg = new RuntimeConfigSnapshot(true, true, true, true, LoserBehavior.AutoAssign, 0);
        using var f = new RewardDraftFlow(room, state, net, null, cfg, 0, DraftKind.Relic);
        var ps = players.Select((p, i) => new DraftParticipant(i, p.NetId, p, "player " + i)).ToDictionary(p => p.Seat);
        Field(f, "_players", ps);
        b.AddRelicInternal(ModelDb.Relic<Vajra>().ToMutable(), silent: true);
        c.AddRelicInternal(ModelDb.Relic<Vajra>().ToMutable(), silent: true);
        var sets = players.Select(p => new RewardsSet(p, Empty<RewardsSetSynchronizer>())).ToArray();
        sets[0].Rewards.Add(new RelicReward(ModelDb.Relic<Vajra>().ToMutable(), a));
        sets[1].Rewards.Add(new RelicReward(ModelDb.Relic<OrnamentalFan>().ToMutable(), b));
        sets[2].Rewards.Add(new RelicReward(ModelDb.Relic<BloodVial>().ToMutable(), c));
        int[] seats = [0, 1, 2];
        var pools = (RelicDraftItem[][])Call(f, "BuildRelicPools", sets, seats)!;
        Field(f, "_pools", pools);
        Field(f, "_fingerprint", Call(f, "PoolFingerprint")!);
        var pick = (Func<int, DraftItem, bool>)typeof(RewardDraftFlow).GetMethod("CanPick", All)!.CreateDelegate(typeof(Func<int, DraftItem, bool>), f);
        var game = new SharedDraftSession<DraftItem>(pools[0], seats, LoserBehavior.AutoAssign, new Rng(0), pick);
        foreach (var seat in seats) Check(game.TryVote(seat, 2), "cannot vote");
        var res = game.Resolve(ps);
        Console.WriteLine($"Vajra eligible A/B/C={pick(0, pools[0][0])}/{pick(1, pools[0][0])}/{pick(2, pools[0][0])}, seed 0 awards {string.Join(",", res.Awards.Select(x => x.Item + "->" + x.Seat))}, skipped={string.Join(",", res.AutoSkipped)}");
        Check(res.AutoSkipped.Length == 0 && res.Awards.Length == 3 && res.Awards.Single(x => x.Item == 0).Seat == 0, "assignment");
        Field(f, "_recipients", new[] { new int[] { -1,-1,-1 } });
        Call(f, "RecordAwards", 0, res.Awards);
        bool Accept(int[] plan) => (bool)Call(f, "ValidCommit", (object)new DraftSlotCommit[] { new(plan, []) })!;
        Check(!Accept([1,1,2]) && !Accept([1,0,2]) && Accept([0,1,2]), "relic validation");
        Console.WriteLine($"commit checks: two relics to seat 1 accepted={Accept([1, 1, 2])}, blocked Vajra to seat 1 accepted={Accept([1, 0, 2])}");
    }
    static RewardsSet Generated(Player p)
    {
        var set = new RewardsSet(p, Empty<RewardsSetSynchronizer>());
        var cr = new CardReward(CardCreationOptions.ForRoom(p, RoomType.Monster).WithFlags(CardCreationFlags.IsFromCombat), 3, p, Empty<PlayerChoiceSynchronizer>(), Empty<CardSelectorStack>());
        set.Rewards.Add(cr); cr.Populate(); return set;
    }
    static string Desc(CardModel c) => $"{c.Id} +{c.CurrentUpgradeLevel} {c.Enchantment?.Id.ToString() ?? "plain"}";

    static void ReverseRelicTest<R>(bool giveDamagedOrDuplicateToB = false) where R : RelicModel
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "REV" + seed);
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            m.PushRoom(Empty<CombatRoom>());
            a.AddRelicInternal(ModelDb.Relic<R>().ToMutable(), silent: true);
            if (giveDamagedOrDuplicateToB)
            {
                var copy = ModelDb.Relic<R>().ToMutable();
                if (copy is LavaLamp lamp) lamp.TookDamageThisCombat = true;
                b.AddRelicInternal(copy, silent: true);
            }
            var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
            bool expectUpgrade = typeof(R) == typeof(FrozenEgg) || typeof(R) == typeof(MoltenEgg)
                || typeof(R) == typeof(ToxicEgg) || typeof(R) == typeof(LavaLamp) || typeof(R) == typeof(SilverCrucible);
            var index = Array.FindIndex(cp[0].Items, i => i.OwnerSeat == 0
                && (expectUpgrade ? i.UpgradedByOwnerRelic : i.EnchantedByOwnerRelic != RelicEnchantmentKind.None));
            if (index < 0) continue;

            var item = cp[0].Items[index];
            var fp = Finger(cp);
            var ownerPrev = item.PreviewFor(a, cp[0].SourceFor(0));
            var recipientPrev = item.PreviewFor(b, cp[0].SourceFor(1));
            Check(Finger(cp) == fp, "preview changed original pool");
            if (expectUpgrade)
            {
                Check(ownerPrev.CurrentUpgradeLevel == 1, $"{typeof(R).Name} owner lost upgrade in preview");
                Check(recipientPrev.CurrentUpgradeLevel == 0, $"{typeof(R).Name} leaked upgrade to non-owner preview");
                Check(item.Card.CurrentUpgradeLevel == 1, $"{typeof(R).Name} preview mutated source card");
            }
            else
            {
                Check(ownerPrev.Enchantment != null, $"{typeof(R).Name} owner lost enchantment in preview");
                Check(recipientPrev.Enchantment == null, $"{typeof(R).Name} leaked enchantment to non-owner preview");
                Check(item.Card.Enchantment != null, $"{typeof(R).Name} preview mutated source card");
            }

            var winners = Enumerable.Repeat(-1, cp[0].Items.Length).ToArray();
            winners[index] = 1;
            Commit(m, cp, winners);
            var actual = b.Deck.Cards.Single();
            Check(actual.Owner == b && actual.Id == item.Card.Id, "wrong owner or ID");
            Check(Desc(recipientPrev) == Desc(actual), $"{typeof(R).Name} reverse preview mismatch: {Desc(recipientPrev)} vs {Desc(actual)}");
            Check(expectUpgrade ? actual.CurrentUpgradeLevel == 0 : actual.Enchantment == null, $"{typeof(R).Name} leaked effect on commit");
            Console.WriteLine($"reverse {typeof(R).Name}{(giveDamagedOrDuplicateToB ? "(B-copy)" : "")}: {Desc(actual)} stripped cleanly");
            return;
        }
        throw new Exception($"no reverse test card for {typeof(R).Name}");
    }

    static void RelicEdgeCases()
    {
        Check(SharedRewardRps.Compat.Sts2ApiCompat.CardDraftSupported, "CardDraftSupported should be true");

        // 1. Owner keeps own WingCharm Swift on commit, while non-owner does not.
        for (int seed = 0; seed < 40; seed++)
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "WING" + seed);
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            m.PushRoom(Empty<CombatRoom>());
            a.AddRelicInternal(ModelDb.Relic<WingCharm>().ToMutable(), silent: true);
            var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
            int index = Array.FindIndex(cp[0].Items, i => i.OwnerSeat == 0 && i.EnchantedByOwnerRelic == RelicEnchantmentKind.WingCharm);
            if (index < 0) continue;
            var prevA = cp[0].Items[index].PreviewFor(a, cp[0].SourceFor(0));
            Check(prevA.Enchantment?.Id == ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Swift>().Id, "owner lost Swift");
            var winners = Enumerable.Repeat(-1, cp[0].Items.Length).ToArray();
            winners[index] = 0;
            Commit(m, cp, winners);
            Check(a.Deck.Cards.Single().Enchantment?.Id == ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Swift>().Id, "owner commit lost Swift");
            break;
        }

        // 2. Natural Act upgrade is preserved when non-owner claims a card from an Egg/LavaLamp holder.
        bool verifiedNatural = false;
        for (int seed = 0; seed < 80 && !verifiedNatural; seed++)
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "NAT" + seed);
            m.CurrentActIndex = 2;
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            m.PushRoom(Empty<CombatRoom>());
            a.AddRelicInternal(ModelDb.Relic<FrozenEgg>().ToMutable(), silent: true);
            a.AddRelicInternal(ModelDb.Relic<MoltenEgg>().ToMutable(), silent: true);
            a.AddRelicInternal(ModelDb.Relic<ToxicEgg>().ToMutable(), silent: true);
            a.AddRelicInternal(ModelDb.Relic<LavaLamp>().ToMutable(), silent: true);
            var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
            int index = Array.FindIndex(cp[0].Items, i => i.OwnerSeat == 0 && i.Card.CurrentUpgradeLevel == 1 && !i.UpgradedByOwnerRelic);
            if (index < 0) continue;
            var prev = cp[0].Items[index].PreviewFor(b, cp[0].SourceFor(1));
            Check(prev.CurrentUpgradeLevel == 1, "natural upgrade stripped in preview");
            var winners = Enumerable.Repeat(-1, cp[0].Items.Length).ToArray();
            winners[index] = 1;
            Commit(m, cp, winners);
            Check(b.Deck.Cards.Single().CurrentUpgradeLevel == 1, "natural upgrade stripped on commit");
            verifiedNatural = true;
        }
        Check(verifiedNatural, "failed to find natural upgraded card");

        // 3. Recipient relic acquisition order is preserved (FresnelLens before Glitter => Nimble; Glitter before FresnelLens => Glam).
        foreach (bool lensFirst in new[] { true, false })
        {
            bool matched = false;
            for (int seed = 0; seed < 40 && !matched; seed++)
            {
                var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
                var m = RunState.CreateForTest([a, b], seed: "ORD" + seed);
                m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
                m.PushRoom(Empty<CombatRoom>());
                a.AddRelicInternal(ModelDb.Relic<ToxicEgg>().ToMutable(), silent: true);
                a.AddRelicInternal(ModelDb.Relic<Glitter>().ToMutable(), silent: true);
                if (lensFirst)
                {
                    b.AddRelicInternal(ModelDb.Relic<FresnelLens>().ToMutable(), silent: true);
                    b.AddRelicInternal(ModelDb.Relic<Glitter>().ToMutable(), silent: true);
                }
                else
                {
                    b.AddRelicInternal(ModelDb.Relic<Glitter>().ToMutable(), silent: true);
                    b.AddRelicInternal(ModelDb.Relic<FresnelLens>().ToMutable(), silent: true);
                }
                var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
                int index = Array.FindIndex(cp[0].Items, i => i.OwnerSeat == 0 && i.Card.Type == CardType.Skill
                    && i.Card.GainsBlock && i.UpgradedByOwnerRelic && i.EnchantedByOwnerRelic == RelicEnchantmentKind.Glitter);
                if (index < 0) continue;
                var prev = cp[0].Items[index].PreviewFor(b, cp[0].SourceFor(1));
                var expectedId = lensFirst
                    ? ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Nimble>().Id
                    : ModelDb.Enchantment<MegaCrit.Sts2.Core.Models.Enchantments.Glam>().Id;
                Check(prev.CurrentUpgradeLevel == 0 && prev.Enchantment?.Id == expectedId, $"order preview wrong: {Desc(prev)}");
                var winners = Enumerable.Repeat(-1, cp[0].Items.Length).ToArray();
                winners[index] = 1;
                Commit(m, cp, winners);
                var actual = b.Deck.Cards.Single();
                Check(actual.CurrentUpgradeLevel == 0 && actual.Enchantment?.Id == expectedId, $"order commit wrong: {Desc(actual)}");
                matched = true;
            }
            Check(matched, $"no card for lensFirst={lensFirst}");
        }
        Console.WriteLine("PASS relic edge cases: WingCharm owner-only, natural Act upgrade preserved, cross-relic strip/order");
    }

    // 两个角色各用原版普通战斗奖励生成三张牌，只让第二名领取第一名的牌。
    static void GeneratedTest<R>() where R : RelicModel
    {
        for (int seed = 0; seed < 30; seed++)
        {
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "RUN" + seed);
            m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            m.PushRoom(Empty<CombatRoom>());
            b.AddRelicInternal(ModelDb.Relic<R>().ToMutable(), silent: true);
            var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
            var index = Array.FindIndex(cp[0].Items, i => i.OwnerSeat == 0 && i.Card.IsUpgradable && typeof(R).Name switch
            {
                "FrozenEgg" => i.Card.Type == CardType.Power,
                "MoltenEgg" => i.Card.Type == CardType.Attack,
                "ToxicEgg" => i.Card.Type == CardType.Skill,
                "FresnelLens" => i.Card.GainsBlock,
                _ => true
            });
            if (index < 0) continue;
            var original = Finger(cp);
            var before = Desc(cp[0].Items[index].PreviewFor(b, cp[0].SourceFor(1)));
            Check(Finger(cp) == original, "preview changed pool");
            var fp = Finger(cp); var winners = Enumerable.Repeat(-1, cp[0].Items.Length).ToArray(); winners[index] = 1;
            Commit(m, cp, winners);
            var actual = b.Deck.Cards.Single();
            Check(actual.Owner == b && actual.Id == cp[0].Items[index].Card.Id, "wrong owner or ID");
            Check(before == Desc(actual), $"preview does not match deck: {before} vs {Desc(actual)}");
            bool expectUpgrade = typeof(R) == typeof(FrozenEgg) || typeof(R) == typeof(MoltenEgg)
                || typeof(R) == typeof(ToxicEgg) || typeof(R) == typeof(LavaLamp) || typeof(R) == typeof(SilverCrucible);
            Check(expectUpgrade ? actual.CurrentUpgradeLevel == 1 : actual.Enchantment != null, $"{typeof(R).Name} effect missing on recipient");
            Console.WriteLine($"generated RUN{seed} {typeof(R).Name} preview={before}, deck={Desc(actual)}, fp={fp:x}");
            return;
        }
        throw new Exception($"no generated card for {typeof(R).Name}");
    }
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static void SetProp(object obj, string name, object value) => obj.GetType().GetProperty(name, All)!.SetValue(obj, value);
    static void Field(object obj, string name, object value) => obj.GetType().GetField(name, All)!.SetValue(obj, value);
    static object? Call(object obj, string name, params object[] args) => obj.GetType().GetMethod(name, All)!.Invoke(obj, args);
    static T Empty<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static ulong Finger(CardDraftPool[] pools)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(pools.Length);
        foreach (var pool in pools) pool.WriteFingerprint(w);
        return BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(stream.ToArray()));
    }
    static void Commit(RunState r, CardDraftPool[] pools, int[] winners)
    {
        var plan = new DraftSlotCommit(winners, []);
        RewardAwardExecutor.ApplyCards(pools, [plan], r, CancellationToken.None).GetAwaiter().GetResult();
    }
    static void UiHelpersTest()
    {
        // Steam multiplayer resolves raw persona names without BBCode escaping and normalizes whitespace.
        string steamPeer = DraftOverlayText.ResolvePlayerName(
            PlatformType.Steam, false, false, 76561198000000001UL, "Ironclad",
            nameLookup: (p, id) => p == PlatformType.Steam && id == 76561198000000001UL ? "  [CN]\nAlice  " : null);
        Check(steamPeer == "[CN] Alice", $"steamPeer={steamPeer}");

        // Singleplayer prefers Steam local persona name if initialized, and falls back to title (never "Test Host") offline.
        string spSteam = DraftOverlayText.ResolvePlayerName(
            PlatformType.None, true, true, 1UL, "Ironclad",
            nameLookup: (p, id) => p == PlatformType.Steam && id == 999UL ? "LocalSteamUser" : "Test Host",
            primaryPlatformLookup: () => PlatformType.Steam,
            localIdLookup: _ => 999UL);
        Check(spSteam == "LocalSteamUser", $"spSteam={spSteam}");

        string spOffline = DraftOverlayText.ResolvePlayerName(
            PlatformType.None, true, true, 1UL, "铁甲战士",
            nameLookup: (_, _) => "Test Host",
            primaryPlatformLookup: () => PlatformType.None);
        Check(spOffline == "铁甲战士", $"spOffline={spOffline}");

        string throwing = DraftOverlayText.ResolvePlayerName(
            PlatformType.Steam, false, false, 42UL, "Silent",
            nameLookup: (_, _) => throw new InvalidOperationException("no steam"));
        Check(throwing == "Silent", $"throwing fallback={throwing}");

        // Display-width truncation handles ASCII and CJK cleanly.
        Check(DraftOverlayText.TruncateDisplayName("Alex", 14) == "Alex", "short ascii");
        Check(DraftOverlayText.TruncateDisplayName("小明", 14) == "小明", "short cjk");
        string longCjk = DraftOverlayText.TruncateDisplayName("一二三四五六七八九十", 14);
        Check(longCjk == "一二三四五六…", $"long cjk={longCjk}");
        string longAscii = DraftOverlayText.TruncateDisplayName("SuperLongSteamNickname123", 14);
        Check(longAscii == "SuperLongStea…", $"long ascii={longAscii}");

        // Duplicate characters get distinct accent colors; null Avatar participants do not throw.
        var p0 = NewPlayer<Ironclad>(1);
        var p1 = NewPlayer<Ironclad>(2);
        var p2 = NewPlayer<Silent>(3);
        var colors = DraftOverlayText.ResolveAccentColors(new Dictionary<int, DraftParticipant>
        {
            [0] = new(0, 1, p0, "P0"),
            [1] = new(1, 2, p1, "P1"),
            [2] = new(2, 3, p2, "P2"),
            [3] = new(3, null, null!, "AI")
        });
        Check(colors.Count == 4 && colors[0] != colors[1] && colors[0] != colors[2] && colors[1] != colors[2], "distinct accent colors");

        // Grouped card pool layout widths (cell=204, cardGap=8, padX=28, groupGap=20).
        float w2 = DraftOverlayText.ComputeGroupFlowWidth([3, 3], 1840f, 204f, 8f, 28f, 20f, out int[] cols2);
        Check(Math.Abs(w2 - 1332f) < 0.01f && cols2.SequenceEqual([3, 3]), $"2p3c w={w2}");
        float w4 = DraftOverlayText.ComputeGroupFlowWidth([3, 3, 3, 3], 1840f, 204f, 8f, 28f, 20f, out int[] cols4);
        Check(Math.Abs(w4 - 1332f) < 0.01f && cols4.SequenceEqual([3, 3, 3, 3]), $"4p3c w={w4}");
        float w4x2 = DraftOverlayText.ComputeGroupFlowWidth([2, 2, 2, 2], 1840f, 204f, 8f, 28f, 20f, out int[] cols4x2);
        Check(Math.Abs(w4x2 - 908f) < 0.01f && cols4x2.SequenceEqual([2, 2, 2, 2]), $"4p2c w={w4x2}");
        float wNarrow = DraftOverlayText.ComputeGroupFlowWidth([3, 3], 1000f, 204f, 8f, 28f, 20f, out int[] colsNarrow);
        Check(Math.Abs(wNarrow - 656f) < 0.01f && colsNarrow.SequenceEqual([3, 3]), $"narrow w={wNarrow}");

        // One-per-row large card layout (cell=292, cardGap=14, padX=28, maxGroupsPerRowOverride=1).
        float wLarge2 = DraftOverlayText.ComputeGroupFlowWidth([3, 3], 1840f, 292f, 14f, 28f, 20f, out int[] colsLarge2, maxGroupsPerRowOverride: 1);
        Check(Math.Abs(wLarge2 - 932f) < 0.01f && colsLarge2.SequenceEqual([3, 3]), $"large 2p3c w={wLarge2}");
        float wLargeUneven = DraftOverlayText.ComputeGroupFlowWidth([1, 1, 4], 1840f, 292f, 14f, 28f, 20f, out int[] colsLargeUneven, maxGroupsPerRowOverride: 1);
        Check(Math.Abs(wLargeUneven - 1238f) < 0.01f && colsLargeUneven.SequenceEqual([1, 1, 4]), $"large uneven w={wLargeUneven}");

        var settings = new ModSettingsModel();
        Check(settings.CardPoolLayout == CardPoolLayout.TwoPerRow, "default card layout");
        settings.CardPoolLayout = CardPoolLayout.OnePerRow;
        Check(settings.CardPoolLayout == CardPoolLayout.OnePerRow, "one per row card layout");
        settings.CardPoolLayout = (CardPoolLayout)99;
        Check(settings.CardPoolLayout == CardPoolLayout.TwoPerRow, "invalid card layout clamps to default");

        int[] waiting = DraftOverlayText.WaitingSeats([0, 1, 2, 3], new Dictionary<int, int> { [1] = 0, [3] = 2 });
        Check(waiting.SequenceEqual([0, 2]), "waiting seats");
        Console.WriteLine("PASS UI helpers (Steam name, truncation, duplicate-character accent colors, grouped & single-row frame layout)");
    }

    static Player NewPlayer<T>(ulong id) where T : CharacterModel
    {
        var c = ModelDb.Character<T>();
        return (Player)typeof(Player).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke([c, id, 70, 70, 3, 99, 3, 0, new RelicGrabBag(), UnlockState.all, null, null, null, null, null]);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void Run()
    {
        try
        {
            Console.WriteLine("start");
            TestMode.IsOn = true;
            typeof(MegaCrit.Sts2.Core.Modding.ModManager).GetProperty("State")!.SetValue(null, Enum.ToObject(typeof(MegaCrit.Sts2.Core.Modding.ModManager).GetProperty("State")!.PropertyType, 1));
            MegaCrit.Sts2.Core.Modding.AssemblyInfo.Init();
            ModelDb.Init();
            MegaCrit.Sts2.Core.Multiplayer.Serialization.ModelIdSerializationCache.Init();
            ModelDb.InitIds();
            Console.WriteLine("Models OK"); CompareRules(); Relics(); SoloWithVotes(); Stress(); Matching(); Faults(); CardsAndReroll(); UiHelpersTest();
            var a = NewPlayer<Ironclad>(1); var b = NewPlayer<Silent>(2);
            var m = RunState.CreateForTest([a, b], seed: "DEMO"); m.AppendToMapPointHistory(MapPointType.Monster, RoomType.Monster, null);
            ReverseRelicTest<FrozenEgg>();
            ReverseRelicTest<ToxicEgg>();
            ReverseRelicTest<MoltenEgg>();
            ReverseRelicTest<LavaLamp>();
            ReverseRelicTest<LavaLamp>(giveDamagedOrDuplicateToB: true);
            ReverseRelicTest<SilverCrucible>();
            ReverseRelicTest<FresnelLens>();
            ReverseRelicTest<Glitter>();
            ReverseRelicTest<SilkenTress>();
            ReverseRelicTest<WingCharm>();
            ReverseRelicTest<WingCharm>(giveDamagedOrDuplicateToB: true);
            RelicEdgeCases();
            GeneratedTest<FrozenEgg>(); GeneratedTest<ToxicEgg>(); GeneratedTest<MoltenEgg>();
            GeneratedTest<LavaLamp>(); GeneratedTest<SilverCrucible>();
            GeneratedTest<FresnelLens>(); GeneratedTest<Glitter>(); GeneratedTest<SilkenTress>();
            var cp = CardDraftPool.Build([Generated(a), Generated(b)], [0, 1], m, new Dictionary<int, CharacterModel>(), null);
            // 只替换网络发送端，执行原始 RunClient、Receive、RefreshOverlay 和编码器。没有实际网络。
            var service = Empty<NetClientGameService>();
            service.Initialize(new LocalPeer(service), default);
            SetProp(service, "IsConnected", true);
            SetProp(RunManager.Instance, "State", m);
            SetProp(RunManager.Instance, "NetService", service);
            var room = Empty<CombatRoom>();
            m.PushRoom(room);
            var cfg = new RuntimeConfigSnapshot(true, true, true, true, LoserBehavior.RePick, 0);

            Handshake(m, service, room, cfg, cp, a, b);
            SidecarProtocol.Captured.Clear();
            using var flow = new RewardDraftFlow(room, m, service, null, cfg, 0, DraftKind.Card);
            Field(flow, "_localSeat", 1); Field(flow, "_fingerprint", Finger(cp));
            Field(flow, "_players", new Dictionary<int, DraftParticipant> { { 0, new(0, 1, a, "A") }, { 1, new(1, 2, b, "B") } });
            Field(flow, "_pools", new DraftItem[][] { cp[0].Items });
            Field(flow, "_cardPools", cp);
            Field(flow, "_cardClasses", new Dictionary<int, CardPoolModel> { { 0, a.Character.CardPool }, { 1, b.Character.CardPool } });
            var loc = DraftRoom.From(m.RunLocation);
            void Receive(IRewardMessage msg, int phase = 0) => flow.Receive(1, new Packet(loc, DraftKind.Card, phase, phase, msg));
            Receive(new ConfigSync(cfg, true), -1);
            Receive(new RoundOpen([0, 1], Enumerable.Range(0, cp[0].Items.Length).ToArray()));
            var task = (Task)Call(flow, "RunClient")!;
            Console.WriteLine($"no overlay: client task={task.Status}, sent={string.Join(" | ", SidecarProtocol.Captured.Select(x => x.Message))}");
            flow.Dispose();
            try { task.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            Check(SidecarProtocol.Captured.Any(x => x.Message is CancelRequest) && !SidecarProtocol.Captured.Any(x => x.Message is Ready or Vote), "client skip");
            SidecarProtocol.Captured.Clear();
            using var lost = new RewardDraftFlow(room, m, service, null, cfg, 0, DraftKind.Card);
            Field(lost, "_localSeat", 1);
            Field(lost, "_players", new Dictionary<int, DraftParticipant> { { 0, new(0, 1, a, "A") }, { 1, new(1, 2, b, "B") } });
            Field(lost, "_pools", new DraftItem[][] { cp[0].Items });
            Field(lost, "_cardPools", cp);
            Field(lost, "_fingerprint", Finger(cp));
            Field(lost, "_open", new RoundOpen([0, 1], Enumerable.Range(0, cp[0].Items.Length).ToArray()));
            Field(lost, "_slot", 0); Field(lost, "_round", 0);
            Field(lost, "_collecting", true); Field(lost, "_localVoteRevision", 1u);
            Field(lost, "_clientVotes", new Dictionary<int, int> { { 1, 0 } });
            Call(lost, "RefreshOverlay", cfg);
            Check(SidecarProtocol.Captured.Any(p => p.Message is CancelRequest) && !SidecarProtocol.Captured.Any(p => p.Message is Vote), "revised vote");
            Console.WriteLine("Overlay lost after confirmation: no replacement vote, requested coordinated fallback.");
            SidecarProtocol.Captured.Clear();
            if (Environment.GetEnvironmentVariable("CHECK_WAIT") == "1")
            {
                var timed = cfg with { PickTimeoutSeconds = 15 };
                using var wait = new RewardDraftFlow(room, m, service, null, timed, 0, DraftKind.Card);
                Field(wait, "_fingerprint", Finger(cp)); Field(wait, "_pools", new DraftItem[][] { cp[0].Items });
                wait.Receive(1, new Packet(loc, DraftKind.Card, -1, -1, new ConfigSync(timed, true)));
                var pending = (Task)Call(wait, "RunClient")!;
                SidecarProtocol.RouteAvailable = false;
                Thread.Sleep(27000);
                Check(pending.IsCompletedSuccessfully, "client stuck before prepare");
                Console.WriteLine($"route lost after config, netConnected={service.IsConnected} at 27s: completed={pending.IsCompleted}, hello attempts={SidecarProtocol.Captured.Count(x => x.Message is Hello)}");
                wait.Dispose();
                try { pending.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
            }
        }
        catch (Exception e) { Console.WriteLine(e); Environment.ExitCode = 1; }
    }
}
