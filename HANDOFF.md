# Shared Reward RPS 1.2.1 交接说明

本版基于 1.1.0 持续演进。玩家安装包在交接压缩包的 `release/` 目录中，源码位于 `repo/`。旧里程碑报告、提示词、计划和开发笔记保留为历史资料，当前构建与验收以本文件为准。

## 构建与测试

在 `repo` 下使用 .NET 9 SDK。项目（`SharedRewardRps.csproj`、`tests/Native/Native.csproj`）及脚本（`scripts/deploy.ps1`、`scripts/package.ps1`、`scripts/package.py`）均已自动探测本机 Steam 注册表与游戏库目录，也可通过 MSBuild 属性 `Sts2GameDir` 和 `RitsuLibDir` 显式指定。游戏目录下需要 `data_sts2_windows_x86_64`，依赖目录下需要 `RitsuLib.References.props`。

```powershell
dotnet build SharedRewardRps.csproj -c Release -p:NuGetAudit=false
dotnet build SharedRewardRps.csproj -c Compat -p:RitsuLibReferenceTarget=0.113.0 -p:NuGetAudit=false
$env:CHECK_WAIT = '1'
dotnet run -c Release --project tests/Native/Native.csproj -p:NuGetAudit=false
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/package.ps1
```

最后一条命令只在 `dist/` 中生成玩家安装包与项目交接包，不会直接改动游戏目录。需要部署到本机游戏时运行 `scripts/deploy.ps1`（自动识别 Steam 目录并在游戏运行时拒绝覆盖）。测试程序检查游戏程序集哈希，只在内存副本中替换依赖 Godot 的日志、热键初始化，并用本地记录器模拟网络，不会修改游戏文件。`CHECK_WAIT=1` 额外运行 27 秒断路场景，默认只运行快速测试。

## 核心约定

1. Sidecar 能力为 `shared_reward_rps:v6`，受管动作名称为 `award-shared-rewards-v6`。每个房间的卡牌、遗物分别协商。各端按相同座位顺序构池，初始遗物限制以及卡牌来源遗物标记（升级/附魔归属、银坩埚/丝绒发辫激活状态）均进入摘要指纹，防止不同步。
2. 客机每秒报告当前槽位、轮次和重选序号。房主可补发开票与已确认投票。动画结束先发 `RoundAck`，所有轮次结束后通过 `PrepareCommit` 和 `CommitReady` 完成最终确认。不能显示界面的活跃玩家请求取消。旁观者无需创建覆盖层。
3. 初始配置等待 25 秒，准备阶段房主等待 15 秒。收到配置后，最终确认前持续 20 秒收不到房主响应会退出本次共享。正常不限时投票不受影响。最终确认等待 10 秒，房主在确认阶段中止时还会尝试发送空受管计划，通知已确认的客机。
4. 开启断线重选时，若赢家在提交前断开，从其最早获奖槽位开始重选该类别后续池，重建遗物禁选集合。旧代的票与确认无效。断线者原有票按跳过处理，重新加入的异常情况可能回退个人奖励。
5. 实际领取沿用游戏原生遗物和卡牌命令。卡牌预览（`PreviewFor`）与实际提交（`ApplyForCommit`）统一走 `CardDraftPool.AdjustCard`：全部 9 个升级/附魔类选牌遗物（`FrozenEgg` / `MoltenEgg` / `ToxicEgg` / `LavaLamp` / `SilverCrucible` / `FresnelLens` / `Glitter` / `SilkenTress` / `WingCharm`）按实际领取者双向隔离——跨玩家领取时剥离非本人遗物附加的升级/附魔（保留自然 Act 升级），再按领取者 `Relics` 持有顺序应用其生效中的遗物效果（三蛋提交期交由原生 `CardPileCmd.Add`）。
6. 对象池卫生（关键）：严禁修改 `NCard.CardHighlight.Visible`（原版 `NCardHighlight` 仅以 shader `width` 控显隐，`OnReturnedFromPool()` 不重置 `Visible`）；所有从 `NodePool<NGridCardHolder>` 借出的节点在清池与关闭 overlay 时必须解绑 `holder` 与 `Hitbox` 全部 C# 事件、恢复 `FocusMode`、清理悬停提示、`RemoveChild` 并经 `QueueFreeSafely()` 归还，且先于外层分框容器释放。
7. UI 展示约定：横幅下移至 `OffsetTop=100..262` 避开 `NTopBar`；状态栏（`222..262`）使用 `PlatformUtil.GetPlayerNameRaw` 显示 Steam 昵称与 20×20 角色头像（按中英文显示宽度截断，最多 4 个 + `+N`）；抢牌界面按 `OwnerSeat` 构建主题色圆角分框（同职业自动错开高对比色），无单卡来源角标，并支持本机设置 `CardPoolLayout` 切换「每行两人（紧凑，0.64 缩放）」或「每行一人（大卡，0.92 缩放，单列齐宽堆叠）」（仅本机生效，不进入 `RuntimeConfigSnapshot`）；已认领奖励以居中暗底胶囊印章显示赢家头像与 Steam 昵称。
8. 自动补偿使用原版 `StableShuffle`，再为受限输家找最大匹配。猜拳沿用独立模组随机流和最多四次展示平局的规则。动画速度仅影响本机展示。

## 已验证范围

本机游戏 `v0.115.0`（提交 `5b7e59a8`）、`RitsuLib 0.6.23`。`Release` 使用 `0.114.0` 引用，`Compat` 使用 `0.113.0` 引用，两个构建均 0 警告 0 错误。清单沿用 `0.113.0` 下限，不能据此推断旧游戏版本已通过实机验证。

- 2 至 16 人、两种输家模式共 3,000 个模拟会话；1,500 组与原版猜拳赢家和展示出拳对照；100 组四人补偿顺序对照。
- 512 种三名输家与三件奖品的可选关系逐一对照穷举解；200 个单人种子验证联机限定卡过滤。
- 全部 9 个升级/附魔遗物（含受损熔岩灯、双翼之护符、自然升级保留、菲涅尔透镜/华彩亮片持有顺序与互相剥离）双向隔离与预览一致性验证；双向交换、重随、遗物异常、重复提交、非法遗物、超时改票、无界面与已确认票保护。
- UI 工具单元测试覆盖 Steam 昵称解析与异常回退、中英文截断、同职业配色拆分、分框宽度计算、待投票座位过滤。
- 模拟触发客机投票、旁观确认、开票恢复、断线重选、旧消息、主机取消请求和 27 秒断路（`CHECK_WAIT=1`）。
- 反编译验证 `SharedCardDraftOverlay` 零 `CardHighlight.Hide()` 调用、`AnimHideInstantly()` 与 `QueueFreeSafely()` 完整落位。
- 玩家安装包（`SharedRewardRps_v1.2.1.zip`）在模拟自定义 Steam 路径完成安装/卸载冒烟测试，并实测 `Manage-Mod.ps1 -DetectOnly` 与 `scripts/deploy.ps1` 自动识别 Steam 与 RitsuLib。

## 仍需实机确认

- 建议两台相同 `v1.2.0` 版本的客户端实测普通战、精英战、连续多轮共享选牌后的战斗手牌高亮与「利爪」等牌组多选界面高亮、输家重选、不同动画速度、断线重选与存读档，并检查 2–4 人分框排布、小窗口滚动及手柄焦点。
- 已提交到游戏动作队列后，长等待会显示提示，此时不单方面重新发放奖励；若队列彻底停滞，需全队协调重载。
- 其他模组的任意发奖回调无法通用回滚，失败项目可能未到账，发生异常时检查 `SharedRewardRps` 日志的槽位和座位。
