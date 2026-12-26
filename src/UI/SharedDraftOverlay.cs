using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.TreasureRelicPicking;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Runs;
using SharedRewardRps.Net;
using SharedRewardRps.Config;
using STS2RitsuLib;

namespace SharedRewardRps.UI;

internal abstract partial class SharedDraftOverlay : Control, ISharedDraftOverlay
{
    private const int FightLayer = 5;
    private const int MaxWaitingChips = 4;
    private const float LayoutGap = 16f;
    private const float GroupGap = 20f;
    private const float DefaultGroupCardGap = 8f;
    private const float GroupPaddingX = 28f;
    private static readonly Color ClaimedColor = new(0.42f, 0.42f, 0.42f, 0.62f);
    private static readonly Color UnclaimedColor = new(0.72f, 0.72f, 0.72f, 0.85f);
    private static readonly Color WarningTimerColor = new("FFB84D");
    private static readonly Color UrgentTimerColor = new("FF6B6B");
    private static readonly Color MutedCreamColor = new(1f, 0.965f, 0.886f, 0.72f);
    private static readonly Color FrameBaseFill = new(0.05f, 0.06f, 0.09f, 0.72f);
    private static readonly TimeSpan CoverTimeout = TimeSpan.FromSeconds(3.5);

    protected sealed record Tile(Control Cell, NTreasureRoomRelicHolder Actor, Control Focus, DraftVoteBadges Votes,
        Action<bool> SetSelectable, Action StopGlow, Label Reason, Action Release)
    {
        internal Control? WinnerBadge { get; set; }
    }

    private sealed record GroupFrame(PanelContainer Panel, HFlowContainer CardsFlow, int ItemCount);

