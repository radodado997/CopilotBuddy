using System;
using System.Collections.Generic;
using Bots.DungeonBuddy;
using Bots.DungeonBuddy.Enums;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    [Collection("DungeonBossManager")]
    public sealed class IngvarAndLfgTownRunTests : IDisposable
    {
        public IngvarAndLfgTownRunTests()
        {
            SquadContext.Reset();
            BossManager.Reset();
        }

        public void Dispose()
        {
            SquadContext.Reset();
            BossManager.Reset();
        }

        [Fact]
        public void LfgProposalFailure_IsIgnoredOutsideWorldAndDuringPendingSuccess()
        {
            Assert.False(LfgManager.ShouldHandleProposalFailed(
                isInWorld: false, proposalSucceeded: false, postProposalTimerFinished: true));
            Assert.False(LfgManager.ShouldHandleProposalFailed(
                isInWorld: true, proposalSucceeded: true, postProposalTimerFinished: false));
            Assert.True(LfgManager.ShouldHandleProposalFailed(
                isInWorld: true, proposalSucceeded: true, postProposalTimerFinished: true));
            Assert.True(LfgManager.ShouldHandleProposalFailed(
                isInWorld: true, proposalSucceeded: false, postProposalTimerFinished: false));
        }

        private static SquadSettings CreateLfgSettings(SquadDungeonEntryMode mode = SquadDungeonEntryMode.LfgRandomNormal) =>
            new()
            {
                BotMode = SquadBotMode.Dungeon,
                DungeonEntryMode = mode,
                DungeonLootMode = SquadDungeonLootMode.BossesOnly,
                KillOptionalBosses = false,
                AllowPartialSquadLfg = true,
                Role = SquadRole.TankLeader,
                IsCoordinator = true,
                CoordinatorName = "TankA",
                ExpectedMemberNamesCsv = "TankA,HealB,DpsC",
                SyncTownRuns = true
            };

        private static SquadMemberState MakeState(
            string name,
            ulong guid,
            SquadRole role,
            WoWClass wowClass,
            uint mapId,
            bool insideDungeon,
            bool needsRepair = false,
            bool townComplete = false,
            float x = 100f,
            float y = 200f) =>
            new()
            {
                CharacterName = name,
                Guid = guid,
                Role = role,
                Class = wowClass,
                Level = 72,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana,
                FreeBagSlots = 20,
                LowestDurabilityPct = needsRepair ? 12f : 90f,
                NeedsRepair = needsRepair,
                TownTasksComplete = townComplete,
                MapId = mapId,
                X = x,
                Y = y,
                Z = 0f,
                IsInsideDungeon = insideDungeon,
                HasDungeonTelemetry = true
            };

        private static SquadConnectedMemberSnapshot Wrap(SquadMemberState state, long ts = 10_000L) =>
            new()
            {
                CharacterName = state.CharacterName,
                IsConnected = true,
                LastReceivedUtcMs = ts,
                Handshake = new SquadHandshake
                {
                    CharacterName = state.CharacterName,
                    Guid = state.Guid,
                    Role = state.Role,
                    Class = state.Class,
                    Level = state.Level
                },
                LatestState = state
            };

        [Fact]
        public void ShouldMarkObservedDeadBoss_DelaysIngvarUntilGraceOrLfgCompletion()
        {
            long firstSeen = 0L;
            Assert.False(BossManager.ShouldMarkObservedDeadBoss(23954U, unitIsDead: true, isLfgCompleted: false, nowUtcMs: 1_000L, ref firstSeen));
            Assert.Equal(1_000L, firstSeen);

            Assert.False(BossManager.ShouldMarkObservedDeadBoss(23954U, unitIsDead: true, isLfgCompleted: false, nowUtcMs: 15_000L, ref firstSeen));
            Assert.Equal(1_000L, firstSeen);

            Assert.False(BossManager.ShouldMarkObservedDeadBoss(23954U, unitIsDead: false, isLfgCompleted: false, nowUtcMs: 16_000L, ref firstSeen));
            Assert.Equal(0L, firstSeen);

            Assert.False(BossManager.ShouldMarkObservedDeadBoss(31673U, unitIsDead: true, isLfgCompleted: false, nowUtcMs: 20_000L, ref firstSeen));
            Assert.True(BossManager.ShouldMarkObservedDeadBoss(31673U, unitIsDead: true, isLfgCompleted: false, nowUtcMs: 20_000L + BossManager.MultiPhaseDeadBossGraceMs, ref firstSeen));

            long instantFirstSeen = 0L;
            Assert.True(BossManager.ShouldMarkObservedDeadBoss(23954U, unitIsDead: true, isLfgCompleted: true, nowUtcMs: 30_000L, ref instantFirstSeen));
            Assert.True(BossManager.ShouldMarkObservedDeadBoss(23953U, unitIsDead: true, isLfgCompleted: false, nowUtcMs: 30_000L, ref instantFirstSeen));
        }

        [Fact]
        public void ReconcileAliveBosses_RestoresFalselyMarkedIngvarToAlive()
        {
            BossManager.RegisterBoss(23953U, "Prince Keleseth", isOptional: false, isFinal: false);
            BossManager.RegisterBoss(23954U, "Ingvar the Plunderer", isOptional: false, isFinal: true);

            BossManager.MarkBossDead(23953U);
            BossManager.MarkBossDead(23954U);
            Assert.Null(BossManager.CurrentBoss);
            Assert.True(BossManager.Bosses[1].IsDead);

            int restored = BossManager.ReconcileAliveBosses(new[] { 23954U });
            Assert.Equal(1, restored);
            Assert.False(BossManager.Bosses[1].IsDead);
            Assert.Equal(23954U, BossManager.CurrentBoss?.EntryId);
            Assert.DoesNotContain(23954U, BossManager.KilledBossIds);
            Assert.Contains(23953U, BossManager.KilledBossIds);
        }

        [Fact]
        public void ReconcileAliveBosses_DoesNotRestoreOrdinaryBossFromMatchingLiveAdd()
        {
            BossManager.RegisterBoss(26624U, "Wretched Belcher", isOptional: false, isFinal: false);
            BossManager.MarkBossDead(26624U);
            Assert.True(BossManager.Bosses.Last(b => b.EntryId == 26624U).IsDead);

            int restored = BossManager.ReconcileAliveBosses(new[] { 26624U });

            Assert.Equal(0, restored);
            Assert.True(BossManager.Bosses.Last(b => b.EntryId == 26624U).IsDead);
        }

        [Fact]
        public void ShouldAllowDungeonTownRun_AllowsInsideLfgRepairAndBlocksWalkInOrPug()
        {
            Assert.True(SquadCoordinatorService.ShouldAllowDungeonTownRun(
                isDungeonMode: true,
                entryMode: SquadDungeonEntryMode.LfgRandomNormal,
                hasRandomPartyMembers: false,
                anyInsideDungeon: true,
                anyInCombat: false,
                anyDead: false,
                resetPhase: SquadDungeonResetPhase.Idle,
                dungeonCompleted: false,
                awaitingCompletionLoot: false,
                anyNeedsRepair: true,
                hasExplicitTownRequest: false));

            Assert.False(SquadCoordinatorService.ShouldAllowDungeonTownRun(
                isDungeonMode: true,
                entryMode: SquadDungeonEntryMode.LfgRandomNormal,
                hasRandomPartyMembers: false,
                anyInsideDungeon: true,
                anyInCombat: false,
                anyDead: false,
                resetPhase: SquadDungeonResetPhase.Idle,
                dungeonCompleted: false,
                awaitingCompletionLoot: false,
                anyNeedsRepair: false,
                hasExplicitTownRequest: false));

            Assert.False(SquadCoordinatorService.ShouldAllowDungeonTownRun(
                isDungeonMode: true,
                entryMode: SquadDungeonEntryMode.WalkInPortalFarm,
                hasRandomPartyMembers: false,
                anyInsideDungeon: true,
                anyInCombat: false,
                anyDead: false,
                resetPhase: SquadDungeonResetPhase.Idle,
                dungeonCompleted: false,
                awaitingCompletionLoot: false,
                anyNeedsRepair: true,
                hasExplicitTownRequest: true));

            Assert.False(SquadCoordinatorService.ShouldAllowDungeonTownRun(
                isDungeonMode: true,
                entryMode: SquadDungeonEntryMode.LfgRandomNormal,
                hasRandomPartyMembers: true,
                anyInsideDungeon: true,
                anyInCombat: false,
                anyDead: false,
                resetPhase: SquadDungeonResetPhase.Idle,
                dungeonCompleted: false,
                awaitingCompletionLoot: false,
                anyNeedsRepair: true,
                hasExplicitTownRequest: false));

            Assert.False(SquadCoordinatorService.ShouldAllowDungeonTownRun(
                isDungeonMode: true,
                entryMode: SquadDungeonEntryMode.LfgRandomNormal,
                hasRandomPartyMembers: false,
                anyInsideDungeon: true,
                anyInCombat: false,
                anyDead: false,
                resetPhase: SquadDungeonResetPhase.Idle,
                dungeonCompleted: true,
                awaitingCompletionLoot: false,
                anyNeedsRepair: true,
                hasExplicitTownRequest: false));
        }

        [Fact]
        public void IsManualOrRepairDungeonRequest_RejectsAutoSellOnlyAndAcceptsRepairOrManual()
        {
            Assert.False(SquadCoordinatorService.IsManualOrRepairDungeonRequest(null));
            Assert.False(SquadCoordinatorService.IsManualOrRepairDungeonRequest(new SquadTownRunRequest { Reason = "Sell,Buy" }));
            Assert.False(SquadCoordinatorService.IsManualOrRepairDungeonRequest(new SquadTownRunRequest { Reason = "Train,Mail" }));
            Assert.True(SquadCoordinatorService.IsManualOrRepairDungeonRequest(new SquadTownRunRequest { Reason = "Sell,Repair" }));
            Assert.True(SquadCoordinatorService.IsManualOrRepairDungeonRequest(new SquadTownRunRequest { Reason = "Manual" }));
        }

        [Fact]
        public void Coordinator_LfgDungeonRepair_TransitionsToTownRunWhileInside_ThenBackToQueueingOutside()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateLfgSettings();
            var profile = new SquadProfileSnapshot
            {
                TownRallyMapId = 571U,
                TownRallyX = 100f,
                TownRallyY = 200f,
                TownRallyZ = 0f
            };

            var tank = MakeState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Paladin, mapId: 574U, insideDungeon: true, needsRepair: true);
            var heal = Wrap(MakeState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, mapId: 574U, insideDungeon: true), 10_000L);
            var dps = Wrap(MakeState("DpsC", 3UL, SquadRole.DpsRanged, WoWClass.Mage, mapId: 574U, insideDungeon: true), 10_000L);
            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 202U,
                ActiveDungeonMapId = 574U,
                IsDungeonComplete = false
            };

            var townPhaseInside = coord.EvaluateTick(
                settings, tank, new[] { heal, dps }, profile, 0, 0, 0, 0f, 10_000L, dungeon: snapInside);
            Assert.Equal(SquadPhase.TownRun, townPhaseInside.Phase);

            tank.IsInsideDungeon = false;
            tank.MapId = 571U;
            heal.LatestState!.IsInsideDungeon = false;
            heal.LatestState.MapId = 571U;
            dps.LatestState!.IsInsideDungeon = false;
            dps.LatestState.MapId = 571U;
            var snapOutside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = false,
                ActiveDungeonId = 202U,
                LfgMode = "lfgparty",
                IsDungeonComplete = false
            };

            var repairingOutside = coord.EvaluateTick(
                settings, tank, new[] { heal, dps }, profile, 0, 0, 0, 0f, 12_000L, dungeon: snapOutside);
            Assert.Equal(SquadPhase.TownRun, repairingOutside.Phase);

            tank.NeedsRepair = false;
            tank.LowestDurabilityPct = 100f;
            tank.TownTasksComplete = true;
            heal.LatestState.TownTasksComplete = true;
            dps.LatestState.TownTasksComplete = true;

            var readyToTeleportBackIn = coord.EvaluateTick(
                settings, tank, new[] { heal, dps }, profile, 0, 0, 0, 0f, 14_000L, dungeon: snapOutside);
            Assert.Equal(SquadPhase.DungeonQueueing, readyToTeleportBackIn.Phase);
        }
    }
}
