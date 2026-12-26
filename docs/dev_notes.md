# Technical Dev Notes — Verified from `.decompiled/` (`sts2.dll` v0.114.0 & `STS2-RitsuLib` v0.6.16)

> All findings below are directly verified from `.decompiled/*.cs` (already extracted — do NOT re-decompile unless inspecting a new class).

## 1. Combat End Rewards Flow (`CombatRoom.OfferRoomEndRewards` & `RewardsSet`)
- In `.decompiled/CombatRoom.cs:261-274`:
  ```csharp
  public async Task OfferRoomEndRewards()
  {
      List<RewardsSet> rewards = new List<RewardsSet>();
      foreach (Player player in CombatState.Players)
          rewards.Add(await RewardsCmd.GenerateForRoomEnd(player, this));
      foreach (RewardsSet reward in rewards)
      {
          await Hook.BeforeCombatRewardOffered(reward, CombatState.RunState, this);
          TaskHelper.RunSafely(reward.Offer());
      }
  }
  ```
- **Critical insight**: Every peer deterministically generates `RewardsSet` (and populates all `Reward` instances including `RelicReward` and `CardReward`) for **every** player in `CombatState.Players` before `reward.Offer()` is invoked.
- In `.decompiled/RewardsSet.cs:154-197`:
  - `Offer()` skips dead players (`Player.Creature.IsDead`), calls `GenerateWithoutOffering()`, registers the set via `_synchronizer.BeginRewardsSet(this)`, opens `NRewardsScreen.ShowScreen(this, flag, Player.RunState)` only if `LocalContext.IsMe(Player)`, and awaits completion.
- **Implication for Shared Pools**:
  - For living players (`!p.Creature.IsDead`), all peers already know all players' `RelicReward`s and `CardReward`s deterministically at `OfferRoomEndRewards`!
  - Common relic slot split rule: `k_shared = min(relicRewardsCount_i for living players)`. The first `k_shared` `RelicReward` entries of each player form `k_shared` shared pools (each pool has exact 1:1 count `N` relics for `N` living players). Any extra `RelicReward` beyond `k_shared` (e.g., Black Star) stays in that player's personal `RewardsSet` untouched.
  - Check `.decompiled/RelicReward.cs`, `.decompiled/CardReward.cs`, `.decompiled/RelicCmd.cs`, `.decompiled/CardPileCmd.cs`, and `.decompiled/RewardsSetSynchronizer.cs` (if needed) to verify checksum-safe awarding and how `RewardsSetSynchronizer` tracks completion so no peer hangs or triggers `StateDivergenceMessage`.

## 2. Vanilla RPS Resolution & Hand Animations (`RelicPickingResult`, `NHandImage`, `NHandImageCollection`)
- `.decompiled/RelicPickingResult.cs:38-95`:
  - `RelicPickingResult.GenerateRelicFight(List<Player> players, RelicModel relic, int relicIndex, Func<RelicPickingFightMove> generateMove)`
  - Loops rounds until 1 winner remains; ties when distinct moves != 2; eliminates players with `GetLosingMove(m1, m2)` (`(m1 + 1) % 3 == m2`).
  - Pass a deterministic `Func<RelicPickingFightMove>` backed by `RitsuLibFramework.GetModRunRng(runState, ModEntry.ModId, "shared_rps")` (NOT `RunState.Rng`!).
  - For card fights (where no `RelicModel` exists), either pass a dummy/nullable helper or mirror the exact 30-line pure algorithm (`RelicPickingFight` + `RelicPickingFightRound` + `RelicPickingFightMove`) so `NHandImage` animation playback is 100% identical!
- `.decompiled/NHandImageCollection.cs:189-194, 311-415` & `.decompiled/NHandImage.cs`:
  - `NHandImage.Create(player, slotIndex)` instantiates each player's native hand sprite directly (no `.pck` needed!).
  - `hand.SetIsInFight(true)`, `hand.SetPointingPosition(Vector2)`, `hand.DoFightMove(move, 1.5f * durationMultiplier)` (returns Godot `Tween`), `hand.DoLoseShake(Mathf.Max(1f * durationMultiplier, 0.5f))`, `hand.GrabRelic(holder)`, `hand.SetSkipped()`, `hand.AnimateIn()`, `hand.AnimateAway()`.
  - `durationMultiplier = 1.5f / (roundIndex + 1.5f)` speeds up consecutive tie rounds just like vanilla!
  - Always clean up hands and cancel `CancellationTokenSource` on `_ExitTree` / `RoomExitedEvent` / `RunEndedEvent`.

