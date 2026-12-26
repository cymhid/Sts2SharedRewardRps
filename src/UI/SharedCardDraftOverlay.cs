using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using SharedRewardRps.Config;
using SharedRewardRps.Net;
using SharedRewardRps.Patches;

namespace SharedRewardRps.UI;

internal sealed partial class SharedCardDraftOverlay : SharedDraftOverlay
{
    private static readonly Vector2 CompactCellSize = new(204, 266);
    private static readonly Vector2 LargeCellSize = new(292, 372);
    private const float CompactCardScale = 0.64f;
    private const float LargeCardScale = 0.92f;
    private const float CompactVoteOffsetY = 106f;
    private const float LargeVoteOffsetY = 152f;

    private readonly CardPoolLayout _layout;
    private readonly List<CardModel> _previewCards = [];
    private bool _inspectOpenedByOverlay;

    internal SharedCardDraftOverlay(IReadOnlyDictionary<int, DraftParticipant> players, Action<int> vote, Func<bool> isCurrent)
        : this(players, vote, isCurrent, ModSettingsRegistration.Local.CardPoolLayout)
    {
    }

    private SharedCardDraftOverlay(IReadOnlyDictionary<int, DraftParticipant> players, Action<int> vote, Func<bool> isCurrent,
        CardPoolLayout layout)
        : base(players, vote, isCurrent, "CHOOSE_CARD_HEADER", 5, 2,
            layout == CardPoolLayout.OnePerRow ? LargeCellSize : CompactCellSize, 32,
            maxGroupsPerRow: layout == CardPoolLayout.OnePerRow ? 1 : 0,
            groupCardGap: layout == CardPoolLayout.OnePerRow ? 14f : 8f)
    {
        _layout = layout;
        Name = "SharedCardDraft";
    }

    protected override bool IsInspectScreenActive
    {
        get
        {
            if (IsInspectActive(NGame.Instance?.GetInspectCardScreen()))
                return true;
            _inspectOpenedByOverlay = false;
            return false;
        }
    }

    protected override void CloseInspectIfOwned()
    {
        if (!_inspectOpenedByOverlay)
            return;
        _inspectOpenedByOverlay = false;
        if (NCapstoneContainer.Instance?.InUse == true)
            return;
        var screen = NGame.Instance?.GetInspectCardScreen();
        if (IsInspectActive(screen))
            screen!.Close();
    }

