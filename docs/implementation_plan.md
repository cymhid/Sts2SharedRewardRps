# 《杀戮尖塔2》联机共享奖励与猜拳 Mod 实现计划（v1.0 定稿 / 基于 RitsuLib）

> **目标游戏版本**：优先适配 Steam **测试版 `public-beta`（当前本地 `v0.114.0`）**，同时兼顾**正式版分支（如 `v0.113.x`）**的防御式兼容（`.NET 9.0` / Godot 4.5+）  
> **本地游戏路径**：`D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2`（Steam `BetaKey = public-beta`）  
> **本地核心文档**：`D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\sts2.xml`  
> **本地 RitsuLib 路径**：`D:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3747602295`（`STS2-RitsuLib` `v0.6.16`，已内置 `compat/0.114.0` 与完整 XML 文档）  
> **拟建项目路径**：`C:\Users\Administrator\.gemini\antigravity\scratch\Sts2SharedRewardRps`（纯 C# DLL Mod，无需 Godot 编辑器打包 `.pck`）

---

## 1. 已确认的产品范围与规则（v1.0 锁定）

| 维度 | 最终确认方案 |
| :--- | :--- |
| **覆盖范围** | **战斗后卡牌奖励**（普通/精英/Boss 战后选牌）+ **战斗/精英遗物奖励**（`RelicReward`），两者各自可独立开关 |
| **排除范围（v1.0）** | **不包含先古事件（`AncientEventModel`）**；**不干涉原版宝箱房**（避免与原版及 `Relic RPS` 冲突） |
| **多遗物特例规则** | **共有基础槽位进公共池一起抢，额外专属槽位归个人独立领取**（例如 2 人精英掉 1 个和 2 个遗物：每人第 1 个合并成 2 选 1 的公共池，多出来的第 2 个保留为该玩家的独立个人遗物奖励） |
| **猜拳机制与表现** | 直接复用原版宝箱房的**自动随机猜拳判定与手部动画**（`RelicPickingResult.GenerateRelicFight` + `NHandImage` / `NHandImageCollection`） |
| **跨职业选牌** | 默认**允许跨职业选队友池子里的牌**，配置项可关闭（关闭后仅允许选本职业/无色牌） |
| **猜拳输家处理** | 配置项二选一：<br>1. **`RePick`（默认）**：赢家拿走目标奖励，输家进入下一轮从剩余池子里继续选（或选择跳过）<br>2. **`AutoAssign`（原版宝箱模式）**：一轮定胜负，赢家拿走目标，输家按原版 `ConsolationPrize` 逻辑自动随机分配到剩余项 |
| **框架选型** | **强依赖 `STS2-RitsuLib`（`v0.6.16+`）**，直接使用其 Sidecar 联机通道、独立 RunRng、ModSettings 设置面板、ModPatcher、生命周期与数据持久化 |

---

## 2. 技术架构：原生 `sts2.dll` × `STS2-RitsuLib` 深度协同

本 Mod 的核心工程难题有四个：**自定义联机协议不炸原生序列化**、**猜拳随机不污染原版 RNG**、**奖励发放不触发 Checksum 脱节**、**复用原版宝箱房手部动画**。通过 `sts2.dll` + `STS2-RitsuLib` 可以非常优雅地全部解决：