## 3. RitsuLib v0.6.16 Verified APIs (Already Wired in M1)
- Settings & persistence: `RitsuLibFramework.GetDataStore(ModId)` + `RitsuLibFramework.RegisterModSettings(ModId, ConfigurePage)` (done in `src/Config/ModSettingsRegistration.cs`).
- Sidecar networking: `RitsuLibSidecarEndpoints.Register(...)` + `RitsuLibSidecarRequiredCapabilities.RegisterRequiredCapability(...)` (skeleton in `src/ModEntry.cs`). Check `.decompiled/Runtime` for exact Sidecar message codec/send/dispatch APIs and remember to marshal Godot UI callbacks to the main thread via `Callable.From(...).CallDeferred()`.
- Managed actions / Run RNG: `RitsuLibFramework.GetModRunRng(runState, ModId, "shared_rps")` and `STS2RitsuLib.Networking.ManagedActions` (check `.decompiled/Runtime` if needed for synchronized deck/relic mutations).
- Dual-branch compat: RitsuLib `0.113.0` and `0.114.0` public APIs are 100% identical; keep `sts2.dll` patches defensive inside `src/Compat/Sts2ApiCompat.cs` (P0: `public-beta` `v0.114.0`, P1: `v0.113.x` fallback).

## 4. M2 — Shared combat relic draft

### Reward ownership and synchronized award

- In 0.114.0, `RewardsCmd.GenerateForRoomEnd` constructs and populates every player's set. `CombatRoom.OfferRoomEndRewards` then calls `Hook.BeforeCombatRewardOffered` before each native `Offer`. The M2 Harmony prefix uses the same generation and hooks, with all hooks completed before pooling and the first `Offer`.
- Drafts run for monster, elite and boss reward offers when the host enables relic sharing and there are at least two living players. Solo debug can substitute 1–3 simulated seats. Treasure rooms and Ancient events bypass the patch. Within a combat room, the first `min(relicCount)` top-level relic slots across the living players form separate pools. Relicless players make that minimum zero. Card, gold, potion and extra relic reward instances retain their original order in their personal sets.
- `RewardsSetSynchronizer.SelectLocalReward` sends the current set ID and reward index and requires the reward to belong to the local player and be in their current set. Remote handlers address the matching reward stack. M2 does the transfer before `BeginRewardsSet` assigns those indices.
- In multiplayer, the host queues a RitsuLib `NonCombat` managed action containing the room, pool fingerprint and complete slot-to-recipient mapping. All peers validate the same plan, remove the common entries, and process the awards in slot and item order. `Reward.SelectUnsynchronized` is called inside this replicated action and takes the vanilla `RelicReward.OnSelect → RelicCmd.Obtain → AfterObtained / Hook.AfterRewardTaken` path. A transferred relic uses a reward bound to the winning player. Unclaimed real entries use the vanilla skip history hook. Personal rewards open through normal `RewardsSet.Offer` after the local commit finishes. Solo uses the same award executor directly.
- A non-stackable relic is unavailable to a player who owns it, has already won it in this draft, or has it in an extra personal slot. AI seats use the local character's hand textures with separate seat indices. Their additional choices use debug relics and Circlet as a stackable fallback. They always contest the human's first choice when eligible. AI prizes are simulated.

### Sidecar and presentation

