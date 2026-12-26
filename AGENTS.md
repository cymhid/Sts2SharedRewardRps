> v1.2.1 维护说明见 [HANDOFF.md](HANDOFF.md)。下方内容为旧项目资料，版本和本机路径可能已过期。

# AGENTS.md — Sts2SharedRewardRps

## Project Overview
Slay the Spire 2 (`public-beta` `v0.114.0` primary; stable branch e.g. `v0.113.x` secondary compatibility, `.NET 9.0`, Godot 4.5+) multiplayer mod **SharedRewardRps**, built on **STS2-RitsuLib (`v0.6.16`)**.

Read `docs/implementation_plan.md` first before making architectural decisions.

## Game Branch & Version Adaptation (CRITICAL)
- **Primary Target (P0)**: Steam `public-beta` (`v0.114.0`, currently installed locally). All features, UI, Harmony patches, and Sidecar sync must work rock-solid on `v0.114.0`.
- **Secondary Compatibility (P1)**: Stable release branch (e.g., `v0.113.x`).
  - Keep `min_game_version` compatible (e.g., `"0.113.0"` if API-compatible, or document exact break points in `docs/dev_notes.md`).
  - Use RitsuLib's `PatchTargetMethodResolver` / defensive method resolution (`AccessTools.Method` fallback signatures / runtime checks) rather than brittle hardcoded overloads wherever `0.113.x` and `0.114.0` might differ.
  - Check how `STS2-RitsuLib` (`compat/0.113.0` vs `compat/0.114.0`) handles API diffs and align with its pattern (or isolate version-sensitive calls in a thin `Compat/` adapter layer).

## Local Environment Paths
- **Game Install Dir**: `D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2`
- **Game Assemblies & Docs**: `D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64\` (`sts2.dll`, `sts2.xml`, `0Harmony.dll`, `GodotSharp.dll`)
- **RitsuLib Dir**: `D:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3747602295`
  - MSBuild import: `RitsuLib.References.props` with `<RitsuLibReferenceTarget>0.114.0</RitsuLibReferenceTarget>`
  - Runtime XML docs: `compat\0.114.0\STS2-RitsuLib.Runtime.xml`
  - Shared/Settings/UI XML docs: `shared\STS2-RitsuLib.{Shared,Settings,Ui}.xml`
- **Game Mods Deploy Dir**: `D:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods\SharedRewardRps\`

## Engineering Rules
1. **Verify real APIs via `ilspycmd` / XML docs** before patching `sts2.dll` or calling `STS2-RitsuLib` APIs. Never guess method signatures or internal behavior.
2. **Thread safety**: Sidecar network callbacks may run off the Godot main thread. Always marshal Godot `Node`/`Control` mutations to the main thread (`Callable.From(...).CallDeferred()`).
3. **Deterministic RNG**: Never draw RPS random numbers from vanilla `RunState.Rng`. Always use `RitsuLibFramework.GetModRunRng(runState, "SharedRewardRps", "shared_rps")`.
4. **Checksum safety**: Never mutate player deck/relics bypassing vanilla sync unless verified identical across all peers. Prefer vanilla reward/sync execution paths or `RitsuLibManagedNetActions`.
5. **Scope lock (v1.0)**:
   - Shared cards (post-combat) + shared relics (combat/elite `RelicReward` common slots).
   - Extra personal relic slots (e.g., Black Star) stay personal.
   - Do NOT modify Ancient events or vanilla Treasure Rooms.
   - Vanilla automatic RPS fight & hand animations (`RelicPickingResult` + `NHandImage` / `NHandImageCollection`).
   - Configurable: `Enabled`, `EnableSharedCards`, `EnableSharedRelics`, `AllowCrossClassCards`, `LoserBehavior` (`RePick` | `AutoAssign`), `PickTimeoutSeconds`, `SoloDebugAiPlayers`.
6. **Build verification**: Every milestone must compile cleanly with `dotnet build` (zero errors) and document any discovered API adjustments in `docs/dev_notes.md`.
