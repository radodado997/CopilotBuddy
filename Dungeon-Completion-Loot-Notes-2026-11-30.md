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
- Consequence: this run proves the loot machinery and the instant `dungeon complete` latch, but it was
  stopped before the end-of-run teleport. The later 22:22 logs do contain that teleport — see the
  "Second run" section below.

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

## Second run (22:22 logs) — what the first iteration got wrong

The 22:22 logs are from a build that already contains the Phase 1 gate, so they show it running:

```
22:35:54.497  Reset phase: Idle -> Completed                      (Nazan dies)
22:35:54.905  Dungeon complete: holding exit for completion loot (grace=8s, cap=30s)
22:35:54.905  [PartyGrind Phase] DungeonClearing -> Looting
22:35:56.080  [PartyGrind Sync Bedogie] Resting                   (tank eats/drinks, rest branch > loot branch)
22:35:57.261  [PartyGrind Sync Bedoes] Looting Vazruden           (warlock, boss corpse)
22:35:59.955  [PartyGrind Sync Ksionc] Looting Nazan              (healer, boss corpse)
22:36:09.027  Completion loot wait over: loot collected, exiting
22:36:09.029  Dungeon: teleporting out of completed LFG instance
```

The gate opened, but it released 14 s later with the chest still unlooted. Three separate reasons:

1. **The chest never entered the loot list.** `FindEligibleLoot`/`HasPendingDungeonLoot` required the
   target to be within **25 yd of the leader**; the end chest sits on the Vazruden/Nazan platform ~30–35 yd
   from where the tank stopped (-1394, 1744). That guard (meant to stop followers wandering) also hid the
   chest from detection, so the settle window expired 8 s after the last boss corpse was looted.
2. **Rest outranks loot.** The paladin tank was low on mana and the rest decorator (root #6) sits above the
   loot decorator (root #9), so it ate/drank through the whole window and never walked to the chest.
   `IsRestingPhaseActive()` is also part of `CanRunDungeonObjectScripts`, so the script chest handler was
   blocked too.
3. **A script-owned chest is not a `CanLoot` chest.** The include filter only accepted
   `IsChest && CanLoot && !Locked` objects and `BossesOnly` mode only accepted `IsChest` objects, so a
   chest that is locked / not yet `Ready` / classified as a mineral stayed invisible to the generic path.

### Follow-up changes (second commit on this branch)

- The loot path now knows the dungeon script's `[ObjectHandler]` entries
  (`DungeonManager.GetObjectHandlerEntries()`). A registered object matches **by entry**, needs neither
  `IsChest` nor `CanLoot` nor an unlocked state, and is accepted up to `CompletionChestRadius` (60 yd)
  instead of 25 yd — in `SquadIncludeLootsFilter`, in `FindEligibleLoot` and in the pending-loot scan. That
  makes the Ramparts chest visible to the tank (the designated chest looter) so it can be walked to and
  `Interact()`ed.
- `IsRestingPhaseActive()` returns false while `AwaitingCompletionLoot` is set and an eligible loot target
  exists: the tank loots first and rests afterwards. Rest is unchanged when there is nothing to loot, and
  the gate is still time-capped.
- `RunLootBehavior` had the same 25 yd leader gate hard-coded after `FindEligibleLoot`, so a chest found at
  34 yd was handed back as `RunStatus.Failure` and never approached. Both places now share
  `MaxLootDistanceFromLeader()` (script object 60 yd, chest `LootTargeting.LootRadius`, corpse 25 yd).
- Residual risk: the settle window still starts from the last *reported* pending loot, so if every member
  already looted everything at the exact tick the instance flips to complete, the exit starts immediately and
  a chest that spawns a moment later is missed. In the reported run the corpses kept the window open, so this
  remained unchanged to avoid re-timing the existing coordinator tests.
- Defaults raised: `DungeonCompletionLootGraceSeconds` 8 → 15, `DungeonCompletionLootMaxSeconds` 30 → 60.
- **New diagnostic line** while the gate is open (coordinator, every 5 s):
  `[PartyGrind Dungeon] Completion loot scan: 185168:Reinforced Fel Iron Chest d=34 my=34 sub=Chest chest=True canLoot=True locked=False inUse=False state=Ready script=True looted=False`
  — that line settles the remaining unknown (does the chest exist, where, and how does the client classify
  it) on the next run.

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
should show
- `Completion loot scan: … Reinforced Fel Iron Chest …` lines while the gate is open (chest is seen, at what
  distance, and how the client classifies it),
- `Moving to loot Reinforced Fel Iron Chest` / `Looting Reinforced Fel Iron Chest` from the tank,
- and only then `Dungeon: teleporting out of completed LFG instance`, with the lockout/requeue cycle unchanged.

If the scan line reports `no chest or script object within 60 yd` for the whole window, the chest is not
reaching the object manager (server-side spawn delay or a different entry) and the next step is a
spawn/entry dump rather than more engine changes.