- The existing `rewards` v1 HostAuthority route carries bounded binary packets. `ConfigSync` contains the host's room-specific settings, including the M3 card flags. The host waits for a matching pool fingerprint from every connected peer before opening voting. Clients use the host's snapshot even when their local settings differ. A readiness failure or pool mismatch leaves the generated personal rewards available.
- Each vote is scoped to a run location, pool slot and round. The host binds incoming votes to the endpoint's canonical sender ID, echoes accepted votes, resolves fights, and sends recipients and hand moves. The host draws from `GetModRunRng(runState, ModId, "shared_rps")`. The generic draft reproduces the vanilla `GenerateRelicFight` move and elimination rules and uses native `RelicPickingFight` data for playback. `RePick` retains eligible losers and remaining items. `AutoAssign` shuffles the remainder for consolation in seat order.
- The host skips seats that have yet to vote when a positive timeout expires. Zero leaves the voting window open. Disconnects replace an unresolved vote with Skip, including with an unlimited timer. Before the commit, a disconnected winner's pending award is dropped so an on-obtain prompt cannot start for an already absent player. A pre-commit rejoin, incompatible pool or failed delivery falls back to personal loot. The prepare and animation acknowledgements have independent watchdogs.
- Sidecar delivery is routed through `Callable.From(...).CallDeferred()`. The overlay uses the native reward overlay stack, relic icons and hover tips. The hand adapter points the native `NHandImage` at a generic `Control` and uses the treasure-room pacing multiplier. Room exit, run end and main menu cancel pending work and release the overlay.

### Verification boundaries

