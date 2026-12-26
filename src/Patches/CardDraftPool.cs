using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Rewards;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using SharedRewardRps.Compat;
using SharedRewardRps.Net;

namespace SharedRewardRps.Patches;

internal enum RelicEnchantmentKind : byte
{
    None,
    Glitter,
    SilkenTress,
    FresnelLens,
    WingCharm
}

internal sealed record CardDraftItem(
    int OwnerSeat,
    CardModel Card,
    bool UpgradedByOwnerRelic = false,
    RelicEnchantmentKind EnchantedByOwnerRelic = RelicEnchantmentKind.None) : DraftItem(OwnerSeat)
{
    internal bool GlamFromGlitter => EnchantedByOwnerRelic == RelicEnchantmentKind.Glitter;

    internal CardModel PreviewFor(Player player, CardDraftSource? recipientSource = null)
    {
        bool isOriginalOwner = IsOriginalOwner(player, recipientSource);
        if (isOriginalOwner && ReferenceEquals(Card.Owner, player)
            && !NeedsAdjustment(Card, player, recipientSource, isOriginalOwner))
            return Card;

        // This copy owns its upgrades and enchantment outside the run and its serialized pool.
        var preview = CardModel.FromSerializable(Card.ToSerializable());
        preview.Owner = player;
        AdjustCard(preview, player, recipientSource, isOriginalOwner, applyDeckAddRelics: true);
        return preview;
    }

    internal void ApplyForCommit(CardModel card, Player winner, CardDraftSource? recipientSource = null)
    {
        bool isOriginalOwner = IsOriginalOwner(winner, recipientSource);
        AdjustCard(card, winner, recipientSource, isOriginalOwner, applyDeckAddRelics: false);
    }

    private bool IsOriginalOwner(Player recipient, CardDraftSource? recipientSource) =>
        recipientSource is { } source ? source.Seat == OwnerSeat : ReferenceEquals(Card.Owner, recipient);

    private bool NeedsAdjustment(CardModel card, Player recipient, CardDraftSource? recipientSource, bool isOriginalOwner)
    {
        bool keepOwnerWingCharm = KeepOwnerWingCharm(recipient, isOriginalOwner);
        if (EnchantedByOwnerRelic != RelicEnchantmentKind.None && !keepOwnerWingCharm
            && MatchesEnchantmentKind(card.Enchantment, EnchantedByOwnerRelic))
            return true;

        bool recipientUpgrades = RecipientShouldUpgrade(card, recipient, recipientSource);
        if (UpgradedByOwnerRelic && card.CurrentUpgradeLevel > 0 && !recipientUpgrades)
            return true;
        if (card.IsUpgradable && recipientUpgrades)
            return true;

        return RecipientCanEnchant(card, recipient, recipientSource);
    }

    private void AdjustCard(CardModel card, Player recipient, CardDraftSource? recipientSource,
        bool isOriginalOwner, bool applyDeckAddRelics)
    {
        bool keepOwnerWingCharm = KeepOwnerWingCharm(recipient, isOriginalOwner);

        // 1. Strip owner-relic enchantment first unless keeping the owner's own WingCharm Swift.
        if (EnchantedByOwnerRelic != RelicEnchantmentKind.None && !keepOwnerWingCharm
            && MatchesEnchantmentKind(card.Enchantment, EnchantedByOwnerRelic))
            card.ClearEnchantmentInternal();

        // 2. Strip owner-relic upgrade if the recipient does not qualify for an upgrade relic on this card.
        bool recipientUpgrades = RecipientShouldUpgrade(card, recipient, recipientSource);
        if (UpgradedByOwnerRelic && card.CurrentUpgradeLevel > 0 && !recipientUpgrades)
            card.DowngradeInternal();

        // 3. Apply the recipient's active upgrade and enchantment relics in acquisition order.
        //    At commit, Egg upgrades defer to CardPileCmd.Add's TryModifyCardBeingAddedToDeck hook
        //    so custom multi-upgrade cards never upgrade twice; enchantments are non-stackable in
        //    vanilla and applying them here preserves exact recipient relic order before deck add.
        bool recipientHasMatchingEgg = HasMatchingEgg(card, recipient);
        foreach (var relic in recipient.Relics.Where(r => !r.IsMelted))
        {
            if (card.IsUpgradable)
            {
                bool eggMatches = IsMatchingEgg(relic, card);
                bool rewardOnlyUpgrade = IsActiveRewardOnlyUpgradeRelic(relic, recipient, recipientSource);
                if ((applyDeckAddRelics && eggMatches)
                    || (rewardOnlyUpgrade && (applyDeckAddRelics || !recipientHasMatchingEgg)))
                    CardCmd.Upgrade(card, CardPreviewStyle.None);
            }

            if (relic is FresnelLens lens && ModelDb.Enchantment<Nimble>().CanEnchant(card))
                CardCmd.Enchant<Nimble>(card, lens.DynamicVars["NimbleAmount"].BaseValue);
            else if ((relic is Glitter || (relic is SilkenTress && recipientSource?.SilkenTressActive == true))
                && ModelDb.Enchantment<Glam>().CanEnchant(card))
                CardCmd.Enchant<Glam>(card, 1m);
        }
    }

    private bool KeepOwnerWingCharm(Player recipient, bool isOriginalOwner) =>
        EnchantedByOwnerRelic == RelicEnchantmentKind.WingCharm
        && isOriginalOwner
        && recipient.Relics.Any(r => r is WingCharm && !r.IsMelted);

    private static bool MatchesEnchantmentKind(EnchantmentModel? enchantment, RelicEnchantmentKind kind) => kind switch
    {
        RelicEnchantmentKind.Glitter or RelicEnchantmentKind.SilkenTress => enchantment is Glam,
        RelicEnchantmentKind.FresnelLens => enchantment is Nimble,
        RelicEnchantmentKind.WingCharm => enchantment is Swift,
        _ => false
    };

    private static bool IsMatchingEgg(RelicModel relic, CardModel card) => (relic, card.Type) is
        (FrozenEgg, CardType.Power) or (ToxicEgg, CardType.Skill) or (MoltenEgg, CardType.Attack);

    private static bool HasMatchingEgg(CardModel card, Player recipient) =>
        recipient.Relics.Any(r => !r.IsMelted && IsMatchingEgg(r, card));

    private static bool IsActiveRewardOnlyUpgradeRelic(RelicModel relic, Player recipient, CardDraftSource? recipientSource) =>
        (relic is LavaLamp { TookDamageThisCombat: false } && recipient.RunState.CurrentRoom is CombatRoom)
        || (relic is SilverCrucible && recipientSource?.SilverCrucibleActive == true);

    private static bool RecipientShouldUpgrade(CardModel card, Player recipient, CardDraftSource? recipientSource) =>
        recipient.Relics.Any(r => !r.IsMelted
            && (IsMatchingEgg(r, card) || IsActiveRewardOnlyUpgradeRelic(r, recipient, recipientSource)));

    private static bool RecipientCanEnchant(CardModel card, Player recipient, CardDraftSource? recipientSource) =>
        recipient.Relics.Any(r => !r.IsMelted && (
            (r is FresnelLens && ModelDb.Enchantment<Nimble>().CanEnchant(card))
            || ((r is Glitter || (r is SilkenTress && recipientSource?.SilkenTressActive == true))
                && ModelDb.Enchantment<Glam>().CanEnchant(card))));

    internal static bool IsUpgradeRelic(RelicModel relic) =>
        relic is FrozenEgg or MoltenEgg or ToxicEgg or LavaLamp or SilverCrucible;

    internal static RelicEnchantmentKind ResolveOwnerEnchantment(CardCreationResult result, Player owner)
    {
        if (result.Card.Enchantment is null || result.originalCard.Enchantment is not null)
            return RelicEnchantmentKind.None;

        foreach (var relic in result.ModifyingRelics)
        {
            if (relic.Owner != owner)
                continue;
            if (relic is Glitter && result.Card.Enchantment is Glam)
                return RelicEnchantmentKind.Glitter;
            if (relic is SilkenTress && result.Card.Enchantment is Glam)
                return RelicEnchantmentKind.SilkenTress;
            if (relic is FresnelLens && result.Card.Enchantment is Nimble)
                return RelicEnchantmentKind.FresnelLens;
            if (relic is WingCharm && result.Card.Enchantment is Swift)
                return RelicEnchantmentKind.WingCharm;
        }
        return RelicEnchantmentKind.None;
    }
}