| 层次 | 选用组件 | 具体 API / 作用 |
| :--- | :--- | :--- |
| **猜拳核心判定** | 原版 `sts2.dll` | `MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult.GenerateRelicFight(...)`，原生支持多人混战、平局加赛与 `OnlyOnePlayerVoted` / `FoughtOver` / `ConsolationPrize` / `Skipped` 语义 |
| **猜拳手部动画** | 原版 `sts2.dll` | `MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic`：`NHandImage`（`AnimateIn` / `SetPointingPosition` / `DoFightMove` / `DoLoseShake` / `GrabRelic` / `SetSkipped` / `AnimateAway`）、`NHandImageCollection`、`NTreasureRoomRelicCollection` |
| **联机投票与配置同步** | `STS2-RitsuLib` | `STS2RitsuLib.Networking.Sidecar`（`RitsuLibSidecar` / `RitsuLibSidecarBus` / `IRitsuLibSidecarMessageCodec<T>` / `RitsuLibSidecarHighLevelSend` / `RitsuLibSidecarRequiredCapabilities`）：走原生传输层旁路信封，**完全不修改原版 `INetMessage` 类型 ID 表**，并自带能力握手校验（确保全队装了本 Mod 且版本匹配） |
| **确定性状态变更** | `STS2-RitsuLib` + 原版 | `STS2RitsuLib.Networking.ManagedActions`（`RitsuLibManagedNetActions`）或原版正规奖励/加牌/加遗物同步入口，保证全员 `ChecksumTracker` 严格一致；调试期可用 RitsuLib 内置 `StateDivergenceDiagnosticsPanel` 直接定位脱节 |
| **独立猜拳随机流** | `STS2-RitsuLib` | `RitsuLibFramework.GetModRunRng(runState, ModId, "shared_rps")`（`ModRunRngRegistry`）：每局独立持久化 RNG 流，**绝不消耗原版 `RunState.Rng`**，且支持局内存档恢复 |
| **配置与设置 UI** | `STS2-RitsuLib` | `RitsuLibFramework.RegisterModSettings(...)` + `ModSettingsPageBuilder` + `RitsuLibFramework.GetDataStore(ModId)`：自动接入游戏内 RitsuLib 模组设置菜单与原子持久化，无需自研 UI 或反射 `ModConfig` |
| **补丁与生命周期** | `STS2-RitsuLib` | `RitsuLibFramework.CreatePatcher(...)` / `ApplyRequiredPatcher(...)`；`RitsuLibFramework.SubscribeLifecycle<CombatVictoryEvent / RoomExitedEvent / RewardsScreenContinuingEvent>` |
| **轻量 UI 辅助** | `STS2-RitsuLib` | `STS2RitsuLib.Ui.Overlay.RitsuOverlayHost`、`STS2RitsuLib.Ui.Toast.RitsuToastHost`（用于承载共享选择层和队友投票/触发猜拳状态提示） |

---

## 3. 核心业务流程与状态机设计

```mermaid
flowchart TD
    A["战斗胜利 -> RewardsCmd.OfferForRoomEnd / NRewardsScreen"] --> B{"联机模式（或开启单人AI测试）?"}
    B -- 否 --> Z["走原版个人奖励流程"]
    B -- 是 --> C["保留金币、药水、个人额外遗物槽位独立领取"]
    C --> D["按槽位拆分共有遗物池 / 合并全员卡牌奖励池"]
    D --> E["在奖励界面展示「共享遗物」/「共享卡牌」入口"]
    E --> F["打开共享选择界面（显示合并池 + 来源角色标记 + 队友实时状态）"]
    F --> G["本地投票或跳过 -> 通过 RitsuLibSidecar 广播选定索引"]
    G --> H{"所有未决玩家均已投票 / 跳过 / 超时?"}
    H -- 否 --> G
    H -- 是 --> I["收集同目标投票者列表"]
    I --> J{"目标是否多人撞车?"}
    J -- 仅1人 --> K["播放原版手部抓取动画并结算归属"]
    J -- 多人撞车 --> L["使用 ModRunRng('shared_rps') 调用 GenerateRelicFight"]
    L --> M["在目标遗物/卡牌坐标上播放原版 NHandImage 猜拳动画"]
    M --> N{"房主配置 LoserBehavior?"}
    N -- "RePick（剩余重选）" --> O["胜者拿走并移出池子，败者进入下一轮重选/跳过"]
    O --> G
    N -- "AutoAssign（原版宝箱模式）" --> P["胜者拿走目标，败者按 ConsolationPrize 随机分得剩余项"]
    K --> Q["全员结算完毕 -> 正规同步接口发放卡牌/遗物，关闭共享层"]
    P --> Q
```

### 3.1 多遗物槽位拆分规则（已按确认方案细化）
设当前参战存活玩家为 $P_1, P_2, \dots, P_n$，每位玩家在本场战斗结算生成的 `RelicReward` 列表长度为 $k_i$：
1. 计算全员共有基础槽位数：$k_{\text{shared}} = \min(k_1, k_2, \dots, k_n)$。
   * 若 $k_{\text{shared}} = 0$（例如只有部分玩家触发了特殊遗物掉落，普通玩家未掉遗物）：不触发共享遗物池，全部按原版个人领取。
   * 若 $k_{\text{shared}} \ge 1$（典型如全员打完精英各掉 1 个遗物，$k_{\text{shared}} = 1$）：
     * 每位玩家的前 $k_{\text{shared}}$ 个 `RelicReward` 合并为 $k_{\text{shared}}$ 批共享遗物池（每批正好 $n$ 个遗物对应 $n$ 位玩家）。
     * 每位玩家超出 $k_{\text{shared}}$ 的第 $k_{\text{shared}}+1 \dots k_i$ 个遗物（例如黑星额外掉落的专属遗物），**保留在原版奖励列表中归该玩家个人独立领取**。