    private readonly PlaybackSpeed _playback = ModSettingsRegistration.Local.AnimationSpeed;
    private float Speed => _playback == PlaybackSpeed.Fast ? 2f : 1f;
    private readonly int _columns;
    private readonly int _visibleRows;
    private readonly Vector2 _cellSize;
    private readonly int _maxGroupsPerRow;
    private readonly float _groupCardGap;
    private readonly NCommonBanner _banner;
    private readonly CenterContainer _statusBar = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        Visible = false
    };
    private readonly PanelContainer _statusPill = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly Label _statusLabel = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Label _timerLabel = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        VerticalAlignment = VerticalAlignment.Center,
        Visible = false
    };
    private readonly HBoxContainer _waitingStrip = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        Visible = false
    };
    private readonly HBoxContainer _waitingChipsHost = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly PanelContainer _waitingOverflowPill = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        Visible = false
    };
    private readonly Label _waitingOverflowLabel = new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Dictionary<int, PanelContainer> _waitingChips = new();
    private readonly ScrollContainer _scroll = new()
    {
        HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
        FollowFocus = true
    };
    private readonly CenterContainer _center = new()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill,
        MouseFilter = MouseFilterEnum.Ignore
    };
    private readonly MarginContainer _scrollPadding = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly HFlowContainer _items = new()
    {
        Alignment = FlowContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore
    };
    private readonly HFlowContainer _actions = new()
    {
        Alignment = FlowContainer.AlignmentMode.Center, MouseFilter = MouseFilterEnum.Ignore
    };
    private readonly ColorRect _fightBackstop = new()
    {
        Name = "FightBackstop", Visible = false, MouseFilter = MouseFilterEnum.Ignore,
        Color = new Color(0, 0, 0, 192f / 255f), Modulate = new Color(1, 1, 1, 0), ZIndex = FightLayer
    };
    private readonly Control _inputBlocker = new()
    {
        Visible = false, MouseFilter = MouseFilterEnum.Stop, MouseForcePassScrollEvents = false
    };
    private readonly Control _handLayer = new() { MouseFilter = MouseFilterEnum.Ignore, Visible = false };
    private readonly NCardRewardAlternativeButton _skip;
    private readonly DraftHands _hands;
    private readonly Dictionary<int, Tile> _tiles = new();
    private readonly List<GroupFrame> _groups = [];
    private readonly Dictionary<int, (NCardRewardAlternativeButton Button, DraftVoteBadges Badges)> _actionButtons = new();
    private readonly Func<bool> _isCurrent;
    private RoundOpen? _open;
    private IReadOnlyDictionary<int, int> _votes = new Dictionary<int, int>();
    private int? _localSeat;
    private bool _voting;
    private bool _actionsEnabled;
    private bool _leavingTree;
    private CancellationTokenSource? _animation;

    protected IReadOnlyDictionary<int, DraftParticipant> Players { get; }
    protected IReadOnlyDictionary<int, Color> AccentColors { get; }
    protected Action<int> Vote { get; }
    protected bool IsVoting => _voting;
    protected virtual bool IsInspectScreenActive => false;
    protected virtual void CloseInspectIfOwned() { }
    protected bool IsPresentationCurrent => !_leavingTree && _isCurrent()
        && IsInstanceValid(this) && !IsQueuedForDeletion() && IsInsideTree();
    private bool CanShowPlayback => IsVisibleInTree() && !RunManager.Instance.IsPaused
        && NMapScreen.Instance?.IsOpen != true && NCapstoneContainer.Instance?.InUse != true
        && !IsInspectScreenActive;

    public NetScreenType ScreenType => NetScreenType.Rewards;
    public bool UseSharedBackstop => true;
    public Control? DefaultFocusedControl => _tiles.Values.FirstOrDefault(tile =>
        tile.Cell.Visible && IsInstanceValid(tile.Focus) && tile.Focus.FocusMode == FocusModeEnum.All)?.Focus
        ?? (_skip.IsEnabled ? _skip : null);

    protected SharedDraftOverlay(IReadOnlyDictionary<int, DraftParticipant> players, Action<int> vote, Func<bool> isCurrent,
        string bannerKey, int columns, int visibleRows, Vector2 cellSize, float sideMargin,
        int maxGroupsPerRow = 0, float groupCardGap = DefaultGroupCardGap)
    {
        Players = players;
        AccentColors = DraftOverlayText.ResolveAccentColors(players);
        Vote = vote;
        _isCurrent = isCurrent;
        _columns = columns;
        _visibleRows = visibleRows;
        _cellSize = cellSize;
        _maxGroupsPerRow = maxGroupsPerRow;
        _groupCardGap = groupCardGap;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        AddChild(_scroll);
        _scroll.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _scroll.OffsetTop = 268;
        _scroll.OffsetBottom = -102;
        _scroll.OffsetLeft = sideMargin;
        _scroll.OffsetRight = -sideMargin;
        _scroll.AddChild(_center);
        _scrollPadding.AddThemeConstantOverride("margin_top", 8);
        _scrollPadding.AddThemeConstantOverride("margin_bottom", 8);
        _scrollPadding.AddThemeConstantOverride("margin_left", 4);
        _scrollPadding.AddThemeConstantOverride("margin_right", 4);
        _center.AddChild(_scrollPadding);
        _scrollPadding.AddChild(_items);
        _items.AddThemeConstantOverride("h_separation", (int)LayoutGap);
        _items.AddThemeConstantOverride("v_separation", (int)LayoutGap);
        _scroll.Resized += LayoutItems;

        _banner = SceneHelper.Instantiate<NCommonBanner>("ui/common_banner");
        _banner.AnchorTop = _banner.AnchorBottom = 0;
        _banner.OffsetTop = 100;
        _banner.OffsetBottom = 262;
        AddChild(_banner);
        _banner.Ready += () =>
            _banner.label.SetTextAutoSize(new LocString("gameplay_ui", bannerKey).GetRawText());

        BuildStatusBar();

        AddChild(_actions);
        _actions.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomWide);
        _actions.OffsetTop = -94;
        _actions.OffsetBottom = -18;
        _actions.AddThemeConstantOverride("h_separation", 16);
        _skip = AddAction(new LocString("gameplay_ui", "CHOOSE_CARD_SKIP_BUTTON").GetFormattedText(),
            [MegaInput.cancel, MegaInput.pauseAndBack], DraftChoice.Skip);

        AddFullRect(_inputBlocker);
        AddFullRect(_fightBackstop);
        AddFightLabel();
        AddFullRect(_handLayer);
        _hands = new DraftHands(_handLayer, players);
    }

    private void BuildStatusBar()
    {
        AddChild(_statusBar);
        _statusBar.SetAnchorsAndOffsetsPreset(LayoutPreset.TopWide);
        _statusBar.OffsetLeft = 32;
        _statusBar.OffsetRight = -32;
        _statusBar.OffsetTop = 222;
        _statusBar.OffsetBottom = 262;

        var statusRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        statusRow.AddThemeConstantOverride("separation", 12);
        _statusBar.AddChild(statusRow);

        _statusPill.AddThemeStyleboxOverride("panel", DraftVoteBadges.CreatePanelStyle(
            fill: new Color(0.06f, 0.08f, 0.12f, 0.80f),
            border: new Color(1f, 0.965f, 0.886f, 0.24f),
            borderWidth: 1,
            radius: 14,
            padLeft: 14,
            padTop: 4,
            padRight: 14,
            padBottom: 4));

        var pillRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        pillRow.AddThemeConstantOverride("separation", 10);
        _statusLabel.AddThemeFontSizeOverride("font_size", 18);
        _statusLabel.AddThemeColorOverride("font_color", DraftVoteBadges.CreamText);
        _statusLabel.AddThemeColorOverride("font_outline_color", Colors.Black);
        _statusLabel.AddThemeConstantOverride("outline_size", 3);
        pillRow.AddChild(_statusLabel);

        _timerLabel.AddThemeFontSizeOverride("font_size", 18);
        _timerLabel.AddThemeColorOverride("font_color", DraftVoteBadges.CreamText);
        _timerLabel.AddThemeColorOverride("font_outline_color", Colors.Black);
        _timerLabel.AddThemeConstantOverride("outline_size", 3);
        pillRow.AddChild(_timerLabel);

        _statusPill.AddChild(pillRow);
        statusRow.AddChild(_statusPill);

        _waitingStrip.AddThemeConstantOverride("separation", 6);
        var waitingHeading = new Label
        {
            Text = DraftOverlayText.Local("等待", "等待", "Waiting"),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        waitingHeading.AddThemeFontSizeOverride("font_size", 16);
        waitingHeading.AddThemeColorOverride("font_color", MutedCreamColor);
        waitingHeading.AddThemeColorOverride("font_outline_color", Colors.Black);
        waitingHeading.AddThemeConstantOverride("outline_size", 3);
        _waitingStrip.AddChild(waitingHeading);

        _waitingChipsHost.AddThemeConstantOverride("separation", 6);
        _waitingStrip.AddChild(_waitingChipsHost);

        _waitingOverflowPill.AddThemeStyleboxOverride("panel", DraftVoteBadges.CreatePanelStyle(
            fill: new Color(0.07f, 0.09f, 0.14f, 0.80f),
            border: new Color(1f, 0.965f, 0.886f, 0.28f),
            borderWidth: 1,
            radius: 14,
            padLeft: 9,
            padTop: 3,
            padRight: 9,
            padBottom: 3));
        _waitingOverflowLabel.AddThemeFontSizeOverride("font_size", 15);
        _waitingOverflowLabel.AddThemeColorOverride("font_color", MutedCreamColor);
        _waitingOverflowLabel.AddThemeColorOverride("font_outline_color", Colors.Black);
        _waitingOverflowLabel.AddThemeConstantOverride("outline_size", 3);
        _waitingOverflowPill.AddChild(_waitingOverflowLabel);
        _waitingStrip.AddChild(_waitingOverflowPill);

        statusRow.AddChild(_waitingStrip);
    }

    protected Color AccentColorFor(int seat) =>
        AccentColors.TryGetValue(seat, out var color) ? color : DraftVoteBadges.CreamText;

    private void AddFightLabel()
    {
        var label = new MegaLabel
        {
            Name = "FightLabel", MouseFilter = MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Text = new LocString("gameplay_ui", "TREASURE_FIGHT_TEXT").GetFormattedText()
        };
        label.AddThemeFontOverride("font", GD.Load<Font>("res://themes/ancient_name_banner.tres"));
        label.AddThemeFontSizeOverride("font_size", 77);
        label.AddThemeColorOverride("font_color", new Color("fff6e2"));
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        label.AddThemeColorOverride("font_shadow_color", Colors.Black);
        label.AddThemeConstantOverride("shadow_offset_x", 4);
        label.AddThemeConstantOverride("shadow_offset_y", 4);
        label.AddThemeConstantOverride("outline_size", 3);
        _fightBackstop.AddChild(label);
        label.SetAnchorsAndOffsetsPreset(LayoutPreset.TopWide);
        label.AnchorTop = label.AnchorBottom = 0.18f;
        label.OffsetBottom = 137;
    }

    private void AddFullRect(Control child)
    {
        AddChild(child);
        child.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    protected NCardRewardAlternativeButton AddAction(string title, string[] hotkeys, int choice)
    {
        var button = NCardRewardAlternativeButton.Create(title, hotkeys);
        button.Ready += () => ApplyActionEnabled(button);
        button.Released += _ => Vote(choice);
        var badges = new DraftVoteBadges(Players);
        button.AddChild(badges);
        badges.AnchorLeft = badges.AnchorRight = 0.5f;
        badges.AnchorTop = badges.AnchorBottom = 1f;
        badges.OffsetLeft = -160;
        badges.OffsetRight = 160;
        badges.OffsetTop = 2;
        badges.OffsetBottom = 26;
        _actionButtons.Add(choice, (button, badges));
        _actions.AddChild(button);
        return button;
    }

    protected HFlowContainer AddPlayerGroup(int ownerSeat, bool isLocal, int itemCount)
    {
        var participant = Players[ownerSeat];
        var accent = AccentColorFor(ownerSeat);

        var panel = new PanelContainer
        {
            Name = $"PlayerGroup_{ownerSeat}",
            MouseFilter = MouseFilterEnum.Ignore
        };
        var tintedFill = FrameBaseFill.Lerp(new Color(accent.R, accent.G, accent.B, FrameBaseFill.A), 0.10f);
        panel.AddThemeStyleboxOverride("panel", DraftVoteBadges.CreatePanelStyle(
            fill: tintedFill,
            border: new Color(accent.R, accent.G, accent.B, 0.78f),
            borderWidth: 2,
            radius: 12,
            padLeft: 14,
            padTop: 10,
            padRight: 14,
            padBottom: 12));

        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        column.AddThemeConstantOverride("separation", 8);

        var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        header.AddThemeConstantOverride("separation", 8);

        var bar = new Panel
        {
            CustomMinimumSize = new Vector2(4, 18),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        bar.AddThemeStyleboxOverride("panel", DraftVoteBadges.CreatePanelStyle(
            fill: accent,
            border: Colors.Transparent,
            borderWidth: 0,
            radius: 2,
            padLeft: 0,
            padTop: 0,
            padRight: 0,
            padBottom: 0));
        header.AddChild(bar);

        var title = new Label
        {
            Text = DraftOverlayText.TruncateDisplayName(participant.Label, 24),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        title.AddThemeFontSizeOverride("font_size", 18);
        title.AddThemeColorOverride("font_color", DraftVoteBadges.CreamText);
        title.AddThemeColorOverride("font_outline_color", Colors.Black);
        title.AddThemeConstantOverride("outline_size", 3);
        header.AddChild(title);

        if (isLocal)
        {
            var localTag = new Label
            {
                Text = DraftOverlayText.Local("(你)", "(你)", "(You)"),
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            localTag.AddThemeFontSizeOverride("font_size", 15);
            localTag.AddThemeColorOverride("font_color", accent.Lerp(DraftVoteBadges.CreamText, 0.45f));
            localTag.AddThemeColorOverride("font_outline_color", Colors.Black);
            localTag.AddThemeConstantOverride("outline_size", 3);
            header.AddChild(localTag);
        }

        column.AddChild(header);

        var divider = new ColorRect
        {
            CustomMinimumSize = new Vector2(0, 1),
            Color = new Color(accent.R, accent.G, accent.B, 0.28f),
            MouseFilter = MouseFilterEnum.Ignore
        };
        column.AddChild(divider);

        var cardsFlow = new HFlowContainer
        {
            Alignment = FlowContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        cardsFlow.AddThemeConstantOverride("h_separation", (int)_groupCardGap);
        cardsFlow.AddThemeConstantOverride("v_separation", (int)_groupCardGap);
        column.AddChild(cardsFlow);

        panel.AddChild(column);
        _items.AddChild(panel);
        _groups.Add(new GroupFrame(panel, cardsFlow, itemCount));
        return cardsFlow;
    }

    protected void ClearPool()
    {
        _voting = false;
        CloseInspectIfOwned();
        SetActionsEnabled(false);
        _hands.Reset();
        _open = null;
        ClearTips();
        ReleaseTiles();
        _actionButtons[DraftChoice.Skip].Badges.ClearVotes();
        foreach (int choice in _actionButtons.Keys.Where(choice => choice != DraftChoice.Skip).ToArray())
        {
            var (button, _) = _actionButtons[choice];
            _actionButtons.Remove(choice);
            _actions.RemoveChild(button);
            button.QueueFree();
        }
        HideStatusBar();
        _scroll.ScrollVertical = 0;
    }

    private void HideStatusBar()
    {
        _statusLabel.Text = "";
        _timerLabel.Hide();
        _waitingStrip.Hide();
        _statusBar.Hide();
    }

    protected void AddTile(int index, NTreasureRoomRelicHolder actor, Control focus, Vector2 votePosition,
        Action<bool> selectable, Action stopGlow, Action? release = null, Control? container = null)
    {
        var cell = new Control { CustomMinimumSize = _cellSize, MouseFilter = MouseFilterEnum.Ignore };
        var votes = new DraftVoteBadges(Players) { Position = votePosition };
        actor.AddChild(votes);
        cell.AddChild(actor);
        actor.Position = (_cellSize - actor.Size) * 0.5f;
        var reason = new Label
        {
            Visible = false, MouseFilter = MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Modulate = new Color(1f, 0.91f, 0.72f),
            Size = new Vector2(_cellSize.X, 30), Position = new Vector2(0, _cellSize.Y * 0.7f)
        };
        reason.AddThemeFontSizeOverride("font_size", 17);
        reason.AddThemeColorOverride("font_outline_color", Colors.Black);
        reason.AddThemeConstantOverride("outline_size", 6);
        cell.AddChild(reason);
        cell.Hide();
        bool desiredSelectable = false;
        void ApplySelectability()
        {
            if (IsInstanceValid(focus) && !focus.IsQueuedForDeletion() && focus.IsNodeReady())
                selectable(desiredSelectable);
        }
        bool readyHooked = !focus.IsNodeReady();
        if (readyHooked)
            focus.Ready += ApplySelectability;
        void ReleaseTile()
        {
            if (readyHooked)
            {
                readyHooked = false;
                if (IsInstanceValid(focus))
                    focus.Ready -= ApplySelectability;
            }
            release?.Invoke();
        }
        _tiles.Add(index, new Tile(cell, actor, focus, votes, enabled =>
        {
            desiredSelectable = enabled;
            ApplySelectability();
        }, stopGlow, reason, ReleaseTile));
        (container ?? _items).AddChild(cell);
    }

    private void ReleaseTiles()
    {
        if (_tiles.Count > 0)
        {
            foreach (var tile in _tiles.Values)
            {
                tile.Release();
                if (IsInstanceValid(tile.Cell))
                {
                    if (tile.Cell.GetParent() is { } parent && IsInstanceValid(parent))
                        parent.RemoveChild(tile.Cell);
                    tile.Cell.QueueFree();
                }
            }
            _tiles.Clear();
        }

        if (_groups.Count > 0)
        {
            foreach (var group in _groups)
            {
                if (IsInstanceValid(group.Panel))
                {
                    if (group.Panel.GetParent() is { } parent && IsInstanceValid(parent))
                        parent.RemoveChild(group.Panel);
                    group.Panel.QueueFree();
                }
            }
            _groups.Clear();
        }
    }

    protected static NTreasureRoomRelicHolder CreateActor() =>
        SceneHelper.Instantiate<NTreasureRoomRelicHolder>("ui/treasure_relic_holder");

    private void LayoutItems()
    {
        // Keep the flow width within the scroll viewport, and cap it at the requested row length.
        float width = _scroll.Size.X - (_scroll.GetVScrollBar().Visible ? _scroll.GetVScrollBar().Size.X : 0f) - 8f;
        if (_groups.Count > 0)
        {
            _items.AddThemeConstantOverride("h_separation", (int)GroupGap);
            _items.AddThemeConstantOverride("v_separation", (int)LayoutGap);
            int[] counts = _groups.Select(group => group.ItemCount).ToArray();
            float flowWidth = DraftOverlayText.ComputeGroupFlowWidth(
                counts, width, _cellSize.X, _groupCardGap, GroupPaddingX, GroupGap, out int[] groupColumns, _maxGroupsPerRow);
            for (int i = 0; i < _groups.Count; i++)
            {
                float innerWidth = groupColumns[i] * _cellSize.X + (groupColumns[i] - 1) * _groupCardGap;
                _groups[i].CardsFlow.CustomMinimumSize = new Vector2(innerWidth, 0);
                _groups[i].Panel.CustomMinimumSize = _maxGroupsPerRow == 1
                    ? new Vector2(flowWidth, 0)
                    : Vector2.Zero;
            }
            _items.CustomMinimumSize = new Vector2(flowWidth, 0);
            return;
        }

        _items.AddThemeConstantOverride("h_separation", (int)LayoutGap);
        _items.AddThemeConstantOverride("v_separation", (int)LayoutGap);
        int capacity = Math.Clamp((int)((width + LayoutGap) / (_cellSize.X + LayoutGap)), 1, _columns);
        int columns = DraftOverlayText.Columns(_tiles.Count, capacity, _visibleRows);
        float maxWidth = columns * (_cellSize.X + LayoutGap) - LayoutGap;
        _items.CustomMinimumSize = new Vector2(Math.Clamp(width, _cellSize.X, maxWidth), 0);
    }

    public void ShowRound(int round, RoundOpen open, IReadOnlyDictionary<int, int> votes, int? localSeat, bool acceptingVotes,
        int seconds, IReadOnlySet<int> unavailable, IReadOnlyDictionary<int, int> confirmed, bool pending, bool redraft)
    {
        bool newRound = !ReferenceEquals(_open, open);
        _open = open;
        _votes = votes;
        _localSeat = localSeat;
        _voting = true;
        bool canVote = acceptingVotes && localSeat is int seat && open.Active.Contains(seat);
        foreach (var (index, tile) in _tiles)
        {
            tile.Cell.Show();
            if (tile.WinnerBadge is not null)
                continue;
            bool eligible = open.Items.Contains(index) && !unavailable.Contains(index);
            tile.Reason.Visible = !eligible;
            if (!eligible)
                tile.Reason.Text = !open.Items.Contains(index)
                    ? DraftOverlayText.Local("已领取", "已領取", "Claimed")
                    : this is SharedCardDraftOverlay
                        ? DraftOverlayText.Local("职业限制", "職業限制", "Class restriction")
                        : DraftOverlayText.Local("已持有或已预留", "已有或已保留", "Owned or reserved");
            tile.Actor.Modulate = eligible ? Colors.White : new Color(0.52f, 0.52f, 0.52f);
            tile.SetSelectable(canVote && eligible);
            tile.Votes.Modulate = Colors.White;
            tile.Votes.Refresh(index, votes);
        }
        SetActionsEnabled(canVote);
        foreach (var (choice, action) in _actionButtons)
            action.Badges.Refresh(choice, votes, choice < DraftChoice.Skip ? localSeat : null);
        if (newRound)
        {
            _scroll.VerticalScrollMode = ScrollContainer.ScrollMode.Auto;
            LayoutItems();
            _hands.BeginRound(open.Active);
        }
        UpdateStatusBar(round, seconds, open.Active, confirmed, pending, redraft);
        if (canVote && CanShowPlayback && GetViewport().GuiGetFocusOwner() is null)
            DefaultFocusedControl?.TryGrabFocus();
    }

    private void UpdateStatusBar(int round, int seconds, int[] active,
        IReadOnlyDictionary<int, int> confirmed, bool pending, bool redraft)
    {
        _statusLabel.Text = DraftOverlayText.StatusSummary(round, active, confirmed, pending, redraft);
        if (seconds >= 0)
        {
            _timerLabel.Text = $"{seconds}s";
            _timerLabel.AddThemeColorOverride("font_color",
                seconds <= 5 ? UrgentTimerColor : seconds <= 10 ? WarningTimerColor : DraftVoteBadges.CreamText);
            _timerLabel.Show();
        }
        else
            _timerLabel.Hide();

        int[] waiting = DraftOverlayText.WaitingSeats(active, confirmed);
        _waitingStrip.Visible = waiting.Length > 0;
        if (waiting.Length > 0)
        {
            int shownCount = Math.Min(MaxWaitingChips, waiting.Length);
            var shown = new HashSet<int>(shownCount);
            for (int i = 0; i < shownCount; i++)
            {
                int seat = waiting[i];
                shown.Add(seat);
                if (!_waitingChips.TryGetValue(seat, out var chip))
                {
                    chip = DraftVoteBadges.CreateWaitingChip(Players[seat], AccentColorFor(seat));
                    _waitingChips.Add(seat, chip);
                    _waitingChipsHost.AddChild(chip);
                }
                _waitingChipsHost.MoveChild(chip, i);
            }
            foreach (var (seat, chip) in _waitingChips)
                chip.Visible = shown.Contains(seat);

            if (waiting.Length > MaxWaitingChips)
            {
                _waitingOverflowLabel.Text = $"+{waiting.Length - MaxWaitingChips}";
                _waitingOverflowPill.Show();
            }
            else
                _waitingOverflowPill.Hide();
        }
        _statusBar.Show();
    }

    public void RestoreAwards(int[] recipients)
    {
        for (int index = 0; index < recipients.Length; index++)
            if (recipients[index] != DraftChoice.Skip)
                CompleteClaim(_tiles[index], recipients[index]);
    }

    public void ShowNetworkStatus(bool approved)
    {
        _statusLabel.Text = approved
            ? DraftOverlayText.Local("等待游戏结算，请勿重复领取", "等待遊戲結算，請勿重複領取", "Waiting for the game to apply rewards")
            : DraftOverlayText.Local("正在恢复与房主的连接…", "正在恢復與房主的連線…", "Reconnecting to host…");
        _timerLabel.Hide();
        _waitingStrip.Hide();
        _statusBar.Show();
    }

    public async Task ShowResult(DraftRound result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsPresentationCurrent)
        {
            WarnPlayback("the overlay is no longer in the tree");
            return;
        }

        using var animation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _animation = animation;
        var ct = animation.Token;
        _voting = false;
        CloseInspectIfOwned();
        bool boardReady = false;
        try
        {
            _hands.Reset();
            SetActionsEnabled(false);
            foreach (var (_, badges) in _actionButtons.Values)
                badges.ClearVotes();
            ClearTips();
            foreach (var tile in _tiles.Values)
            {
                tile.Votes.ClearVotes();
                tile.SetSelectable(false);
            }
            _inputBlocker.Show();
            HideStatusBar();

            if (_playback == PlaybackSpeed.Instant)
            {
                foreach (var award in result.Awards)
                    CompleteClaim(_tiles[award.Item], award.Seat);
                if (result.IsFinal)
                    DimUnclaimed();
                boardReady = true;
                if (CanShowPlayback)
                    await Task.Delay(300, ct);
                return;
            }
            var fights = result.Fights.ToDictionary(fight => fight.Item);
            foreach (var award in result.Awards.Where(award => award.Type == RelicPickingResultType.FoughtOver))
            {
                ct.ThrowIfCancellationRequested();
                var tile = _tiles[award.Item];
                try
                {
                    if (fights.TryGetValue(award.Item, out var fight))
                        await ReplayFightWhenVisible(tile, fight, ct);
                    else
                        WarnPlayback($"item {award.Item} was missing its fight data");
                }
                catch (Exception exception) when (exception is not TimeoutException
                    && (exception is not OperationCanceledException || !ct.IsCancellationRequested))
                {
                    WarnPlayback($"item {award.Item} went straight to its claimed state ({exception.Message})");
                }
                await ShowClaim(award, ct);
            }

            await Task.WhenAll(result.Awards.Where(award => award.Type != RelicPickingResultType.FoughtOver)
                .Select(award => ShowClaim(award, ct)));

            if (result.IsFinal)
                DimUnclaimed();
            boardReady = true;

            if (result.IsFinal && CanShowPlayback)
            {
                var hold = TimeSpan.FromSeconds((fights.Count == 0 ? 0.55 : 0.75) / Speed);
                await PlayIfVisible(attempt => Task.Delay(hold, attempt), ct);
            }
        }
        catch (TimeoutException exception)
        {
            WarnPlayback(exception.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !token.IsCancellationRequested)
        {
            WarnPlayback("the overlay closed during playback");
        }
        finally
        {
            _animation = null;
            if (IsPresentationCurrent)
            {
                _fightBackstop.Hide();
                _inputBlocker.Hide();
                if (!boardReady)
                {
                    foreach (var award in result.Awards)
                        CompleteClaim(_tiles[award.Item], award.Seat);
                    if (result.IsFinal)
                        DimUnclaimed();
                }
            }
        }
    }

    private void CompleteClaim(Tile tile, int seat)
    {
        Claim(tile, seat).Scale = Vector2.One;
        tile.Actor.Modulate = ClaimedColor;
    }

    private Control Claim(Tile tile, int seat)
    {
        if (tile.WinnerBadge is { } badge)
            return badge;

        tile.Cell.Show();
        tile.Reason.Hide();
        tile.Actor.Show();
        tile.SetSelectable(false);
        badge = DraftVoteBadges.CreateWinnerBadge(Players[seat], AccentColorFor(seat), _cellSize);
        tile.Cell.AddChild(badge);
        tile.WinnerBadge = badge;
        tile.StopGlow();
        return badge;
    }

    private async Task ShowClaim(DraftAward award, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tile = _tiles[award.Item];
        if (!CanShowPlayback)
        {
            CompleteClaim(tile, award.Seat);
            return;
        }

        var badge = Claim(tile, award.Seat);
        badge.Scale = Vector2.One * 0.8f;
        var tween = CreateTween().SetSpeedScale(Speed).SetParallel();
        tween.TweenProperty(tile.Actor, "modulate", ClaimedColor, 0.22);
        tween.TweenProperty(badge, "scale", Vector2.One, 0.22)
            .SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.Out);
        try
        {
            await Wait(tween, ct);
        }
        catch (InvalidOperationException exception)
        {
            WarnPlayback($"item {award.Item} claim transition stopped ({exception.Message})");
            if (IsPresentationCurrent)
                CompleteClaim(tile, award.Seat);
        }
    }

    private void DimUnclaimed()
    {
        foreach (var tile in _tiles.Values)
            if (tile.WinnerBadge is null)
                tile.Actor.Modulate = UnclaimedColor;
    }

    private async Task ReplayFightWhenVisible(Tile tile, DraftFight fight, CancellationToken ct)
    {
        do
        {
            long coveredAt = Stopwatch.GetTimestamp();
            while (!CanShowPlayback)
            {
                ct.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(coveredAt) >= CoverTimeout)
                    throw new TimeoutException($"the draft stayed covered for {CoverTimeout.TotalSeconds}s, so the claimed board was applied without further playback");
                await Task.Delay(50, ct);
            }
        }
        while (!await PlayIfVisible(attempt => PlayFight(tile, fight, attempt), ct));
    }

    private async Task<bool> PlayIfVisible(Func<CancellationToken, Task> play, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanShowPlayback)
            return false;

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tree = GetTree();
        void CancelWhileCovered()
        {
            if (!CanShowPlayback)
                attempt.Cancel();
        }

        VisibilityChanged += CancelWhileCovered;
        // The pause menu or a capstone can cover the overlay without changing its visibility.
        tree.ProcessFrame += CancelWhileCovered;
        try
        {
            await play(attempt.Token);
            CancelWhileCovered();
            attempt.Token.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (IsInstanceValid(this))
                VisibilityChanged -= CancelWhileCovered;
            if (IsInstanceValid(tree))
                tree.ProcessFrame -= CancelWhileCovered;
        }
    }

    private async Task ScrollTo(Tile tile, CancellationToken ct)
    {
        // A queued resolution can follow RoundOpen before the grid has laid out its new cells.
        await this.AwaitProcessFrame(ct);
        if (_scroll.VerticalScrollMode != ScrollContainer.ScrollMode.Disabled)
        {
            _scroll.EnsureControlVisible(tile.Cell);
            await this.AwaitProcessFrame(ct);
        }
    }

    private async Task PlayFight(Tile tile, DraftFight fight, CancellationToken ct)
    {
        await ScrollTo(tile, ct);
        ct.ThrowIfCancellationRequested();
        var actor = tile.Actor;
        Vector2 originalPos = actor.Position;
        Color originalColor = actor.Modulate;
        var originalMouseFilter = actor.MouseFilter;
        // Reparenting a card's actor triggers NGridCardHolder._ExitTree, which frees its card.
        // A top-level canvas item leaves the scroll clip while keeping the holder in the tree.
        bool containsGridHolder = tile.Focus != actor;
        Tween? motion = null;
        try
        {
            if (containsGridHolder)
            {
                Vector2 globalPosition = actor.GlobalPosition;
                actor.TopLevel = true;
                actor.GlobalPosition = globalPosition;
            }
            else
                actor.Reparent(this);

            actor.ZIndex = FightLayer + 1;
            actor.Modulate = Colors.White;
            actor.MouseFilter = MouseFilterEnum.Ignore;
            _fightBackstop.Modulate = new Color(1, 1, 1, 0);
            _fightBackstop.Show();
            _hands.Freeze(fight.Seats);
            Vector2 center = GetGlobalRect().GetCenter();
            motion = CreateTween().SetSpeedScale(Speed).SetParallel();
            motion.TweenProperty(actor, "global_position", center - actor.Size * 0.5f, 0.25)
                .SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.In);
            motion.TweenProperty(_fightBackstop, "modulate:a", 1f, 0.25);
            _hands.Spotlight(fight.Seats, center, FightLayer + 2, motion);
            await Wait(motion, ct);
            await Task.Delay(TimeSpan.FromSeconds(0.8 / Speed), ct);
            await RpsAnimationAdapter.Play(_hands, fight, ct, Speed);

            _hands.WithdrawFromFight(fight.Winner);
            motion = CreateTween().SetSpeedScale(Speed).SetParallel();
            motion.TweenProperty(_fightBackstop, "modulate:a", 0f, 0.25);
            motion.TweenProperty(actor, "global_position", tile.Cell.GetGlobalTransform() * originalPos, 0.25)
                .SetTrans(Tween.TransitionType.Sine).SetEase(Tween.EaseType.InOut);
            await Wait(motion, ct);
        }
        finally
        {
            if (IsPresentationCurrent)
            {
                if (motion is not null && motion.IsRunning())
                    motion.Kill();
                if (containsGridHolder)
                    actor.TopLevel = false;
                else if (actor.GetParent() != tile.Cell)
                    actor.Reparent(tile.Cell);
                actor.Position = originalPos;
                actor.ZIndex = 0;
                actor.Modulate = originalColor;
                actor.MouseFilter = originalMouseFilter;
                _fightBackstop.Hide();
                _hands.Reset();
            }
        }
    }

    private async Task Wait(Tween tween, CancellationToken ct)
    {
        if (await tween.AwaitFinished(this, ct) != TweenOutcome.Finished)
        {
            tween.Kill();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("A draft presentation tween was interrupted.");
        }
    }

    private void WarnPlayback(string reason) =>
        RitsuLibFramework.Logger.Warn($"[{ModEntry.ModId}] {Name} showdown playback fallback: {reason}.");

    private void SetActionsEnabled(bool enabled)
    {
        _actionsEnabled = enabled;
        foreach (var (button, _) in _actionButtons.Values)
            ApplyActionEnabled(button);
    }

    private void ApplyActionEnabled(NCardRewardAlternativeButton button)
    {
        if (!IsInstanceValid(button) || button.IsQueuedForDeletion() || !button.IsNodeReady())
            return;
        if (_actionsEnabled)
            button.Enable();
        else
            button.Disable();
    }

    protected void ClearTips()
    {
        foreach (var tile in _tiles.Values)
            if (IsInstanceValid(tile.Focus))
                NHoverTipSet.Remove(tile.Focus);
    }

    protected virtual void UpdatePresentation()
    {
        if (!_voting || !IsPresentationCurrent)
            return;
        if (!CanShowPlayback)
        {
            _hands.Stop();
            return;
        }

        _hands.Start();
        _hands.Update(_localSeat, _votes, item => _tiles[item].Focus);
    }

    public void AfterOverlayOpened() => _banner.AnimateIn();
    public void AfterOverlayShown() => Show();

    public void AfterOverlayHidden()
    {
        CloseInspectIfOwned();
        _hands.StopLiveInput();
        if (Visible)
            ClearTips();
        Hide();
    }

    public void AfterOverlayClosed()
    {
        Cleanup();
        Hide();
        QueueFree();
    }

    public override void _EnterTree()
    {
        _leavingTree = false;
        GetTree().ProcessFrame += UpdatePresentation;
    }

    public override void _ExitTree()
    {
        GetTree().ProcessFrame -= UpdatePresentation;
        Cleanup();
    }

    private void Cleanup()
    {
        if (_leavingTree)
            return;

        _leavingTree = true;
        CloseInspectIfOwned();
        var animation = _animation;
        _animation = null;
        animation?.Cancel();
        _hands.Stop();
        ClearTips();
        ReleaseTiles();
    }
}
