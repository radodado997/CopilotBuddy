# Dungeon completion loot — implementation notes (2026-11-30)

Reference: `plan.md` (Hellfire Ramparts final-boss chest never looted, squad teleports out).

## What the attached logs confirm

Five client logs, same run, 15:31–16:07 (Hellfire Ramparts, LFG entry mode, PartyGrind squad,
leader `Ksionc`, tank `Bedogie`, healer `Bedoes`, `Sentino`, `Belmondo`).

- `15:31:44` every client logs `Successfully loaded: Hellfire Ramparts` / `Entered dungeon`, and one
  second later `Dungeon: teleporting out of completed LFG instance`. That instance was already
  finished (no `CurrentBoss` left on login), so the squad left, reset, re-queued at `15:31:59` and was
  back inside at `15:32:04`. Expected behaviour, not the reported bug — but it shows the teleport is
  the default reaction to "complete".
- Between `15:33` and `16:03` the logs are full of `Looting <trash>` / `Moving to loot <trash>`, i.e.
  the squad does loot when the phase allows it (`phase=Looting`, `phase=DungeonClearing`).
- `16:03:48` `focus=…:Vazruden`, `16:04:05` `focus=…:Nazan` (final boss), and the leader's log ends at
  `16:04:27` with `Coordinator connection lost` + `Bot stopping! Reason: Main window is closing`.
  There is **no** `Looting Reinforced Fel Iron Chest` line and no exit line, because the session was
  closed while Nazan was still alive.
- Consequence: the logs prove the loot machinery and the instant `dungeon complete` latch, but they do
  not contain the end-of-run teleport that skips the chest. That step still needs an in-client rerun
  (see "Validation" below); the code path itself is unambiguous in
  `SquadCoordinatorService.EvaluateTick` / `SquadDungeonService.RunCompleteExitTick`.

## Implemented (Phase 1 of the plan — PartyGrind)

1. **Pending completion loot in telemetry** — `SquadMemberState.HasPendingDungeonLoot`
   (`Styx/PartyGrind/IPC/SquadMessages.cs`), filled by
   `PartyGrindBot.HasPendingLocalDungeonLoot` in `CaptureLocalMemberState`. The scan covers lootable
   corpses *and* chests in loot radius and reuses the exact `FindEligibleLoot` rules (extracted into
   `IsEligibleLootObject`): loot mode (`BossesOnly` → only bosses and chests), designated dungeon
   chest looter, distance to the leader, `AlreadyLooted`, blacklist. A chest that the dungeon script
   owns through `[ObjectHandler]` counts even when the generic filter refuses it
   (`DungeonManager.HasObjectHandlerForEntry`), which keeps the Ramparts handler in play.
2. **Completion exit is loot-aware** — `SquadCoordinatorService`:
   - `HasAnyPendingCompletionLoot` (any living, non-combat member with pending loot or an open loot
     frame) and `ShouldHoldCompletionExit` (pure, unit-tested).
   - The exit is held for `DungeonCompletionLootGraceSeconds` (default 8 s) after the last pending loot
     disappears — this covers the gap between "corpses looted" and "chest spawned/ready" — and for at
     most `DungeonCompletionLootMaxSeconds` (default 30 s) measured from the completion latch, so an
     unreachable chest can never wedge the run.
   - While the gate is open the reset phase stays `Completed` (never `Exiting`) and the squad phase
     stays `Looting`, which keeps `IsLootNeeded()` and the dungeon-object-script branch alive.
   - `SquadLeaderState.AwaitingCompletionLoot` exposes the gate; `TeleportOutOrder` stays false.
   - Two log lines: `Dungeon complete: holding exit for completion loot …` and
     `Completion loot wait over: loot collected, exiting` / `cap reached, exiting with loot pending`.
3. **Exit cannot preempt loot on the bot side** — the `RunCompleteExitTick` decorator in
   `PartyGrindBot.BuildRootBehavior` and `SquadDungeonService.RunCompleteExitTick` itself both refuse to
   run while `AwaitingCompletionLoot` is set. The root-tree node was deliberately *not* moved below
   combat/rest/provisioning: with the coordinator holding `Looting` the exit node is inert anyway, and
   reordering it under `Resting`/encounter handlers would risk breaking the existing exit path
   (`WalkInPortalFarm` walking to `ExitLocation`).
4. **Settings + UI** — `SquadSettings.DungeonCompletionLootGraceSeconds` (0–30, default 8) and
   `DungeonCompletionLootMaxSeconds` (0–120, default 30) with fields in the "Dungeon Mode" tab.
5. **Tests** — `Tools/CopilotBuddy.PartyGrind.Tests/DungeonCompletionLootTests.cs`:
   no pending loot → exits immediately (no regression), pending loot within the cap → stays `Looting`
   with no teleport order, settle window after the loot is gone, cap expiry → exits anyway,
   `WalkInPortalFarm` never sets `TeleportOutOrder`, and `HasAnyPendingCompletionLoot` ignores
   combat/dead members.

## Not done yet

- **Phase 2 (DungeonBuddy)** — `ShouldMarkDungeonCompletedFromCurrentDungeon`,
  `CreateLfgBehavior()` teleport branches at root priority 2 and the `WoWUnit`-only
  `FindLootTarget()/CreateCorpseLootBehavior()` still teleport out before the instance is drained and
  cannot loot a chest without a script handler. This is the standalone-DungeonBuddy flavour of the same
  bug; the reported run was PartyGrind, which is why Phase 1 came first.
- **Phase 3 (content)** — `Dungeon Scripts/Burning Crusade/Hellfire Ramparts.cs` only exists in
  `output.zip`; its chest handler still latches `_lootedReinforcedFelIronChest = true` after a blind
  10 s wait instead of retrying until the loot frame opens. The engine fix above works without it.

## Validation still required

No .NET SDK is available in this environment, so `dotnet build CopilotBuddy.csproj -c Release
/p:Platform=x86` and `dotnet test Tools/CopilotBuddy.PartyGrind.Tests/CopilotBuddy.PartyGrind.Tests.csproj -c Release /p:Platform=x86`
must be run on Windows. `CONTRIBUTING.md` also requires an in-client log: 5-box Ramparts, and the log
should show `Dungeon: teleporting out of completed LFG instance` only after the tank logged
`Looting Reinforced Fel Iron Chest` (or the chest is gone), with the lockout/requeue cycle unchanged.