2. 这种设计的优势：每个共享遗物池永远严格满足 **「$n$ 个遗物对应 $n$ 位玩家」**，与原版宝箱房的 $1:1$ 数学前提完全一致，无论 `RePick` 还是 `AutoAssign` 都不会出现池子不够分或某人拿两次的边界 Bug。

### 3.2 卡牌共享池规则
1. **池子构建**：汇总全员本场战斗的 `CardReward`（每人默认 3 张，受问题牌/遗物影响可能为 $2 \sim 4$ 张），合并为一个带稳定索引 `0 .. M-1` 的有序列表（按玩家顺序 + 卡牌顺序确定性排列），每张卡记录 `OwnerNetId` / `OwnerCharacter`。
2. **UI 布局**：
   * 卡片以自适应多行网格展示（每行建议最多 5~6 张，超出可垂直滚动），避免 4 人 × 4 张 = 16 张卡挤出屏幕。
   * 每张卡顶部显示「原属玩家角色徽章/名称」，已选定的队友头像/光标提示实时显示在对应卡牌旁。
3. **跨职业开关（`AllowCrossClassCards`）**：
   * `true`（默认）：所有卡牌皆可选。
   * `false`：仅允许选择与自身角色卡池相同或无色/中立牌，其余卡牌置灰不可点（仍可查看队友卡池）。
4. **跳过与替代选项（`CardRewardAlternative`）**：
   * 所有玩家均可点击「跳过」退出当前共享选牌。
   * 若某玩家拥有特殊替代项（如唱歌碗加血等），在界面底部保留其个人替代按钮；点击后视为放弃抢牌并执行其个人替代效果，向 Sidecar 广播 `Skipped`。
5. **原版手部猜拳动画适配（`RpsAnimationAdapter`）**：
   * 复刻原版宝箱房流程：将参与撞车的玩家 `NHandImage` 挂载到共享选牌界面顶层容器，调用 `SetPointingPosition(cardCenterGlobalPos)` 将多只手指向同一张目标卡牌，依次播放 `DoFightMove`（摇三下出拳，平局重摇）、`DoLoseShake` 与胜者抓取动效。
   * 若在 `AutoAssign` 模式下输家分配到剩余卡牌，由于卡牌池数量大于玩家数（例如 2 人共 6 张卡），在未被人选中的剩余卡牌中（若关闭跨职业则限定在合法子集中）使用确定性 `ModRunRng` 随机挑选一张作为 `ConsolationPrize` 发给输家。

### 3.3 联机同步与房主权威设计
* **能力握手（`RitsuLibSidecarRequiredCapabilities`）**：声明本 Mod 能力 ID（如 `shared_reward_rps:v1`），若房间内有人未装本 Mod 或主版本不一致，进入联机时自动弹出明确提示并安全降级/阻止脱节。
* **房主配置广播**：房主在进入 Run / 每次开启共享奖励会话前，通过 Sidecar 广播 `ConfigSyncMessage`（仅包含影响玩法的配置：`Enabled`、`EnableSharedCards`、`EnableSharedRelics`、`AllowCrossClassCards`、`LoserBehavior`、`PickTimeoutSeconds`），所有客户端在当前局内强制采用房主下发的配置快照。
* **确定性奖励内容校验**：
  * 首选核验 `sts2.dll` 中每个客户端是否已确定性生成了所有玩家的 `CardReward` / `RelicReward`；
  * 若某个分支仅在本地玩家生成，则由各客户端在打开奖励前通过 Sidecar 广播各自生成的 `ModelId` 列表（极轻量的 `ModelId` + 升级次数 + 附魔状态结构体），由房主汇总编号后广播 `PoolReadyMessage`，确保全员看到的共享池顺序与卡面 100% 比特级一致。
* **防卡死机制**：监听 `RoomExitedEvent`、断线事件与超时计时器；掉线或超时玩家自动补发 `Skipped` 投票，避免全队死锁在结算界面。

---

## 4. 配置项清单（通过 `RitsuLib` 原生设置页暴露）

| 配置键 | 类型 | 默认值 | 是否房主同步 | 说明 |
| :--- | :---: | :---: | :---: | :--- |
| `Enabled` | `bool` | `true` | 是 | Mod 总开关 |
| `EnableSharedCards` | `bool` | `true` | 是 | 战斗后卡牌奖励启用共享池 + 猜拳 |
| `EnableSharedRelics` | `bool` | `true` | 是 | 战斗/精英遗物奖励（共有槽位）启用共享池 + 猜拳 |
| `AllowCrossClassCards` | `bool` | `true` | 是 | 允许跨职业选队友池子里的牌 |
| `LoserBehavior` | `enum` | `RePick` | 是 | `RePick`（剩余重选/跳过） / `AutoAssign`（原版宝箱随机分配剩余） |
| `PickTimeoutSeconds` | `int` | `0` | 是 | 单轮投票超时秒数（`0` = 不限时，`15~120` 秒可选，超时自动跳过） |
| `SoloDebugAiPlayers` | `int` | `0` | 否（仅本地） | 单人调试用：模拟 `1~3` 名 AI 队友与自己一起选牌/抢遗物 |

