using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Platform;
using SharedRewardRps.Net;

namespace SharedRewardRps.UI;

internal static class DraftOverlayText
{
    private static readonly Color[] FallbackAccents =
    [
        new Color("E05A5A"),
        new Color("52C278"),
        new Color("4EA8DE"),
        new Color("E8A849"),
        new Color("B975E8"),
        new Color("3FC1C9"),
        new Color("E87AA4"),
        new Color("A3D65C")
    ];

    internal static string Local(string simplified, string traditional, string english) =>
        LocManager.Instance?.Language switch { "zhs" => simplified, "zht" => traditional, _ => english };

    internal static string SanitizeDisplayName(string? raw, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string cleaned = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (cleaned.Length > 0)
                return cleaned;
        }
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            string cleanedFallback = string.Join(' ', fallback.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (cleanedFallback.Length > 0)
                return cleanedFallback;
        }
        return "?";
    }

    internal static string ResolvePlayerName(PlatformType netPlatform, bool isSingleplayer, bool isLocal, ulong netId,
        string fallbackTitle, Func<PlatformType, ulong, string?>? nameLookup = null,
        Func<PlatformType>? primaryPlatformLookup = null, Func<PlatformType, ulong>? localIdLookup = null)
    {
        nameLookup ??= static (platform, id) => PlatformUtil.GetPlayerNameRaw(platform, id);
        primaryPlatformLookup ??= static () => PlatformUtil.PrimaryPlatform;
        localIdLookup ??= static platform => PlatformUtil.GetLocalPlayerId(platform);

        string? TryLookup(PlatformType platform, ulong id)
        {
            try
            {
                string? name = nameLookup(platform, id);
                return string.IsNullOrWhiteSpace(name) ? null : name;
            }
            catch
            {
                return null;
            }
        }

        if (netPlatform == PlatformType.Steam)
        {
            if (TryLookup(PlatformType.Steam, netId) is { } steamName)
                return SanitizeDisplayName(steamName, fallbackTitle);
        }
        else if (isSingleplayer || isLocal)
        {
            try
            {
                if (primaryPlatformLookup() == PlatformType.Steam)
                {
                    ulong localSteamId = localIdLookup(PlatformType.Steam);
                    if (localSteamId != 0 && TryLookup(PlatformType.Steam, localSteamId) is { } localSteamName)
                        return SanitizeDisplayName(localSteamName, fallbackTitle);
                }
            }
            catch
            {
                // Ignore uninitialized platform state (e.g. offline/headless tests).
            }

            if (!isSingleplayer && TryLookup(netPlatform, netId) is { } localName)
                return SanitizeDisplayName(localName, fallbackTitle);
        }
        else if (TryLookup(netPlatform, netId) is { } peerName)
        {
            return SanitizeDisplayName(peerName, fallbackTitle);
        }

        string defaultFallback = isLocal ? Local("你", "你", "You") : $"P{netId}";
        return SanitizeDisplayName(fallbackTitle, defaultFallback);
    }

    internal static string TruncateDisplayName(string text, int maxUnits)
    {
        if (string.IsNullOrEmpty(text) || maxUnits <= 0)
            return "";

        int totalUnits = 0;
        foreach (var rune in text.EnumerateRunes())
            totalUnits += DisplayWidth(rune.Value);
        if (totalUnits <= maxUnits)
            return text;

        int budget = Math.Max(1, maxUnits - 1);
        int used = 0;
        var chars = new System.Text.StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            int width = DisplayWidth(rune.Value);
            if (used + width > budget)
                break;
            chars.Append(rune);
            used += width;
        }
        if (chars.Length == 0)
            chars.Append(text.EnumerateRunes().First());
        chars.Append('…');
        return chars.ToString();
    }

    private static int DisplayWidth(int codePoint) =>
        codePoint >= 0x1100 && (
            (codePoint >= 0x1100 && codePoint <= 0x115F) ||
            (codePoint >= 0x2E80 && codePoint <= 0xA4CF) ||
            (codePoint >= 0xAC00 && codePoint <= 0xD7A3) ||
            (codePoint >= 0xF900 && codePoint <= 0xFAFF) ||
            (codePoint >= 0xFE10 && codePoint <= 0xFE6F) ||
            (codePoint >= 0xFF00 && codePoint <= 0xFF60) ||
            (codePoint >= 0xFFE0 && codePoint <= 0xFFE6) ||
            (codePoint >= 0x20000 && codePoint <= 0x3FFFD))
            ? 2
            : 1;

    internal static Dictionary<int, Color> ResolveAccentColors(IReadOnlyDictionary<int, DraftParticipant> players)
    {
        var result = new Dictionary<int, Color>(players.Count);
        var usedCharacters = new HashSet<string>(StringComparer.Ordinal);
        var assigned = new List<Color>(players.Count);

        foreach (int seat in players.Keys.Order())
        {
            var participant = players[seat];
            var character = participant.DisplayCharacter ?? participant.Avatar?.Character;
            string? characterKey = character?.Id?.ToString();

            Color chosen;
            if (character is not null && characterKey is not null && usedCharacters.Add(characterKey))
            {
                chosen = EnsureReadableAccent(character.NameColor);
            }
            else
            {
                chosen = PickDistinctFallback(assigned, seat);
            }

            result[seat] = chosen;
            assigned.Add(chosen);
        }

        return result;
    }

    private static Color EnsureReadableAccent(Color color)
    {
        float luminance = 0.2126f * color.R + 0.7152f * color.G + 0.0722f * color.B;
        if (luminance < 0.34f)
            color = color.Lerp(Colors.White, 0.32f);
        return new Color(color.R, color.G, color.B, 1f);
    }

    private static Color PickDistinctFallback(IReadOnlyList<Color> assigned, int seat)
    {
        Color best = FallbackAccents[Math.Abs(seat) % FallbackAccents.Length];
        float bestDistance = -1f;
        foreach (var candidate in FallbackAccents)
        {
            if (assigned.Count == 0)
                return candidate;
            float minDist = assigned.Min(existing => ColorDistanceSq(existing, candidate));
            if (minDist > bestDistance)
            {
                bestDistance = minDist;
                best = candidate;
            }
        }
        return best;
    }

    private static float ColorDistanceSq(Color a, Color b)
    {
        float dr = a.R - b.R;
        float dg = a.G - b.G;
        float db = a.B - b.B;
        return dr * dr + dg * dg + db * db;
    }

    internal static float ComputeGroupFlowWidth(IReadOnlyList<int> groupCardCounts, float availableWidth,
        float cellWidth, float cardGap, float framePaddingX, float groupGap, out int[] groupColumns,
        int maxGroupsPerRowOverride = 0)
    {
        groupColumns = new int[groupCardCounts.Count];
        if (groupCardCounts.Count == 0)
            return Math.Max(cellWidth, availableWidth);

        float usableWidth = Math.Max(cellWidth + framePaddingX, availableWidth);
        int maxCardsInFrame = Math.Max(1, (int)((usableWidth - framePaddingX + cardGap) / (cellWidth + cardGap)));

        float[] frameWidths = new float[groupCardCounts.Count];
        for (int i = 0; i < groupCardCounts.Count; i++)
        {
            int cols = Math.Clamp(groupCardCounts[i], 1, maxCardsInFrame);
            groupColumns[i] = cols;
            frameWidths[i] = cols * cellWidth + (cols - 1) * cardGap + framePaddingX;
        }

        int maxFramesPerRow = maxGroupsPerRowOverride > 0
            ? maxGroupsPerRowOverride
            : (groupCardCounts.Count <= 4 ? 2 : 3);
        float widestRow = 0f;
        float currentRow = 0f;
        int currentCount = 0;

        foreach (float width in frameWidths)
        {
            float candidate = currentCount == 0 ? width : currentRow + groupGap + width;
            if (currentCount > 0 && (currentCount >= maxFramesPerRow || candidate > usableWidth))
            {
                widestRow = Math.Max(widestRow, currentRow);
                currentRow = width;
                currentCount = 1;
            }
            else
            {
                currentRow = candidate;
                currentCount++;
            }
        }
        widestRow = Math.Max(widestRow, currentRow);

        float minFrameWidth = frameWidths.Min();
        return Math.Clamp(widestRow, minFrameWidth, usableWidth);
    }

    internal static int[] WaitingSeats(int[] active, IReadOnlyDictionary<int, int> confirmed) =>
        active.Where(seat => !confirmed.ContainsKey(seat)).ToArray();

    internal static string StatusSummary(int round, int[] active, IReadOnlyDictionary<int, int> confirmed,
        bool pending, bool redraft)
    {
        var parts = new List<string>(4);
        if (redraft)
            parts.Add(Local("断线重选", "斷線重選", "Redraft"));
        string roundLabel = RoundLabel(round);
        if (roundLabel.Length > 0)
            parts.Add(roundLabel);
        int voted = active.Count(confirmed.ContainsKey);
        parts.Add($"{Local("已选", "已選", "Picked")} {voted}/{active.Length}");
        if (pending)
            parts.Add(Local("发送中…", "傳送中…", "Sending…"));
        return string.Join(" · ", parts);
    }

    internal static string Progress(int round, int seconds, int[] active,
        IReadOnlyDictionary<int, int> confirmed, Func<int, string> label, bool pending, bool redraft)
    {
        var parts = new List<string>();
        if (redraft)
            parts.Add(Local("断线重选", "斷線重選", "Redraft"));
        var title = Round(round, seconds);
        if (title.Length > 0)
            parts.Add(title);
        int[] waiting = WaitingSeats(active, confirmed);
        parts.Add($"{Local("已投票", "已投票", "Voted")} {active.Length - waiting.Length}/{active.Length}");
        if (pending)
            parts.Add(Local("发送中", "傳送中", "Sending"));
        if (waiting.Length > 0)
        {
            string names = string.Join(" / ", waiting.Take(3).Select(label));
            string rest = waiting.Length > 3 ? $" +{waiting.Length - 3}" : "";
            parts.Add($"{Local("等待", "等待", "Waiting for")} {names}{rest}");
        }
        return string.Join("  ·  ", parts);
    }

    internal static int Columns(int count, int capacity, int visibleRows)
    {
        capacity = Math.Max(1, capacity);
        if (count < 1 || visibleRows < 2)
            return capacity;
        int rows = (count + capacity - 1) / capacity;
        return (count + rows - 1) / rows;
    }

    internal static string RoundLabel(int zeroBasedRound)
    {
        int number = zeroBasedRound + 1;
        return number == 1 ? "" : LocManager.Instance?.Language switch
        {
            "zhs" => $"第 {number} 轮",
            "zht" => $"第 {number} 輪",
            _ => $"Round {number}"
        };
    }

    internal static string Round(int zeroBasedRound, int seconds)
    {
        string round = RoundLabel(zeroBasedRound);
        string timer = seconds >= 0 ? $"{seconds}s" : "";
        return string.Join("  ·  ", new[] { round, timer }.Where(text => text.Length > 0));
    }
}
