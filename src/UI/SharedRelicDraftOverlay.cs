using Godot;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Nodes.Vfx.Cards;
using SharedRewardRps.Net;
using SharedRewardRps.Patches;

namespace SharedRewardRps.UI;

internal sealed partial class SharedRelicDraftOverlay : SharedDraftOverlay
{
    private NHoverTipSet? _activeTip;
    private NTreasureRoomRelicHolder? _tipOwner;

    internal SharedRelicDraftOverlay(IReadOnlyDictionary<int, DraftParticipant> players, Action<int> vote, Func<bool> isCurrent)
        : base(players, vote, isCurrent, "CHOOSE_SHARED_RELIC_HEADER", 6, 1, new Vector2(174, 204), 28)
    {
        Name = "SharedRelicDraft";
    }

    internal void SetPool(IReadOnlyList<RelicDraftItem> items)
    {
        ClearPool();
        for (int i = 0; i < items.Count; i++)
        {
            int index = i;
            var reward = items[i].Reward;
            var model = reward.Relic!;
            var holder = CreateActor();
            holder.GetNode<Control>("MultiplayerVoteContainer").Hide();

            // Initialize the visual slot directly. The native Initialize method binds treasure-room votes.
            var relic = NRelic.CreateNonNull(model, NRelic.IconSize.Large);
            relic.Position = holder.PivotOffset;
            relic.Scale = Vector2.One * 2f;
            relic.MouseFilter = MouseFilterEnum.Ignore;
            relic.FocusMode = FocusModeEnum.None;
            holder.Set(NTreasureRoomRelicHolder.PropertyName.Relic, relic);
            holder.AddChild(relic);
            holder.MoveChild(relic, 0);
            GpuParticles2D? glow = null;
            relic.Ready += () =>
            {
                relic.Icon.MouseFilter = MouseFilterEnum.Ignore;
                relic.Outline.MouseFilter = MouseFilterEnum.Ignore;
                glow = model.Rarity switch
                {
                    RelicRarity.Uncommon => NCardUncommonGlow.Create(),
                    RelicRarity.Rare => NRelicRareGlow.Create(),
                    _ => null
                };
                if (glow is null)
                    return;
                relic.AddChild(glow);
                glow.Scale = Vector2.One * 0.3f;
                glow.ShowBehindParent = true;
                glow.Position = relic.Size * 0.5f;
            };
            holder.Released += _ => Vote(index);
            holder.Focused += _ => Callable.From(() => DockTip(holder)).CallDeferred();
            holder.MouseEntered += () =>
            {
                if (!holder.IsEnabled)
                {
                    NHoverTipSet.CreateAndShow(holder, model.HoverTips)?.SetAlignmentForRelic(relic);
                    DockTip(holder);
                }
            };
            holder.MouseExited += () =>
            {
                if (!holder.IsEnabled)
                    NHoverTipSet.Remove(holder);
            };
            AddTile(index, holder, holder, new Vector2(-4, 140), selectable =>
            {
                if (selectable)
                    holder.Enable();
                else
                    holder.Disable();
            }, () =>
            {
                if (IsInstanceValid(glow))
                {
                    glow!.Emitting = false;
                    glow.Hide();
                }
            });

            reward.MarkContentAsSeen();
        }
    }

    protected override void UpdatePresentation()
    {
        base.UpdatePresentation();
        UpdateTipPosition();
    }

    private void UpdateTipPosition()
    {
        if (!IsPresentationCurrent || !IsInstanceValid(_activeTip) || _activeTip!.IsQueuedForDeletion()
            || !IsInstanceValid(_tipOwner) || !_tipOwner!.IsVisibleInTree())
            return;

        var icon = _tipOwner.Relic.Icon;
        if (IsInstanceValid(icon))
            PlaceBelow(_activeTip, icon.GetGlobalRect());
    }

    private void DockTip(NTreasureRoomRelicHolder holder)
    {
        var game = NGame.Instance;
        if (!IsPresentationCurrent || !IsInstanceValid(holder) || holder.IsQueuedForDeletion()
            || !holder.IsVisibleInTree() || !IsInstanceValid(game)
            || !IsInstanceValid(game!.HoverTipsContainer))
            return;

        // The native holder creates and lays out the tip after emitting Focused.
        _activeTip = game.HoverTipsContainer!.GetChildren().OfType<NHoverTipSet>()
            .LastOrDefault(tip => !tip.IsQueuedForDeletion()
                && tip.Get(NHoverTipSet.PropertyName._owner).AsGodotObject() == holder);
        _tipOwner = holder;
        UpdateTipPosition();
    }

    private void PlaceBelow(NHoverTipSet tip, Rect2 icon)
    {
        var text = tip.GetNodeOrNull<Control>("textHoverTipContainer");
        var cards = tip.GetNodeOrNull<Control>("cardHoverTipContainer");
        if (text is null || cards is null)
            return;

        const float margin = 10;
        bool hasText = text.GetChildCount() > 0;
        bool hasCards = cards.GetChildCount() > 0;
        float width = Mathf.Max(hasText ? text.Size.X : 0, hasCards ? cards.Size.X : 0);
        float cardTop = hasText ? text.Size.Y + (hasCards ? margin : 0) : 0;
        float height = cardTop + (hasCards ? cards.Size.Y : 0);
        if (width <= 0 || height <= 0)
            return;

        var screen = GetViewportRect().Grow(-margin);
        float y = Mathf.Clamp(icon.End.Y + margin, screen.Position.Y, screen.End.Y - 1);
        float scale = Mathf.Min(1, Mathf.Min(screen.Size.X / width, (screen.End.Y - y) / height));
        float left = Mathf.Clamp(icon.GetCenter().X - width * scale * 0.5f,
            screen.Position.X, screen.End.X - width * scale);
        tip.Scale = Vector2.One * scale;
        tip.GlobalPosition = new Vector2(left, y);
        text.Position = new Vector2((width - text.Size.X) * 0.5f, 0);
        cards.Position = new Vector2((width - cards.Size.X) * 0.5f, cardTop);
    }
}
