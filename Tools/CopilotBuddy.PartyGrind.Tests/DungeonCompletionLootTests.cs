using System;
using System.Collections.Generic;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    [Collection("DungeonBossManager")]
    public sealed class DungeonCompletionLootTests : IDisposable
    {
        public DungeonCompletionLootTests()
        {
            SquadContext.Reset();
        }

        public void Dispose()
        {
            SquadContext.Reset();
            global::Bots.DungeonBuddy.BossManager.Reset();
        }

        [Fact]
        public void NewResetGenerationClearsOnlyTransientLootStateOnce()
        {
            int generation = 1;
            var retry = new Dictionary<ulong, long> { [123UL] = 5000L };
            int pendingClears = 0;
            Assert.False(PartyGrindBot.ResetTransientLootOnGenerationChange(
                ref generation, 1, retry, () => pendingClears++));
            Assert.True(retry.ContainsKey(123UL));
            Assert.Equal(0, pendingClears);

            Assert.True(PartyGrindBot.ResetTransientLootOnGenerationChange(
                ref generation, 2, retry, () => pendingClears++));
            Assert.Equal(2, generation);
            Assert.Empty(retry);
            Assert.Equal(1, pendingClears);

            retry[123UL] = 6000L;
            Assert.False(PartyGrindBot.ResetTransientLootOnGenerationChange(
                ref generation, 2, retry, () => pendingClears++));
            Assert.True(retry.ContainsKey(123UL));
            Assert.Equal(1, pendingClears);
        }

        [Fact]
        public void BloodFurnaceLeverIsExcludedFromLootWithoutExcludingOtherObjects()
        {
            Assert.True(PartyGrindBot.IsDungeonMechanismExcludedFromLoot(542U, 181982U));
            Assert.False(PartyGrindBot.IsDungeonMechanismExcludedFromLoot(542U, 181983U));
            Assert.False(PartyGrindBot.IsDungeonMechanismExcludedFromLoot(543U, 181982U));
        }

        private static SquadSettings CreateDungeonSettings(
            SquadDungeonEntryMode entryMode = SquadDungeonEntryMode.LfgRandomNormal)
        {
            return new SquadSettings
            {
                BotMode = SquadBotMode.Dungeon,
                DungeonEntryMode = entryMode,
                DungeonLootMode = SquadDungeonLootMode.BossesOnly,
                KillOptionalBosses = false,
                AllowPartialSquadLfg = true,
                MaxInstancesPerHour = 5,
                Role = SquadRole.TankLeader,
                IsCoordinator = true,
                CoordinatorName = "TankA",
                ExpectedMemberNamesCsv = "TankA,HealB",
                DungeonCompletionLootGraceSeconds = 8,
                DungeonCompletionLootMaxSeconds = 30
            };
        }

        private static SquadMemberState MakeMemberState(
            string name,
            ulong guid,
            SquadRole role,
            WoWClass wowClass,
            bool insideDungeon)
        {
            return new SquadMemberState
            {
                CharacterName = name,
                Guid = guid,
                Role = role,
                Class = wowClass,
                Level = 60,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana,
                FreeBagSlots = 20,
                LowestDurabilityPct = 100f,
                MapId = insideDungeon ? 543U : 0U,
                IsInsideDungeon = insideDungeon,
                HasDungeonTelemetry = true
            };
        }

        private static SquadConnectedMemberSnapshot WrapClient(SquadMemberState state, long receivedUtcMs)
        {
            return new SquadConnectedMemberSnapshot
            {
                CharacterName = state.CharacterName,
                IsConnected = true,
                LastReceivedUtcMs = receivedUtcMs,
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
        }

        private static SquadDungeonSnapshot CompletedRampartsSnapshot(int killedBosses = 4) => new SquadDungeonSnapshot
        {
            IsInsideDungeon = true,
            ActiveDungeonId = 543U,
            ActiveDungeonName = "Hellfire Ramparts",
            IsInPartyOrRaid = true,
            AllExpectedMembersInParty = true,
            IsDungeonComplete = true,
            KilledBossCount = killedBosses,
            TotalBossCount = killedBosses
        };

        [Fact]
        public void ShouldHoldCompletionExit_NoPendingLoot_ExitsImmediately()
        {
            Assert.False(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: false,
                msSinceLastPendingLoot: long.MaxValue,
                completionElapsedMs: 0L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void ShouldHoldCompletionExit_PendingLootWithinCap_Holds()
        {
            Assert.True(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: true,
                msSinceLastPendingLoot: 0L,
                completionElapsedMs: 5_000L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void ShouldHoldCompletionExit_LootClearedButSettleWindowOpen_HoldsForLateChest()
        {
            Assert.True(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: false,
                msSinceLastPendingLoot: 3_000L,
                completionElapsedMs: 9_000L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void ShouldHoldCompletionExit_LootClearedAfterSettleWindow_Exits()
        {
            Assert.False(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: false,
                msSinceLastPendingLoot: 9_000L,
                completionElapsedMs: 15_000L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void ShouldHoldCompletionExit_CapExpired_ExitsWithLootPending()
        {
            Assert.False(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: true,
                msSinceLastPendingLoot: 0L,
                completionElapsedMs: 30_000L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void ShouldHoldCompletionExit_CapDisabled_NeverHolds()
        {
            Assert.False(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: true,
                anyPendingCompletionLoot: true,
                msSinceLastPendingLoot: 0L,
                completionElapsedMs: 0L,
                settleSeconds: 8,
                maxWaitSeconds: 0));
        }

        [Fact]
        public void ShouldHoldCompletionExit_DungeonNotComplete_NeverHolds()
        {
            Assert.False(SquadCoordinatorService.ShouldHoldCompletionExit(
                dungeonCompleted: false,
                anyPendingCompletionLoot: true,
                msSinceLastPendingLoot: 0L,
                completionElapsedMs: 0L,
                settleSeconds: 8,
                maxWaitSeconds: 30));
        }

        [Fact]
        public void HasAnyPendingCompletionLoot_IgnoresMembersInCombatOrDead()
        {
            var tank = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            var heal = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true);
            Assert.False(SquadCoordinatorService.HasAnyPendingCompletionLoot(new[] { tank, heal }));

            heal.HasPendingDungeonLoot = true;
            heal.IsInCombat = true;
            Assert.False(SquadCoordinatorService.HasAnyPendingCompletionLoot(new[] { tank, heal }));

            heal.IsInCombat = false;
            heal.IsDead = true;
            Assert.False(SquadCoordinatorService.HasAnyPendingCompletionLoot(new[] { tank, heal }));

            heal.IsDead = false;
            Assert.True(SquadCoordinatorService.HasAnyPendingCompletionLoot(new[] { tank, heal }));

            heal.HasPendingDungeonLoot = false;
            heal.IsLooting = true;
            Assert.True(SquadCoordinatorService.HasAnyPendingCompletionLoot(new[] { tank, heal }));
        }

        [Fact]
        public void Coordinator_CompletedWithPendingChest_KeepsLootingInsteadOfTeleportingOut()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            leader.HasPendingDungeonLoot = true;
            var heal = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true), 10_000L);
            var snapshot = CompletedRampartsSnapshot();

            var hold = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapshot);

            Assert.True(hold.IsDungeonComplete);
            Assert.True(hold.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.Looting, hold.Phase);
            Assert.False(hold.TeleportOutOrder);
            Assert.Equal(SquadDungeonResetPhase.Completed, hold.DungeonResetPhase);

            var stillSettling = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 12_000L,
                dungeon: snapshot);
            Assert.True(stillSettling.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.Looting, stillSettling.Phase);
            Assert.False(stillSettling.TeleportOutOrder);

            leader.HasPendingDungeonLoot = false;
            var afterSettle = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 22_000L,
                dungeon: snapshot);
            Assert.False(afterSettle.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.DungeonCompleteExit, afterSettle.Phase);
            Assert.True(afterSettle.TeleportOutOrder);
            Assert.Equal(SquadDungeonResetPhase.Exiting, afterSettle.DungeonResetPhase);
        }

        [Fact]
        public void Coordinator_PendingChestAfterExitStarts_ResumesLootingUntilOriginalCap()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            var heal = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true), 10_000L);
            var snapshot = CompletedRampartsSnapshot();

            var exiting = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapshot);
            Assert.Equal(SquadPhase.DungeonCompleteExit, exiting.Phase);
            Assert.True(exiting.TeleportOutOrder);

            leader.HasPendingDungeonLoot = true;
            var hold = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 12_000L,
                dungeon: snapshot);
            Assert.True(hold.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.Looting, hold.Phase);
            Assert.Equal(SquadDungeonResetPhase.Completed, hold.DungeonResetPhase);
            Assert.False(hold.DungeonResetPendingOutside);
            Assert.False(hold.TeleportOutOrder);

            var capped = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 40_000L,
                dungeon: snapshot);
            Assert.False(capped.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.DungeonCompleteExit, capped.Phase);
            Assert.True(capped.TeleportOutOrder);
        }

        [Fact]
        public void Coordinator_CompletionLootCapExpires_ExitsWithChestStillPending()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            leader.HasPendingDungeonLoot = true;
            var heal = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true), 10_000L);
            var snapshot = CompletedRampartsSnapshot();

            coord.EvaluateTick(settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapshot);
            var stillWaiting = coord.EvaluateTick(settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 25_000L,
                dungeon: snapshot);
            Assert.True(stillWaiting.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.Looting, stillWaiting.Phase);

            var capped = coord.EvaluateTick(settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 40_000L,
                dungeon: snapshot);
            Assert.False(capped.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.DungeonCompleteExit, capped.Phase);
            Assert.True(capped.TeleportOutOrder);
        }

        [Fact]
        public void Coordinator_WalkInPortalFarm_NeverTeleportsOutDuringCompletionLootWait()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.WalkInPortalFarm);
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            leader.HasPendingDungeonLoot = true;
            var heal = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true), 10_000L);
            var snapshot = CompletedRampartsSnapshot();

            var hold = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapshot);
            Assert.True(hold.AwaitingCompletionLoot);
            Assert.Equal(SquadPhase.Looting, hold.Phase);
            Assert.False(hold.TeleportOutOrder);

            leader.HasPendingDungeonLoot = false;
            var capped = coord.EvaluateTick(
                settings, leader, new[] { heal }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 40_000L,
                dungeon: snapshot);
            Assert.Equal(SquadPhase.DungeonCompleteExit, capped.Phase);
            Assert.False(capped.TeleportOutOrder);
        }

        [Fact]
        public void Coordinator_AllOutsideAfterCompletion_DoesNotHoldForCompletionLoot()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, insideDungeon: true);
            leader.HasPendingDungeonLoot = true;
            var heal = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, insideDungeon: true);

            var insideHold = coord.EvaluateTick(
                settings, leader, new[] { WrapClient(heal, 10_000L) }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: CompletedRampartsSnapshot());
            Assert.Equal(SquadPhase.Looting, insideHold.Phase);
            Assert.True(insideHold.AwaitingCompletionLoot);

            leader.IsInsideDungeon = false;
            leader.MapId = 571U;
            leader.HasPendingDungeonLoot = true;
            heal.IsInsideDungeon = false;
            heal.MapId = 571U;
            heal.HasPendingDungeonLoot = true;
            var outsideSnapshot = new SquadDungeonSnapshot
            {
                IsInsideDungeon = false,
                IsDungeonComplete = false,
                ResetPendingOutside = true,
                IsInPartyOrRaid = true
            };

            var outsideTick = coord.EvaluateTick(
                settings, leader, new[] { WrapClient(heal, 11_000L) }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 11_000L,
                dungeon: outsideSnapshot);

            Assert.False(outsideTick.AwaitingCompletionLoot);
            Assert.NotEqual(SquadPhase.Looting, outsideTick.Phase);
            Assert.NotEqual(SquadDungeonResetPhase.Completed, outsideTick.DungeonResetPhase);
        }
    }
}