    internal void SetPool(IReadOnlyList<CardDraftItem> items, Player localPlayer, CardDraftSource? localSource,
        CardRewardAlternative[] alternatives)
    {
        ClearPool();
        _previewCards.Clear();

        var ownerCounts = new Dictionary<int, int>();
        var ownerOrder = new List<int>();
        foreach (var item in items)
        {
            if (ownerCounts.TryGetValue(item.OwnerSeat, out int count))
                ownerCounts[item.OwnerSeat] = count + 1;
            else
            {
                ownerCounts[item.OwnerSeat] = 1;
                ownerOrder.Add(item.OwnerSeat);
            }
        }

        try
        {
            var groupFlows = new Dictionary<int, HFlowContainer>(ownerOrder.Count);
            foreach (int ownerSeat in ownerOrder)
            {
                bool isLocal = Players.TryGetValue(ownerSeat, out var participant)
                    && participant.NetId == localPlayer.NetId;
                groupFlows[ownerSeat] = AddPlayerGroup(ownerSeat, isLocal, ownerCounts[ownerSeat]);
            }

            for (int i = 0; i < items.Count; i++)
            {
                int index = i;
                var item = items[i];
                var actor = CreateActor();
                actor.MouseFilter = MouseFilterEnum.Ignore;
                actor.FocusMode = FocusModeEnum.None;
                actor.GetNode<Control>("MultiplayerVoteContainer").Hide();

                var previewModel = item.PreviewFor(localPlayer, localSource);
                var card = NCard.Create(previewModel) ?? throw new InvalidOperationException("Native card scene unavailable.");
                var holder = NGridCardHolder.Create(card);
                if (holder is null)
                {
                    actor.QueueFree();
                    card.QueueFreeSafely();
                    throw new InvalidOperationException("Native card holder unavailable.");
                }

                bool tileClickable = false;
                bool rightPressed = false;
                bool released = false;
                bool readyHooked = false;
                var defaultFocusMode = holder.FocusMode;
                NClickableControl? attachedHitbox = null;

                NCardHolder.PressedEventHandler onPressed = _ => Vote(index);
                NCardHolder.AltPressedEventHandler onAltPressed = _ => InspectCard(index);
                Control.GuiInputEventHandler onGuiInput = input =>
                {
                    if (!tileClickable && IsVoting && IsPresentationCurrent && input.IsActionPressed(MegaInput.confirm))
                    {
                        holder.AcceptEvent();
                        Callable.From(() => InspectCard(index)).CallDeferred();
                    }
                };
                Action onHitboxMouseExited = () => rightPressed = false;
                NClickableControl.MousePressedEventHandler onHitboxMousePressed = inputEvent =>
                {
                    if (!tileClickable && IsVoting && IsPresentationCurrent
                        && inputEvent is InputEventMouseButton { ButtonIndex: MouseButton.Right })
                    {
                        rightPressed = true;
                        SfxCmd.Play("event:/sfx/ui/clicks/ui_click");
                    }
                };
                NClickableControl.MouseReleasedEventHandler onHitboxMouseReleased = inputEvent =>
                {
                    if (!rightPressed || inputEvent is not InputEventMouseButton { ButtonIndex: MouseButton.Right })
                        return;
                    rightPressed = false;
                    if (!tileClickable && IsVoting && IsPresentationCurrent
                        && attachedHitbox is { } hitbox && IsInstanceValid(hitbox)
                        && new Rect2(Vector2.Zero, hitbox.Size).HasPoint(hitbox.GetLocalMousePosition()))
                        InspectCard(index);
                };
                void AttachHitbox()
                {
                    if (released || attachedHitbox is not null || !IsInstanceValid(holder)
                        || holder.Hitbox is not { } hitbox || !IsInstanceValid(hitbox))
                        return;
                    attachedHitbox = hitbox;
                    hitbox.MouseExited += onHitboxMouseExited;
                    hitbox.MousePressed += onHitboxMousePressed;
                    hitbox.MouseReleased += onHitboxMouseReleased;
                }
                void ReleaseHolder()
                {
                    if (released)
                        return;
                    released = true;
                    if (!IsInstanceValid(holder))
                        return;

                    holder.Pressed -= onPressed;
                    holder.AltPressed -= onAltPressed;
                    holder.GuiInput -= onGuiInput;
                    if (readyHooked)
                    {
                        readyHooked = false;
                        holder.Ready -= AttachHitbox;
                    }
                    if (attachedHitbox is not null && IsInstanceValid(attachedHitbox))
                    {
                        attachedHitbox.MouseExited -= onHitboxMouseExited;
                        attachedHitbox.MousePressed -= onHitboxMousePressed;
                        attachedHitbox.MouseReleased -= onHitboxMouseReleased;
                    }
                    attachedHitbox = null;
                    // NGridCardHolder.OnReturnedFromPool() does not reset FocusMode; restore it before returning to the pool.
                    holder.FocusMode = defaultFocusMode;
                    NHoverTipSet.Remove(holder);

                    if (holder.GetParent() is { } parent && IsInstanceValid(parent))
                        parent.RemoveChild(holder);
                    // If holder never entered the tree, _ExitTree() did not run to return its CardNode.
                    if (holder.CardNode is { } strayCard && IsInstanceValid(strayCard))
                    {
                        holder.Clear();
                        strayCard.QueueFreeSafely();
                    }
                    holder.QueueFreeSafely();
                }

                try
                {
                    _previewCards.Add(previewModel);

                    float cardScale = _layout == CardPoolLayout.OnePerRow ? LargeCardScale : CompactCardScale;
                    var pivot = new Control
                    {
                        Position = actor.Size * 0.5f, Scale = Vector2.One * cardScale, MouseFilter = MouseFilterEnum.Ignore
                    };
                    actor.AddChild(pivot);
                    holder.SetClickable(false);
                    holder.FocusMode = FocusModeEnum.None;
                    holder.Pressed += onPressed;
                    holder.AltPressed += onAltPressed;
                    holder.GuiInput += onGuiInput;

                    if (holder.IsNodeReady())
                        AttachHitbox();
                    else
                    {
                        readyHooked = true;
                        holder.Ready += AttachHitbox;
                    }

                    pivot.AddChild(holder);

                    float voteOffsetY = _layout == CardPoolLayout.OnePerRow ? LargeVoteOffsetY : CompactVoteOffsetY;
                    var votePos = new Vector2(
                        (actor.Size.X - DraftVoteBadges.DefaultWidth) * 0.5f,
                        actor.Size.Y * 0.5f + voteOffsetY);
                    AddTile(index, actor, holder, votePos, selectable =>
                    {
                        tileClickable = selectable;
                        if (selectable)
                            rightPressed = false;
                        holder.SetClickable(selectable);
                        holder.FocusMode = selectable || IsVoting ? FocusModeEnum.All : FocusModeEnum.None;
                    }, () =>
                    {
                        if (!IsInstanceValid(card))
                            return;
                        card.KillRarityGlow();
                        card.GetNodeOrNull<CanvasItem>("CardContainer/CardSparkles")?.Hide();
                        // Never toggle CardHighlight.Visible: NCardHighlight uses shader width and OnReturnedFromPool does not reset Visible.
                        if (card.CardHighlight is { } highlight && highlight.IsNodeReady())
                            highlight.AnimHideInstantly();
                    }, ReleaseHolder, groupFlows[item.OwnerSeat]);
                    card.UpdateVisuals(PileType.None, CardPreviewMode.Normal);
                    card.ActivateRewardScreenGlow();
                }
                catch
                {
                    ReleaseHolder();
                    if (IsInstanceValid(actor) && actor.GetParent() is null && !actor.IsQueuedForDeletion())
                        actor.QueueFree();
                    throw;
                }
            }

            for (int i = 0; i < alternatives.Length; i++)
                AddAction(alternatives[i].Title.GetFormattedText(), alternatives[i].Hotkeys, DraftChoice.AlternativeVote(i));
        }
        catch
        {
            ClearPool();
            _previewCards.Clear();
            throw;
        }
    }

    private void InspectCard(int index)
    {
        if (!IsVoting || !IsPresentationCurrent || index < 0 || index >= _previewCards.Count)
            return;
        var screen = NGame.Instance?.GetInspectCardScreen();
        if (screen is null || !IsInstanceValid(screen))
            return;

        ClearTips();
        _inspectOpenedByOverlay = true;
        screen.Open(new List<CardModel>(_previewCards), index);
    }

    private static bool IsInspectActive(NInspectCardScreen? screen) =>
        screen is not null && IsInstanceValid(screen) && screen.Visible && screen.MouseFilter == MouseFilterEnum.Stop;
}
