namespace SharedRewardRps.Config;

// Gameplay settings frozen for one reward session. Simulated players are local to solo mode.
internal sealed record RuntimeConfigSnapshot(
    bool Enabled,
    bool EnableSharedCards,
    bool EnableSharedRelics,
    bool AllowCrossClassCards,
    LoserBehavior LoserBehavior,
    int PickTimeoutSeconds,
    bool RedistributeDisconnected = false)
{
    internal static RuntimeConfigSnapshot From(ModSettingsModel model) => new(
        model.Enabled, model.EnableSharedCards, model.EnableSharedRelics,
        model.AllowCrossClassCards, model.LoserBehavior, model.PickTimeoutSeconds, model.RedistributeDisconnected);
}
