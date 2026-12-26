using STS2RitsuLib;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Utils.Persistence;
using static STS2RitsuLib.Settings.ModSettingsText;

namespace SharedRewardRps.Config;

internal static class ModSettingsRegistration
{
    private const string DataKey = "settings";
    // The first slider position is unlimited, followed by every whole second from 15 to 120.
    private const int TimeoutOffset = ModSettingsModel.MinTimeout - 1;

    internal static ModSettingsModel Local =>
        RitsuLibFramework.GetDataStore(ModEntry.ModId).Get<ModSettingsModel>(DataKey);

    internal static void Register()
    {
        var store = RitsuLibFramework.GetDataStore(ModEntry.ModId);
        using (store.BeginRegistrationScope())
        {
            store.Register<ModSettingsModel>(DataKey, "settings.json", SaveScope.Global,
                syncToCloud: false, autoCreateIfMissing: true);
        }
        RitsuLibFramework.RegisterModSettings(ModEntry.ModId, ConfigurePage);
    }

    private static void ConfigurePage(ModSettingsPageBuilder page)
    {
        page.WithTitle(Literal("共享奖励猜拳 / Shared Reward RPS"))
            .AddSection("gameplay", section =>
            {
                section.WithTitle(Literal("玩法设置 / Gameplay"))
                    .AddToggle(nameof(ModSettingsModel.Enabled), Literal("启用模组 / Enable mod"),
                        Bind(m => m.Enabled, (m, v) => m.Enabled = v))
                    .AddToggle(nameof(ModSettingsModel.EnableSharedCards), Literal("共享战后卡牌 / Share post-combat cards"),
                        Bind(m => m.EnableSharedCards, (m, v) => m.EnableSharedCards = v))
                    .AddToggle(nameof(ModSettingsModel.EnableSharedRelics), Literal("共享基础遗物槽 / Share common relic slots"),
                        Bind(m => m.EnableSharedRelics, (m, v) => m.EnableSharedRelics = v))
                    .AddToggle(nameof(ModSettingsModel.AllowCrossClassCards), Literal("允许跨职业选牌 / Allow cross-class cards"),
                        Bind(m => m.AllowCrossClassCards, (m, v) => m.AllowCrossClassCards = v))
                    .AddToggle(nameof(ModSettingsModel.RedistributeDisconnected), Literal("断线赢家的奖励重新投票 / Redraft on winner disconnect"),
                        Bind(m => m.RedistributeDisconnected, (m, v) => m.RedistributeDisconnected = v))
                    .AddChoice(nameof(ModSettingsModel.AnimationSpeed), Literal("本机猜拳动画 / Local animation speed"),
                        Bind(m => m.AnimationSpeed, (m, v) => m.AnimationSpeed = v),
                        [
                            new(PlaybackSpeed.Normal, Literal("正常 / Normal")),
                            new(PlaybackSpeed.Fast, Literal("两倍速 / 2×")),
                            new(PlaybackSpeed.Instant, Literal("直接显示结果 / Instant"))
                        ])
                    .AddChoice(nameof(ModSettingsModel.CardPoolLayout), Literal("本机卡牌排布 / Local card layout"),
                        Bind(m => m.CardPoolLayout, (m, v) => m.CardPoolLayout = v),
                        [
                            new(CardPoolLayout.TwoPerRow, Literal("每行两人（紧凑） / 2 players per row (Compact)")),
                            new(CardPoolLayout.OnePerRow, Literal("每行一人（大卡） / 1 player per row (Large)"))
                        ],
                        description: Literal("仅影响本机界面，联机时可各自设置 / Local display only; each player can choose independently."))
                    .AddChoice(nameof(ModSettingsModel.LoserBehavior), Literal("猜拳输家 / Losing players"),
                        Bind(m => m.LoserBehavior, (m, v) => m.LoserBehavior = v),
                        [
                            new(LoserBehavior.RePick, Literal("重选或跳过 / Pick again or skip")),
                            new(LoserBehavior.AutoAssign, Literal("随机分配剩余项 / Assign a remaining reward"))
                        ])
                    .AddIntSlider(nameof(ModSettingsModel.PickTimeoutSeconds), Literal("每轮投票时限 / Vote timeout"),
                        Bind(m => Math.Max(0, m.PickTimeoutSeconds - TimeoutOffset),
                            (m, tick) => m.PickTimeoutSeconds = SecondsAt(tick)),
                        0, ModSettingsModel.MaxTimeout - TimeoutOffset,
                        valueFormatter: tick => tick == 0 ? "不限时 / Unlimited" : $"{SecondsAt(tick)} 秒 / s",
                        description: Literal("超时自动跳过 / Skip when time expires."));
            })
            .AddSection("debug", section =>
            {
                section.WithTitle(Literal("单人调试 / Solo debugging"))
                    .AddIntSlider(nameof(ModSettingsModel.SoloDebugAiPlayers), Literal("模拟队友数 / Simulated teammates"),
                        Bind(m => m.SoloDebugAiPlayers, (m, v) => m.SoloDebugAiPlayers = v),
                        0, ModSettingsModel.MaxAiPlayers,
                        description: Literal("0 关闭，仅单人生效 / 0 disables simulation. Solo play only."));
            });
    }

    private static int SecondsAt(int tick) => tick == 0 ? 0 : tick + TimeoutOffset;

    private static IModSettingsValueBinding<T> Bind<T>(Func<ModSettingsModel, T> read, Action<ModSettingsModel, T> write) =>
        ModSettingsBindings.Global(ModEntry.ModId, DataKey, read, write);
}
