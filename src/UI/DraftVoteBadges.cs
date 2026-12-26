using Godot;
using MegaCrit.Sts2.Core.Helpers;
using SharedRewardRps.Net;

namespace SharedRewardRps.UI;

internal sealed partial class DraftVoteBadges : HFlowContainer
{
    internal const float DefaultWidth = 160f;
    internal static readonly Color CreamText = new(1f, 0.965f, 0.886f, 0.96f);

    private readonly IReadOnlyDictionary<int, DraftParticipant> _players;
    private readonly Dictionary<int, TextureRect> _badges = new();

    internal DraftVoteBadges(IReadOnlyDictionary<int, DraftParticipant> players)
    {
        _players = players;
        Alignment = AlignmentMode.Center;
        MouseFilter = MouseFilterEnum.Ignore;
        Size = new Vector2(DefaultWidth, 24);
        AddThemeConstantOverride("h_separation", 2);
        AddThemeConstantOverride("v_separation", 4);
    }

    internal void Refresh(int item, IReadOnlyDictionary<int, int> votes, int? onlySeat = null)
    {
        bool Shows(int seat, int choice) => choice == item && (onlySeat is null || onlySeat == seat);
        var voters = votes.Where(vote => Shows(vote.Key, vote.Value)).Select(vote => vote.Key).Order().ToArray();
        Vector2 iconSize = Vector2.One * (voters.Length > 6 ? 18 : 24);
        foreach (var (seat, badge) in _badges)
            badge.Visible = votes.TryGetValue(seat, out int choice) && Shows(seat, choice);

        foreach (int seat in voters)
        {
            if (!_badges.TryGetValue(seat, out var icon))
            {
                icon = CreatePortrait(_players[seat]);
                _badges.Add(seat, icon);
                AddChild(icon);
            }
            if (icon.CustomMinimumSize != iconSize)
                icon.CustomMinimumSize = iconSize;
        }
    }

    internal void ClearVotes()
    {
        foreach (var badge in _badges.Values)
            badge.Hide();
    }

    internal static Control CreateWinnerBadge(DraftParticipant participant, Color accent, Vector2 cellSize)
    {
        const float badgeHeight = 34f;
        var wrapper = new CenterContainer
        {
            Name = "ClaimedBy",
            MouseFilter = MouseFilterEnum.Ignore,
            Size = new Vector2(cellSize.X, badgeHeight),
            Position = new Vector2(0, cellSize.Y * 0.70f - badgeHeight * 0.5f),
            PivotOffset = new Vector2(cellSize.X * 0.5f, badgeHeight * 0.5f),
            Modulate = Colors.White,
            ZIndex = 2
        };

        var pill = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        pill.AddThemeStyleboxOverride("panel", CreatePanelStyle(
            fill: new Color(0.06f, 0.08f, 0.12f, 0.90f),
            border: new Color(accent.R, accent.G, accent.B, 0.88f),
            borderWidth: 2,
            radius: 14,
            padLeft: 6,
            padTop: 3,
            padRight: 10,
            padBottom: 3));

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 6);

        var portrait = CreatePortrait(participant);
        portrait.CustomMinimumSize = new Vector2(20, 20);
        row.AddChild(portrait);

        int maxUnits = cellSize.X >= 250f ? 16 : cellSize.X < 190f ? 10 : 12;
        var name = new Label
        {
            Text = DraftOverlayText.TruncateDisplayName(participant.Label, maxUnits),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        name.AddThemeFontSizeOverride("font_size", 15);
        name.AddThemeColorOverride("font_color", CreamText);
        name.AddThemeColorOverride("font_outline_color", Colors.Black);
        name.AddThemeConstantOverride("outline_size", 3);
        row.AddChild(name);

        pill.AddChild(row);
        wrapper.AddChild(pill);
        return wrapper;
    }

    internal static PanelContainer CreateWaitingChip(DraftParticipant participant, Color accent)
    {
        var chip = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false
        };
        chip.AddThemeStyleboxOverride("panel", CreatePanelStyle(
            fill: new Color(0.07f, 0.09f, 0.14f, 0.82f),
            border: new Color(accent.R, accent.G, accent.B, 0.78f),
            borderWidth: 2,
            radius: 14,
            padLeft: 6,
            padTop: 3,
            padRight: 10,
            padBottom: 3));

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 6);

        var portrait = CreatePortrait(participant);
        portrait.CustomMinimumSize = new Vector2(20, 20);
        row.AddChild(portrait);

        var name = new Label
        {
            Text = DraftOverlayText.TruncateDisplayName(participant.Label, 14),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        name.AddThemeFontSizeOverride("font_size", 16);
        name.AddThemeColorOverride("font_color", CreamText);
        name.AddThemeColorOverride("font_outline_color", Colors.Black);
        name.AddThemeConstantOverride("outline_size", 3);
        row.AddChild(name);

        chip.AddChild(row);
        return chip;
    }

    internal static StyleBoxFlat CreatePanelStyle(Color fill, Color border, int borderWidth, int radius,
        int padLeft, int padTop, int padRight, int padBottom) => new()
    {
        BgColor = fill,
        BorderColor = border,
        BorderWidthLeft = borderWidth,
        BorderWidthTop = borderWidth,
        BorderWidthRight = borderWidth,
        BorderWidthBottom = borderWidth,
        CornerRadiusTopLeft = radius,
        CornerRadiusTopRight = radius,
        CornerRadiusBottomRight = radius,
        CornerRadiusBottomLeft = radius,
        ContentMarginLeft = padLeft,
        ContentMarginTop = padTop,
        ContentMarginRight = padRight,
        ContentMarginBottom = padBottom,
        AntiAliasing = true
    };

    internal static TextureRect CreatePortrait(DraftParticipant participant)
    {
        // Match the native vote scene. Key by seat so AI sharing one Player still get separate badges.
        var portrait = SceneHelper.Instantiate<TextureRect>("ui/multiplayer_vote_icon");
        portrait.MouseFilter = MouseFilterEnum.Ignore;
        portrait.FocusMode = FocusModeEnum.None;
        portrait.Texture = (participant.DisplayCharacter ?? participant.Avatar.Character).IconTexture;
        var outline = portrait.GetNode<TextureRect>("Outline");
        outline.Texture = (participant.DisplayCharacter ?? participant.Avatar.Character).IconOutlineTexture;
        outline.MouseFilter = MouseFilterEnum.Ignore;
        if (participant.NetId is null)
        {
            var seat = new Label
            {
                Text = (participant.Seat + 1).ToString(),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                MouseFilter = MouseFilterEnum.Ignore
            };
            seat.AddThemeFontSizeOverride("font_size", 13);
            seat.AddThemeConstantOverride("outline_size", 4);
            portrait.AddChild(seat);
            seat.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        return portrait;
    }
}