---

## 5. 工程配置与项目结构

### 5.1 `.csproj` 关键配置模板
直接引用本地 `STS2-RitsuLib` 提供的 `RitsuLib.References.props`，自动绑定 `v0.114.0` 的全部 5 个 RitsuLib 程序集（`Private="False"`）：

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AssemblyName>SharedRewardRps</AssemblyName>
    <RitsuLibReferenceTarget>0.114.0</RitsuLibReferenceTarget>
    <Sts2GameDir>D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2</Sts2GameDir>
    <RitsuLibDir>D:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3747602295</RitsuLibDir>
  </PropertyGroup>

  <Import Project="$(RitsuLibDir)\RitsuLib.References.props" />

  <ItemGroup>
    <Reference Include="sts2" HintPath="$(Sts2GameDir)\data_sts2_windows_x86_64\sts2.dll" Private="False" />
    <Reference Include="0Harmony" HintPath="$(Sts2GameDir)\data_sts2_windows_x86_64\0Harmony.dll" Private="False" />
    <Reference Include="GodotSharp" HintPath="$(Sts2GameDir)\data_sts2_windows_x86_64\GodotSharp.dll" Private="False" />
  </ItemGroup>
</Project>
```

### 5.2 `SharedRewardRps.json`（Manifest）
```json
{
  "id": "SharedRewardRps",
  "name": "Shared Reward RPS",
  "author": "YourName",
  "description": "Multiplayer shared card and relic reward pools with vanilla rock-paper-scissors showdown animations.",
  "version": "1.0.0",
  "min_game_version": "0.113.0",
  "has_pck": false,
  "has_dll": true,
  "dependencies": ["STS2-RitsuLib"],
  "affects_gameplay": true
}
```

### 5.2.1 双分支适配策略（优先测试版 `public-beta` `v0.114.0`，兼顾正式版 `v0.113.x`）
* 已核验本地 `STS2-RitsuLib` 的 `compat/0.113.0` 与 `compat/0.114.0` 公开 API 成员表完全一致（9,516 项零差异），说明通过 RitsuLib 层调用的联机 Sidecar、RunRng、Settings、Lifecycle 与 Patcher 天然跨双分支兼容。
* 对直接调用或 Harmony Patch 原版 `sts2.dll` 的热点（如 `TreasureRoomRelicSynchronizer`、`NHandImage`、`RewardsCmd`、`RewardsSet`、`NRewardsScreen`、`NCardRewardSelectionScreen`）：
  * 以当前本地 **测试版 `public-beta`（`v0.114.0`）** 为 P0 基准开发并实测通过；
  * 将版本敏感的反射/方法绑定统一封装进 `src/Compat/Sts2ApiCompat.cs`，优先解析 `0.114.0` 签名并提供 `0.113.x` 回退签名或安全降级日志，避免正式版因单个重载变更直接崩溃。

### 5.3 推荐目录结构
```text
Sts2SharedRewardRps/
├── SharedRewardRps.csproj
├── SharedRewardRps.json
├── src/
│   ├── ModEntry.cs                         # [ModInitializer]，初始化 ModPatcher、Settings、Sidecar、Lifecycle
│   ├── Config/
│   │   ├── ModSettingsModel.cs             # 配置数据结构（通过 RitsuLibFramework.GetDataStore 持久化）
│   │   ├── ModSettingsRegistration.cs      # RitsuLibFramework.RegisterModSettings 页面注册
│   │   └── RuntimeConfigSnapshot.cs        # 当前局生效的配置快照（联机时由房主覆盖）
│   ├── Net/
│   │   ├── SidecarProtocol.cs              # Sidecar Opcodes、Codec、RequiredCapabilities 注册
│   │   ├── SidecarMessages.cs              # ConfigSync / PoolSubmit / PoolReady / Vote / RoundResolved
│   │   └── SharedDraftSession.cs           # 核心状态机（多轮投票、确定性 RPS、RePick/AutoAssign、AI 模拟）
│   ├── Patches/
│   │   ├── RewardsInterceptPatches.cs      # 拦截 RewardsCmd / RewardsSet / NRewardsScreen，拆分共有/专属槽位
│   │   └── RewardAwardExecutor.cs          # 经由正规同步接口发放最终卡牌/遗物并维护 Checksum
│   └── UI/
│       ├── RpsAnimationAdapter.cs          # 复用原版 NHandImage / NHandImageCollection 在任意目标位置播放猜拳
│       ├── SharedRelicDraftOverlay.cs      # 共享遗物界面（复用 NTreasureRoomRelicCollection 或自定义宿主）
│       └── SharedCardDraftOverlay.cs       # 共享选牌网格界面（来源徽章、跨职业过滤、队友选定状态、替代按钮）
└── scripts/
    └── deploy.ps1                          # dotnet build + 复制 SharedRewardRps.dll / .json 到游戏 mods/SharedRewardRps/
