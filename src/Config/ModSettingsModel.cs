using System.Text.Json.Serialization;

namespace SharedRewardRps.Config;

[JsonConverter(typeof(JsonStringEnumConverter<LoserBehavior>))]
public enum LoserBehavior
{
    RePick,
    AutoAssign
}

[JsonConverter(typeof(JsonStringEnumConverter<PlaybackSpeed>))]
public enum PlaybackSpeed { Normal, Fast, Instant }

[JsonConverter(typeof(JsonStringEnumConverter<CardPoolLayout>))]
public enum CardPoolLayout
{
    TwoPerRow,
    OnePerRow
}

public sealed class ModSettingsModel
{
    internal const int MinTimeout = 15;
    internal const int MaxTimeout = 120;
    internal const int MaxAiPlayers = 3;

    private int _pickTimeoutSeconds;
    private int _soloDebugAiPlayers;
    private LoserBehavior _loserBehavior;
    private CardPoolLayout _cardPoolLayout = CardPoolLayout.TwoPerRow;

    public bool Enabled { get; set; } = true;
    public bool EnableSharedCards { get; set; } = true;
    public bool EnableSharedRelics { get; set; } = true;
    public bool AllowCrossClassCards { get; set; } = true;

    public bool RedistributeDisconnected { get; set; }
    public PlaybackSpeed AnimationSpeed { get; set; } = PlaybackSpeed.Normal;

    public CardPoolLayout CardPoolLayout
    {
        get => _cardPoolLayout;
        set => _cardPoolLayout = value == CardPoolLayout.OnePerRow ? value : CardPoolLayout.TwoPerRow;
    }

    public LoserBehavior LoserBehavior
    {
        get => _loserBehavior;
        set => _loserBehavior = value == LoserBehavior.AutoAssign ? value : LoserBehavior.RePick;
    }

    public int PickTimeoutSeconds
    {
        get => _pickTimeoutSeconds;
        set => _pickTimeoutSeconds = value <= 0 ? 0 : Math.Clamp(value, MinTimeout, MaxTimeout);
    }

    public int SoloDebugAiPlayers
    {
        get => _soloDebugAiPlayers;
        set => _soloDebugAiPlayers = Math.Clamp(value, 0, MaxAiPlayers);
    }
}