internal sealed record CardDraftSource(int Seat, RewardsSet Set, CardReward Reward, CardModel[] Cards,
    CardRewardAlternative[] Alternatives, bool SilverCrucibleActive = false, bool SilkenTressActive = false);

internal sealed record CardDraftPool(CardDraftSource[] Sources, CardDraftItem[] Items)
{
    internal CardDraftSource? SourceFor(int seat) =>
        Sources.FirstOrDefault(source => source.Seat == seat);
    internal bool IsIntact(RunState run) => run.CurrentMapPointHistoryEntry is not null && Sources.All(source =>
        !source.Reward.SuccessfullySelected && source.Reward.ParentRewardSet is null
        && source.Set.Rewards.Contains(source.Reward) && source.Reward.Player == source.Set.Player
        && Sts2ApiCompat.CardResults(source.Reward).Select(result => result.Card)
            .SequenceEqual(source.Cards, ReferenceEqualityComparer.Instance)
        && source.Cards.All(c => c.Owner == source.Set.Player && c.Pile is null
            && !c.HasBeenRemovedFromState && run.ContainsCard(c)));

    internal CardRewardAlternative[] Alternatives(int seat) =>
        Sources.FirstOrDefault(source => source.Seat == seat)?.Alternatives ?? [];

    internal static CardDraftPool[] Build(RewardsSet[] living, int[] seats, RunState run,
        IReadOnlyDictionary<int, CharacterModel> debugCharacters, Rng? debugRng)
    {
        var rewards = living.Select(set => set.Rewards.OfType<CardReward>().ToArray()).ToArray();
        int common = rewards.Min(list => list.Length);
        if (common > SidecarMessages.MaxSlots)
            return [];

        var pools = new List<CardDraftPool>(common);
        // Only distinct, unbound card instances are safe to transfer as independent prizes.
        var seen = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        for (int slot = 0; slot < common; slot++)
        {
            var sources = new List<CardDraftSource>(living.Length);
            var items = new List<CardDraftItem>();
            for (int i = 0; i < living.Length; i++)
            {
                var reward = rewards[i][slot];
                var results = Sts2ApiCompat.CardResults(reward).ToArray();
                var cards = results.Select(result => result.Card).ToArray();
                if (cards.Length == 0 || reward.Player != living[i].Player || reward.ParentRewardSet is not null || !reward.CanSkip
                    || cards.Any(card => !card.IsMutable || card.Owner != reward.Player || card.Pile is not null
                        || card.HasBeenRemovedFromState || !run.ContainsCard(card))
                    || Hook.ShouldAllowSelectingMoreCardRewards(run, reward.Player, reward))
                    break;

                var options = CardRewardAlternative.Generate(reward)
                    .Where(option => !string.Equals(option.OptionId, "Skip", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (options.Any(option => !IsReroll(option) && option.AfterSelected !=
                    PostAlternateCardRewardAction.EndSelectionAndCompleteReward))
                    break;

                bool silverCrucibleActive = results.Any(r => r.ModifyingRelics.Any(relic =>
                        relic is SilverCrucible && relic.Owner == reward.Player && !relic.IsMelted))
                    || reward.Player.Relics.Any(relic => relic is SilverCrucible crucible && !crucible.IsMelted
                        && crucible.TimesUsed > 0 && crucible.TimesUsed < crucible.DynamicVars.Cards.IntValue);
                bool silkenTressActive = results.Any(r => r.ModifyingRelics.Any(relic =>
                    relic is SilkenTress && relic.Owner == reward.Player && !relic.IsMelted));

                sources.Add(new(seats[i], living[i], reward, cards, options, silverCrucibleActive, silkenTressActive));
                items.AddRange(results.Select(result => new CardDraftItem(
                    seats[i],
                    result.Card,
                    UpgradedByOwnerRelic: result.Card.CurrentUpgradeLevel > result.originalCard.CurrentUpgradeLevel
                        && result.ModifyingRelics.Any(relic =>
                            relic.Owner == reward.Player && CardDraftItem.IsUpgradeRelic(relic)),
                    EnchantedByOwnerRelic: CardDraftItem.ResolveOwnerEnchantment(result, reward.Player))));
            }

            if (sources.Count != living.Length)
                continue;

            if (debugRng is not null)
            {
                foreach (var (seat, character) in debugCharacters.OrderBy(pair => pair.Key))
                {
                    foreach (var card in DebugCards(character, living[0].Player, debugRng))
                        items.Add(new(seat, card));
                }
            }

            if (items.Count > SidecarMessages.MaxItems || items.Any(item => !seen.Add(item.Card)))
                return [];

            pools.Add(new(sources.ToArray(), items.ToArray()));
        }
        return pools.ToArray();
    }

    internal static bool IsReroll(CardRewardAlternative? option) =>
        option is { OptionId: "REROLL", AfterSelected: PostAlternateCardRewardAction.DoNothing };

    internal static CharacterModel[] DebugCharacters(CharacterModel local, int count) => ModelDb.AllCharacters
        .Where(character => character.IsPlayable && character.CardPool.Id != local.CardPool.Id)
        .DistinctBy(character => character.CardPool.Id)
        .Take(count).ToArray();

    internal static IEnumerable<CardModel> DebugCards(CharacterModel character, Player avatar, Rng rng)
    {
        var choices = character.CardPool.AllCards.Where(card =>
                card.IsAllowedInRun(avatar.RunState)
                && card.Rarity is CardRarity.Common or CardRarity.Uncommon or CardRarity.Rare)
            .OrderBy(card => card.Id.Entry, StringComparer.Ordinal).ToList();
        for (int i = 0; i < 3 && choices.Count > 0; i++)
        {
            int index = rng.NextInt(choices.Count);
            var card = choices[index].ToMutable();
            choices.RemoveAt(index);
            // Only a preview model until a real player wins it. Keep it out of the run's card scope.
            card.Owner = avatar;
            yield return card;
        }
    }

    internal static bool Eligible(int seat, CardDraftItem item, CardPoolModel characterPool, bool allowCrossClass) =>
        allowCrossClass || item.OwnerSeat == seat || item.Card.Pool.IsColorless
        || item.Card.Pool.Id == characterPool.Id || characterPool.AllCardIds.Contains(item.Card.Id);

    internal void WriteFingerprint(BinaryWriter writer)
    {
        writer.Write(Items.Length);
        foreach (var item in Items)
        {
            writer.Write(item.OwnerSeat);
            writer.Write(item.Card.Pool.Id.ToString());
            writer.Write(item.UpgradedByOwnerRelic);
            writer.Write((byte)item.EnchantedByOwnerRelic);
            var packet = new PacketWriter();
            item.Card.ToSerializable().Serialize(packet);
            writer.Write(packet.BitPosition);
            writer.Write(packet.Buffer, 0, (packet.BitPosition + 7) / 8);
        }
        foreach (var source in Sources)
        {
            writer.Write(source.Seat);
            writer.Write(source.Reward.Player.NetId);
            writer.Write(source.Reward.Player.Character.CardPool.Id.ToString());
            writer.Write(source.SilverCrucibleActive);
            writer.Write(source.SilkenTressActive);
            writer.Write(source.Alternatives.Length);
            foreach (var option in source.Alternatives)
            {
                writer.Write(option.OptionId);
                writer.Write((byte)option.AfterSelected);
            }
        }
    }
}