```

---

## 6. 给后续执行阶段（含交由 GPT 开发）的实施路线与避坑清单

> [!TIP]
> **执行前置条件**：当前本机仅安装了 `.NET 8/10 Runtime`，开始编译前需要先安装 **`.NET 9.0 SDK`**（如 `winget install Microsoft.DotNet.SDK.9`），并建议安装 `ilspycmd`（`dotnet tool install -g ilspycmd`）用于精确查阅 `sts2.dll` 与 `STS2-RitsuLib.Runtime.dll` 的方法体。

### 分阶段里程碑
1. **M1 — 反编译核验 + 最小可加载骨架**
   * 用 `ilspycmd` 核验以下 5 个关键类的方法体（切勿凭猜测写 Patch）：
     * `MegaCrit.Sts2.Core.Multiplayer.Game.TreasureRoomRelicSynchronizer`
     * `MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic.NTreasureRoomRelicCollection` & `NHandImageCollection` & `NHandImage`
     * `MegaCrit.Sts2.Core.Entities.TreasureRelicPicking.RelicPickingResult`
     * `MegaCrit.Sts2.Core.Commands.RewardsCmd` & `MegaCrit.Sts2.Core.Rewards.RewardsSet` & `RewardsSetSynchronizer`
     * `STS2RitsuLib.Networking.Sidecar` 的消息绑定、发送与主线程派发（注意 `IRitsuLibSidecarSyncProcessor<T>` 默认可能运行在接收线程，操作 Godot 节点必须切回主线程 `Callable.From(...).CallDeferred()`）。
   * 搭好 `.csproj`、`SharedRewardRps.json`、`ModEntry.cs` 与 `ModSettingsRegistration.cs`，部署到 `mods/SharedRewardRps/` 验证游戏内设置页成功渲染且日志无报错。
2. **M2 — `SharedDraftSession` 核心状态机 + 共享遗物奖励闭环**
   * 实现单人 `SoloDebugAiPlayers` 模拟与多人 Sidecar 投票同步，先打通精英战共有遗物槽位拆分 + 额外槽位归个人 + 原版猜拳动画 + `RePick` / `AutoAssign` 两种模式。
3. **M3 — 共享卡牌奖励网格 UI + 卡牌原版手部猜拳动画**
   * 合并全员卡牌奖励、渲染来源角色标记与跨职业过滤、接入 `RpsAnimationAdapter` 在目标卡牌上方播放原版猜拳，并正确处理跳过与 `CardRewardAlternative`。
4. **M4 — 联机实测与防脱节加固**
   * 重点测试：2~4 人联机连续战斗/精英战、平局连猜多次、中途有队友跳过/超时、带有黑星等额外遗物、保存并重进（Save & Reload）、跨职业卡牌在战斗中实际打出与存档序列化，结合 RitsuLib 的 `StateDivergenceDiagnosticsPanel` 确认零 Checksum 报错。

### 必看避坑点
1. **线程安全**：Sidecar 收包回调若在网络线程触发，**严禁直接操作 Godot `Node` / `Control`**，必须统一转发到 Godot 主线程。
2. **不要直接改写 `RunState.Rng`**：猜拳全部走 `RitsuLibFramework.GetModRunRng(...)`，防止破坏原版随机数序列。
3. **不要直接绕过同步层往 `Deck` / `Relics` 里 `Add`**：必须核验原版 `CardReward.OnSelect` / `RelicReward.OnSelect` / `RewardsSetSynchronizer` 或 `RitsuLibManagedNetActions` 的调用链，确保所有端按相同顺序更新模型并保持 Checksum 同步。
4. **节点生命周期清理**：`RoomExitedEvent` 或退回主菜单时，务必销毁/重置未完成的共享会话和挂起的 `NHandImage` 节点，避免下一场战斗内存泄漏或残留覆盖层。