- Built against the installed `v0.114.0` game and RitsuLib `v0.6.16`. `Sts2ApiCompat` resolves the no-argument `Task CombatRoom.OfferRoomEndRewards()` target and checks the generation, hook and reward-selection signatures before patching. A second build with the `0.113.0` RitsuLib references also passed against the installed game assembly. The manifest's `0.113.0` minimum remains provisional until the game assembly is tested on that branch.
- A temporary .NET harness compared winners and all hand moves with vanilla for 300 seeded 2–4-player fights, including 262 tie rounds. It also exercised re-picks, consolation, duplicate/invalid votes, forced skip, simulated seats and Sidecar codec round trips and malformed frames.
- Coordinator runtime validation remains pending for native overlay rendering, multiplayer checksums, Black Star and reconnection. The M2 protocol covers disconnects during voting. A player disconnecting while already inside a native interactive relic effect (for example Dolly's Mirror) is subject to the game's player-choice wait. Rejoining after an award and replay/reload of a pending draft have not been validated. The build is staged in the workspace for review.

## 5. M3 — Shared combat card draft

### Reward order and pool preparation

- `RewardsInterceptPatches` prepares each player's native reward set once. It runs the relic draft first, prepares the card draft after the relic commit, and then offers the remaining sets through `RewardsSet.Offer()`. Building the card pools at this point captures changes from `CardReward.OnRelicObtained`. Solo debug works with either draft setting enabled.
- The first `min(CardReward.Count)` slots across living players are candidates. Each eligible slot is merged in run-seat order and original card order, with stable indices and the original mutable `CardModel` instances. Extra slots follow the personal reward flow. Linked, mandatory, multi-pick and unsupported continuation slots also use that flow so their native rules can run.
- With cross-class selection disabled, the host permits the seat's original offers, its character pool and pools marked `IsColorless`. The overlay dims other offers while keeping native hover tips available. The same eligibility check governs direct votes, re-picks, consolation and simulated AI votes. AI seats sample actual cards from other playable character pools with `shared_rps`; debug previews enter the run's card scope only when a real player wins one.

### Native card awards and alternatives

- The installed 0.114.0 `CardReward.OnSelect` puts a reward card into the deck with `CardPileCmd.Add` and records the result's `cardAdded`. The add call checks the card's run scope and owner, invokes deck hooks and records `CardsGained`. `CardModel.Owner` rejects replacement via its setter. For a cross-class award, M3 calls `CardModel.GiveToAnotherPlayer` on the already-registered, unpiled card and then `CardPileCmd.Add(..., PileType.Deck, skipVisuals: true)`. Transferring the original instance retains its upgrades, enchantment and per-card state. Debug awards use `RunState.LoadCard` to register a new mutable instance for their recipient.
- `CardReward.OnSkipped` records original unclaimed offers and detaches their `RelicObtained` listener. A successful own-card award replaces the corresponding skipped history entry with the picked result. A cross-seat award records the pick for the recipient and leaves the original owner's offer in that owner's history. Card picks and completing alternatives call `Hook.AfterRewardTaken` on the recipient's original slot, inside the same synchronized action.
- `CardRewardAlternative.Generate` supplies the player's own localized options and their delegates. A personal alternative vote ends that seat's shared card pick. The managed action invokes the selected delegate once on each peer. Skip records the original unclaimed cards. Driftwood reroll runs the native delegate before cards change owners and leaves the refreshed offer for the player's normal rewards screen. The installed build contains Pael's Wing's completing sacrifice and Driftwood's continuing reroll. Singing Bowl and a bonus-gold card alternative were not exercised.
- Player saves serialize the deck with `CardModel.ToSerializable`, including upgrade level, saved properties and enchantment. Reload creates the card under the recipient through `RunState` and `Player`; the next combat clones it from that deck. The game saves the pre-finished room before offering rewards. M3 follows the usual save cadence, so reloading that earlier snapshot offers the room's rewards again.

### Protocol and overlay

- The RitsuLib `rewards` Sidecar route and required capability use v2. Room and reward kind scope the handshake, voting rounds and managed `NonCombat` commit. Peers fingerprint the native serialized card state, owner seats, class pools and alternative IDs before voting. The action validates the award shape and eligibility, including at most one final choice per seat per slot. Timed-out seats without a choice skip; disconnects withdraw unresolved votes and clear pending awards and alternatives from the final commit.
- `SharedCardDraftOverlay` uses native `NCard` and `NGridCardHolder` for art, card text and keyword tips. It lays out up to five columns with vertical scrolling, owner and vote labels, a timer, Skip and personal alternative buttons. For a contest it scrolls the card into view and plays the native hand moves and loss animations through `RpsAnimationAdapter`.

### Verification

- The 0.114.0 game assembly and the 0.114.0 and 0.113.0 RitsuLib reference targets build with zero warnings and errors. The 0.113.0 reference build still uses the installed 0.114.0 game DLL. The compatibility guard checks the native transfer, pile-add and alternative-generation signatures before enabling the card draft.
- The headless harness (`.decompiled/m3check/run.cmd`) exercised uneven slot counts, deterministic pool fingerprints, upgraded and enchanted cards, own-pool and neutral eligibility, direct vote rejection, re-pick, 100 seeded filtered consolation rounds, four-seat AI contention, timeout skips, disconnect withdrawal and alternative codec round trips. It applied the same commit to independently prepared runs, checked the resulting serialized decks and histories, and verified the actual Pael's Wing and Driftwood effects. A vanilla JSON save/load round trip and the next combat's draw-pile population retained the foreign card, winner ownership, upgrade and enchantment.
- The harness used the real managed game logic with Godot logging and hotkey initialization bypassed in a workspace-only copy of the DLL. Live overlay rendering, the multiplayer transport and checksum tracker, disconnects inside an already executing interactive effect, and the 0.113.x game runtime remain unverified. The game and Workshop installations were untouched.

## 6. M4 — Hardening, >4-player compatibility, and v1.0.0 polish

- **>4-player support (`RemoveMultiplayerPlayerLimit`)**: Lifted the `run.Players.Count > 4` guard in `RewardsInterceptPatches`. `RpsAnimationAdapter` maps hand entry directions with `seat % 4`, fans multiple hands sharing a direction along the tangent axis, scales crowded hands to `0.75x`, and guards all tween/animation steps with `IsLive(...)`.
- **Edge-case & disconnect audit**:
  - `RewardDraftFlow` subscribes to `NetClientGameService.Disconnected` (canceling and closing the overlay on host disconnect via `CallDeferred`) in addition to host-side `RemotePlayerDisconnected`.
  - Added `AutoSkipped` wire propagation in `SharedDraftSession` / `SidecarMessages` so players with zero eligible remaining cards (e.g., when cross-class selection is disabled) auto-skip cleanly without deadlocking.
  - Added animation input blocker during RPS playback and full hover-tip/node cleanup in `AfterOverlayClosed()`.
- **UX & release metadata**: Updated overlay status messages to bilingual Chinese/English (`DraftOverlayText`), bumped `SharedRewardRps.json` to `1.0.0`, and added repository `README.md`.


## 7. M5 — Native shared reward UI and showdown

### Assets and localization verified in the installed 0.114.0 PCK

| Native component | Packed asset or localization |
| --- | --- |
| `NTreasureRoom` and `NTreasureRoomRelicCollection` | `res://scenes/rooms/treasure_room.tscn`; `RelicCollection` is embedded in the room, and `FightBackstop/FightLabel` is embedded in the same scene. |
| `NCommonBanner` | `res://scenes/ui/common_banner.tscn`; the multiplayer treasure room uses `gameplay_ui.CHOOSE_SHARED_RELIC_HEADER` (zhs “选择你想要的遗物！”). The vanilla card screen uses `gameplay_ui.CHOOSE_CARD_HEADER` (zhs “选择一张牌”). |
| `NTreasureRoomRelicHolder` and `NRelic` | `res://scenes/ui/treasure_relic_holder.tscn` and `res://scenes/relics/relic.tscn`. |
| `NMultiplayerVoteContainer` and vote portraits | `res://scenes/ui/multiplayer_vote_container.tscn` instantiates `res://scenes/ui/multiplayer_vote_icon.tscn` for each voting player. |
| `NCardRewardSelectionScreen`, `NGridCardHolder`, and `NCardRewardAlternativeButton` | `res://scenes/screens/card_selection/card_reward_selection_screen.tscn`, `res://scenes/cards/holders/grid_card_holder.tscn`, and `res://scenes/ui/card_reward_alternative_button.tscn`. |
| `NBackButton` | `res://scenes/ui/back_button.tscn`. Both draft Skip buttons use `NCardRewardAlternativeButton` and the vanilla Skip hotkeys. |
| `NHandImage` and fight label | `res://scenes/ui/hand_image.tscn` and `res://themes/ancient_name_banner.tres`. The label uses the native 77 px styling and `gameplay_ui.TREASURE_FIGHT_TEXT` (zhs “开抢！！！”). |

### UI and animation

- Both drafts use an open, full-screen `NOverlayStack` overlay with its shared backstop. The relic layout fits six holders per row. The card layout fits five cards per row. Larger pools can scroll. Default focus uses the game's `TryGrabFocus()` directional-navigation check. Relic tips use vanilla alignment and move into a reserved side gutter when they intersect a neighboring tile. Ineligible cards stay greyed and remain inspectable by mouse.
- The native relic holder's `Initialize` supplies a vote predicate that reads `TreasureRoomRelicSynchronizer`. The draft instead sets the holder's Godot-bound `Relic` property directly, with the native 2× large relic and rarity particles. Its hover, press and release behavior still comes from the holder. The overlays use the vanilla vote-icon scene in a seat-indexed flow so multiple AI seats can share a character portrait and still display distinct badges. Confirmations come from accepted session votes.
- One `NHandImage` per active seat serves live pointing and award playback, with `seat % 4` directions and fanned fight poses when directions repeat. The draft reads `PeerInputSynchronizer` on the Godot thread for real multiplayer IDs. AI hands use local choice coordinates. The overlay sets `ScreenStateTracker.SetIsInSharedRelicPickingScreen(true)` while voting and hides the cursor when the local hand is active. At resolution, covering/hiding, closing, tree exit and flow disposal, the same teardown clears the screen flag and restores the native cursor. Playback cancellation hides the backstop, releases input blocking and clears interrupted hand nodes, whose native tree-exit handlers cancel outstanding hand animations.
- Resolution fades the confirmed portraits, freezes the hands and switches skips to the native fist. Contests raise the item and contestants above the fight shade, tween the item to center with the vanilla 0.25 s Back/In easing, and hold the localized fight label for 1 s before the native move/lose sequence. Playback uses `1.5 / (round + 1.5)` pacing. Both reward types use `NHandImage.GrabRelic` for the winner. For cards, the native card is detached from its grid holder before moving the actor because `NGridCardHolder._ExitTree` frees its owned card. Remaining items stay available for RePick, and unclaimed items fade at the end of the pool.
- The two native Godot-bound properties used by M5 are `NTreasureRoomRelicHolder.PropertyName.Relic` for visual-only setup and `NHandImage.PropertyName._desiredPosition` to fan frozen fight poses. Both were verified against the installed assembly's generated property setters. Treasure-room and Ancient event behavior remain outside the mod's combat reward flow.

### Verification

- Debug and Release with RitsuLib `0.114.0`, and Compat with RitsuLib `0.113.0`, build with zero warnings and errors. All three builds use the installed `v0.114.0` game DLL. The `v0.113.x` game runtime remains unverified.
- The existing `.decompiled/m3check/run.cmd` passed pool and protocol checks, class restrictions, RePick, consolation, timeout/disconnect, four-seat AI, native alternative effects, deck/history equality and save/load. This harness does not render Godot scenes or exercise live cursor replication. The coordinator's in-game playtest is still needed for visual placement and live multiplayer cursor/animation timing. The game installation was left untouched.

## 8. M6 — v1.0.2 reload, voting and Glitter

### Restored combat rewards

- In the installed 0.114.0 game, `CombatRoom.StartPreFinishedCombat` enables map travel and awaits `OfferRoomEndRewards` during entry. The patch now awaits native generation and `BeforeCombatRewardOffered` only. `TaskHelper.RunSafely` starts the relic draft, card draft and filtered native offers outside that task. For a room transition, the detached flow waits for `RunManager.OnIsChangingRoomsModified` to report completion, after the vanilla map-location update and network loading handle. It uses the ready overlay stack, temporarily disables map travel, and restores its prior setting on the same live map while that room is active.
- RitsuLib publishes `RunLoadedEvent` from `InitializeSavedRun` and `RunStartedEvent` from `InitializeNewRun`. Both reset the draft, alongside different-room entry, room exit, run end and main menu. The detached wait unsubscribes on cancellation. Sidecar callbacks capture their original flow before deferring to the Godot thread. Cleanup uses the cached cancellation token, validates the native nodes and avoids resetting the screen tracker on a replacement or cleaning-up run.
- The available playtest log's `ObjectDisposedException` stack names `Godot.CompressedTexture2D` in the vanilla relic inventory tooltip path, `NRelicInventoryHolder.OnFocus → NHoverTipSet.Init`. The headless cleanup check covers the shared draft's lifetime. The inventory texture failure and the loaded-room curtain still require live verification.

### Voting and relic presentation

- Active seats can replace item, Skip or personal-alternative choices until the last active seat votes. Sidecar protocol v4 adds a round-scoped revision to votes and echoes. The host rejects stale revisions and locks on the final vote. A client can show its latest local intent immediately and retain it through older echoes. All teammates can see Skip portraits. Personal alternative portraits belong to the local owner's button because option indices are per player. Solo AI still votes after the human.
- Native relic holders apply the latest tile state when ready. The decorative vote portraits and live hands pass pointer input through. Non-stackable relic eligibility continues to account for owned relics, earlier shared awards and extra personal slots. Native relic tooltip content is positioned directly below the icon and clamped within the viewport.

### Glitter

- In 0.114.0, `Glitter.TryModifyCardRewardOptionsLate` uses `CardCreationResult.ModifyCard(clone, this)`. The compatibility adapter checks the type of `CardReward._cards` and reads `CardCreationResult.ModifyingRelics` to identify Glitter-sourced Glam. Pool fingerprints include that provenance and the original serialized card. Personal rewards are used if the required card API shape differs.
- Changed previews use an unregistered `CardModel.FromSerializable` copy. The synchronized commit uses the registered award card, applies `CardCmd.Enchant<Glam>(card, 1m)` for a Glitter owner when the card accepts it, and calls `ClearEnchantmentInternal()` for Glitter-sourced Glam awarded to a non-owner. Glam from unrelated sources and other enchantments are preserved. Previewing or falling back to personal rewards leaves the original card state intact.

### Verification

- Debug and Release against RitsuLib `0.114.0` and Compat against RitsuLib `0.113.0` build with zero warnings and errors. All use the installed game DLL `0.114.0`. The native `0.113.x` loader and runtime were unavailable for validation. The manifest stays at minimum game version `0.113.0` and keeps the legacy dependency list, so the `0.114.0` migration warning remains. Its object schema takes `id` and `min_version` fields.
- `.decompiled/m3check/run.cmd` passed vote replacement, revision echoes and solo AI, both Glitter transfers on independent peers, vanilla save/reload and next-combat draw piles, and detached native reward preparation with cancellation during pre-finished-room entry. Godot tooltip layout, input and the three-player save/load transition remain live playtest checks. No deployment or packaging was performed.

## 9. M7 — v1.0.3 showdown playback and claimed rewards

- The client inbox continues processing round packets while an early managed commit waits for the final slot and its playback task. The host sends every round result and checks all connected peers' acknowledgements again before requesting the managed commit. A round acknowledgement follows the fight, claim transitions and any final board hold. Sidecar protocol v4 and the commit payload retain their existing format.
- Covering the draft restores the cursor. Playback checks overlay visibility, the map, the run's pause flag and capstones. An interrupted fight restarts from its entrance once the draft is visible. An interrupted final hold restarts its 1.2-second timer. After 8 continuous seconds covered, the overlay applies the final visuals and advances. The round watchdog uses a Godot scene timer so cancellation runs on the main thread. The managed commit has a separate 95-second watchdog for a missing or stalled client result. Playback fallbacks log through RitsuLib.
- Verified in the installed game DLL that `NHandImage._Process` uses `_handAnimateInProgress` to interpolate from an off-screen position and zeroes the texture rotation while frozen. The mod disables that process during the fight, sets full entrance progress and tweens the hand to its frozen pose before using the native throws. It recreates the hand nodes between fights and RePick rounds. The final winning shape holds for 0.7 seconds while the losers shake and withdraw.
- Contested relics are reparented above the spotlight and returned to their original cell. The native `NGridCardHolder._ExitTree` clears and frees its card, so contested cards use a temporary top-level canvas transform to escape scroll clipping while their holder stays in the scene tree. All awards stay in their cells with rarity effects suppressed and a full-brightness native portrait next to the dimmed item. Claimed tiles retain hover inspection and reject votes. The full pool size controls scrolling, and the final board gently dims the unclaimed tiles. [Godot 4.5 CanvasItem implementation](https://github.com/godotengine/godot/blob/4.5/scene/main/canvas_item.cpp)

### Verification

- Debug and Release against RitsuLib `0.114.0` and Compat against RitsuLib `0.113.0` built with zero warnings and errors. All three reference the installed `0.114.0` game DLL.
- `.decompiled/m3check/run.cmd` passed the existing pool, protocol, award, save/load and disposal checks. The workspace harness also passed the final-round classification checks for RePick and consolation, and exercised the actual client `ApplyCommit` with a queued result and a controlled in-flight presentation task.
- The harness substitutes a task for Godot rendering. Live overlay geometry, Deck/Map/Pause interruption, multiplayer transport timing and the native `0.113.x` runtime still require playtesting. Nothing was deployed or packaged.

## 10. M8 — v1.0.4 post-pick settlement and v0.115.0 compatibility

### Settlement timing and main-thread work

- Accepted votes, client Sidecar packets, readiness and round acknowledgements, peer disconnects, and managed commit completion wake the flow directly. Each wait captures the current signal before checking state, so it also observes activity received before it starts awaiting. Sidecar delivery and disconnects still dispatch through Godot's main thread. The 100 ms fallback maintains deadlines, countdowns, route checks and pings. Failed sends still have timed retries. An early client commit waits for inbox and final-presentation progress with its existing watchdog.
- Contests still scroll to the tile and play the native fight and its claim in sequence. Uncontested and consolation awards animate together in 0.22 seconds without scrolling the board. The final board blocks input during its 0.55-second hold, or 0.75 seconds when the round included a fight. A covered board skips the hold, and covering it partway through ends the hold immediately. Interrupted fights still replay when uncovered, with a 3.5-second timeout for continuous cover before applying the claimed board.
- Successful playback applies each claim and the final dim once. Native stack removal can call both the hide and close callbacks before tree exit. Cleanup runs once, and a board already hidden has already cleared its tips. `ClearPool` rebuilds the board between slots. Final close queues the overlay subtree for deletion through the native stack.
- In the installed game, `CardReward.OnSkipped` records the original unpicked offers and unsubscribes the relic-obtained handler. `CardPileCmd.Add(..., skipVisuals: true)` records the native gain and runs deck hooks. The picked history entry serializes the returned card after the add, which can reflect Glitter adjustments or a deck hook. The award path keeps those snapshots and uses the existing registered card directly. Only unregistered debug awards serialize and reload a card to register it at commit.

### Installed game and RitsuLib audit

| Binding | Verified on the installed v0.115.0 assembly |
| --- | --- |
| `Sts2ApiCompat` | The no-argument `Task CombatRoom.OfferRoomEndRewards()` target, reward generation and hook signatures, `Reward.SelectUnsynchronized` and `CardRewardAlternative.Generate` resolve through the existing guard. |
| `CardReward._cards` and Glitter | The private field is still a `List<CardCreationResult>`. `Glitter.TryModifyCardRewardOptionsLate` enchants a clone with Glam and calls `CardCreationResult.ModifyCard(clone, this)`, preserving the provenance used by the draft. |
| Card awards | The single-card `CardPileCmd.Add` overload returns `Task<CardPileAddResult>`. `CardModel.GiveToAnotherPlayer(Player)` and `ClearEnchantmentInternal()` still return void. |
| Godot properties | Generated bindings handle `NTreasureRoomRelicHolder.PropertyName.Relic` as `NRelic`, `NHandImage.PropertyName._desiredPosition` as `Vector2`, `NHandImage.PropertyName._handAnimateInProgress` as `float` and `NHoverTipSet.PropertyName._owner` as `Control`. |
| Restored room entry | `RunManager.OnIsChangingRoomsModified` is still an `Action` event raised after `IsChangingRooms` changes. |

- The installed release metadata reports `v0.115.0` (commit `5b7e59a8`) and the Workshop manifest reports RitsuLib `v0.6.19`. The installed RitsuLib variants provide `0.114.0` and `0.113.0` targets. Checked its documented patch resolver, Sidecar, managed action and mod RNG APIs. The existing game bindings required no signature adjustments.
- Debug and Release with RitsuLib `0.114.0` and Compat with RitsuLib `0.113.0` all built with zero warnings and errors. All three builds used the installed `v0.115.0` game DLL.
- `.decompiled/m3check/run.cmd` passed against the installed game and RitsuLib `0.114.0` variant. It verifies that the final vote and incoming client packet signal the waiting flow, including a signal received before awaiting. It also checks that a queued result and in-flight animation hold the early commit until the final slot is presented, then verifies card ownership, one picked history entry per winner and duplicate-commit rejection. Existing deck serialization, Glitter, alternatives and save/reload checks pass.
- The harness substitutes a task for Godot playback. Live Map/Deck/Pause behavior, frame timing, multiplayer transport and checksum tracking, and the native `0.113.x` runtime still require in-game verification.

## 11. M9 — v1.0.5 right-click card inspection and upgrade preview

- `SharedCardDraftOverlay` wires `NCardHolder.AltPressed` to open the native `NInspectCardScreen` (`NGame.Instance?.GetInspectCardScreen()`) with the ordered list of current pool preview `CardModel`s (`item.PreviewFor(localPlayer)`) and the clicked card's index, matching vanilla `NCardRewardSelectionScreen` right-click and controller `MegaInput.confirm` inspection while also allowing left/right browsing across the shared card pool and toggling the native upgrade preview (`VIEW_UPGRADES`).
- Non-clickable cards during voting (already-claimed dimmed tiles, cross-class disallowed tiles, and spectator tiles during tiebreakers) also support right-click inspection via `holder.Hitbox` (`MousePressed` / `MouseReleased` on `MouseButton.Right`), attached immediately if a pooled `NGridCardHolder` is already ready or via `holder.Ready`, guarded against double-firing when the tile is clickable and verified to stay within the hitbox local rect on release.
- `SharedDraftOverlay` treats an actively open `NInspectCardScreen` (`Visible && MouseFilter == MouseFilterEnum.Stop`) as covering the draft during voting so live hand cursor updates pause and countdown ticks do not steal focus. Entering `ShowResult`, `ClearPool`, `AfterOverlayHidden`, or `Cleanup` immediately closes any inspect screen opened by the overlay (unless `NCapstoneContainer.Instance?.InUse == true`) so the inspect fade-out never blocks or hides showdown playback and cannot linger after the draft ends.

### Verification

- Debug and Release against RitsuLib `0.114.0` and Compat against RitsuLib `0.113.0` built with zero warnings and errors against the installed `v0.115.0` game DLL.
- `.decompiled/m3check/run.cmd` passed all previous checks plus `VerifyCardInspectPreview()`, verifying that `NInspectCardScreen`'s `MutableClone` + `UpgradePreviewType.Deck` + `UpgradeInternal` + `CardCmd.RemoveAllUpgrades` path leaves both underlying `CardDraftItem.Card` and `PreviewFor(player)` models (including Glitter `Glam` previews) unmutated.
- Live Godot input, hitbox click semantics, controller confirm, and inspect auto-close on round settlement remain in-game playtest checks. Nothing was copied into the running game's `mods` directory.
