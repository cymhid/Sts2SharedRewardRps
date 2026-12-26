using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;
using SharedRewardRps.Net;

namespace SharedRewardRps.UI;

internal sealed class DraftHands(Control layer, IReadOnlyDictionary<int, DraftParticipant> players)
{
    private const int Directions = 4;
    private const int PointingLayer = 2;

    private readonly Dictionary<int, NHandImage> _hands = new();
    private int[] _active = [];
    private ScreenStateTracker? _tracker;
    private NRun? _trackerRun;
    private bool _cursorHidden;

    internal NHandImage this[int seat] => _hands[seat];

    internal void BeginRound(int[] active) => _active = active;

    internal void Start()
    {
        if (_tracker is null && GodotObject.IsInstanceValid(NGame.Instance)
            && NRun.Instance is { } run && GodotObject.IsInstanceValid(run) && !run.IsQueuedForDeletion()
            && !RunManager.Instance.IsCleaningUp && RunManager.Instance.InputSynchronizer is not null)
        {
            _trackerRun = run;
            _tracker = run.ScreenStateTracker;
            _tracker?.SetIsInSharedRelicPickingScreen(true);
        }
        layer.Show();
    }

    internal void Update(int? localSeat, IReadOnlyDictionary<int, int> votes, Func<int, Control> choice)
    {
        var sync = RunManager.Instance.IsSingleplayerOrFakeMultiplayer ? null : RunManager.Instance.InputSynchronizer;
        bool localHand = false;
        foreach (int seat in _active)
        {
            var player = players[seat];
            if (seat == localSeat)
            {
                var hand = ShowHand(seat);
                var focus = layer.GetViewport().GuiGetFocusOwner();
                bool controller = NControllerManager.Instance?.IsUsingDirectionalNavigation == true;
                hand.SetPointingPosition(controller && focus is not null
                    ? focus.GetGlobalRect().GetCenter() + Vector2.Down.Rotated(hand.Rotation) * 100f
                    : layer.GetGlobalMousePosition());
                hand.SetIsDown(!controller && Input.IsMouseButtonPressed(MouseButton.Left));
                localHand = true;
            }
            else if (player.NetId is ulong id)
            {
                if (sync is not null && sync.GetScreenType(id) == NetScreenType.SharedRelicPicking)
                {
                    var hand = ShowHand(seat);
                    hand.SetPointingPosition(sync.GetControlSpaceFocusPosition(id, layer));
                    hand.SetIsDown(sync.GetMouseDown(id));
                }
                else
                    Withdraw(seat);
            }
            else if (votes.TryGetValue(seat, out int item) && item >= 0)
            {
                var hand = ShowHand(seat);
                hand.Modulate = new Color(0.65f, 0.65f, 0.65f, 0.65f);
                hand.SetPointingPosition(choice(item).GetGlobalRect().GetCenter());
            }
            else
                Withdraw(seat);
        }

        SetCursorHidden(localHand);
    }

    private NHandImage ShowHand(int seat)
    {
        var hand = GetHand(seat);
        if (!hand.IsShown)
            hand.AnimateIn();
        return hand;
    }

    private NHandImage GetHand(int seat)
    {
        if (!_hands.TryGetValue(seat, out var hand))
        {
            hand = NHandImage.Create(players[seat].Avatar, seat % Directions);
            hand.MouseFilter = Control.MouseFilterEnum.Ignore;
            hand.ZIndex = PointingLayer;
            layer.AddChild(hand);
            _hands.Add(seat, hand);
        }
        hand.Show();
        return hand;
    }

    private void Withdraw(int seat)
    {
        if (_hands.TryGetValue(seat, out var hand) && hand.IsShown)
            hand.AnimateAway();
    }

    internal void Freeze(int[] seats)
    {
        layer.Show();
        foreach (int seat in seats)
        {
            var hand = GetHand(seat);
            hand.SetIsDown(false);
            // The native _Process both pulls the hand off-screen while progress is zero
            // and resets the texture rotation every frozen frame, including during a throw.
            hand.SetProcess(false);
            hand.SetFrozenForRelicAwards(true);
            hand.Set(NHandImage.PropertyName._handAnimateInProgress, 1f);
            hand.GetNode<TextureRect>("TextureRect").Rotation = 0;
        }
    }

    internal void Spotlight(int[] seats, Vector2 center, int zIndex, Tween entrance)
    {
        if (!layer.IsVisibleInTree())
            throw new InvalidOperationException("The showdown hand layer is hidden.");

        Vector2 viewport = layer.GetViewportRect().Size;
        foreach (var direction in seats.GroupBy(seat => seat % Directions))
        {
            int count = direction.Count();
            int index = 0;
            foreach (int seat in direction)
            {
                var hand = _hands[seat];
                if (!hand.IsInsideTree() || !hand.IsVisibleInTree())
                    throw new InvalidOperationException($"The showdown hand for seat {seat} is unavailable.");
                hand.ZIndex = zIndex;
                hand.SetIsInFight(true);
                Vector2 outward = Vector2.Down.Rotated(hand.Rotation);
                Vector2 tangent = outward.Orthogonal();
                float fan = (index++ - (count - 1) * 0.5f) * Math.Min(58f, 180f / count);
                Vector2 offset = viewport * outward;
                Vector2 target = center + offset * 0.1667f + tangent * fan;
                hand.GlobalPosition = center + offset * 0.34f + tangent * fan;
                hand.Set(NHandImage.PropertyName._desiredPosition, target);
                entrance.TweenProperty(hand, "global_position", target, 0.25)
                    .SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.Out);
            }
        }
    }

    internal void WithdrawFromFight(int seat)
    {
        var hand = _hands[seat];
        hand.AnimateAway();
        hand.SetProcess(true);
    }

    internal void StopLiveInput()
    {
        var tracker = _tracker;
        var run = _trackerRun;
        _tracker = null;
        _trackerRun = null;
        try
        {
            if (tracker is not null && GodotObject.IsInstanceValid(run) && !run!.IsQueuedForDeletion()
                && !RunManager.Instance.IsCleaningUp && GodotObject.IsInstanceValid(NGame.Instance)
                && ReferenceEquals(run, NRun.Instance) && RunManager.Instance.InputSynchronizer is not null)
                tracker.SetIsInSharedRelicPickingScreen(false);
        }
        finally
        {
            SetCursorHidden(false, force: tracker is not null);
        }
    }

    internal void Stop()
    {
        try
        {
            StopLiveInput();
        }
        finally
        {
            if (GodotObject.IsInstanceValid(layer))
                layer.Hide();
        }
    }

    internal void Reset()
    {
        Stop();
        foreach (var hand in _hands.Values)
        {
            if (!GodotObject.IsInstanceValid(hand))
                continue;
            // Leaving the tree cancels the native loss shake before another fight creates hands.
            if (hand.GetParent() is { } parent)
                parent.RemoveChild(hand);
            hand.QueueFree();
        }
        _hands.Clear();
    }

    private void SetCursorHidden(bool hidden, bool force = false)
    {
        if (!force && _cursorHidden == hidden)
            return;
        _cursorHidden = hidden;
        if (GodotObject.IsInstanceValid(NGame.Instance) && GodotObject.IsInstanceValid(NGame.Instance!.CursorManager))
            NGame.Instance.CursorManager.SetCursorShown(!hidden);
    }
}
