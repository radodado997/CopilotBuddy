using System;
using System.Collections.Generic;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class DungeonFollowDeadlockTests
    {
        private static SquadSettings CreateDungeonSettings() => new()
        {
            BotMode = SquadBotMode.Dungeon,
            Role = SquadRole.TankLeader,
            IsCoordinator = true,
            CoordinatorName = "Bedogie",
            ExpectedMemberNamesCsv = "Bedogie,Ksionc,Bedoes,Belmondo,Sentino",
            SoftWaitDistance = 35f,
            ResumeDistance = 20f,
            HardBacktrackDistance = 65f,
            MaxPullGatherDistance = 24f,
            TradeOfferTimeoutSeconds = 12,
            EnableMageProvisioning = true,
            UseRitualTablesWhenAvailable = true,
            PreferMageFoodOverVendor = true,
            SyncTownRuns = true
        };

        private static SquadConnectedMemberSnapshot MakeClient(
            string name,
            ulong guid,
            SquadRole role,
            WoWClass wowClass,
            float x,
            float y,
            float z,
            uint mapId = 576U,
            bool insideDungeon = true,
            long nowUtcMs = 100_000L)
        {
            return new SquadConnectedMemberSnapshot
            {
                CharacterName = name,
                IsConnected = true,
                LastReceivedUtcMs = nowUtcMs,
                Handshake = new SquadHandshake
                {
                    CharacterName = name,
                    Guid = guid,
                    Role = role,
                    Class = wowClass,
                    Level = 75
                },
                LatestState = new SquadMemberState
                {
                    CharacterName = name,
                    Guid = guid,
                    Role = role,
                    Class = wowClass,
                    Level = 75,
                    MapId = mapId,
                    HasValidMap = true,
                    IsInsideDungeon = insideDungeon,
                    X = x,
                    Y = y,
                    Z = z,
                    HealthPercent = 100f,
                    PowerPercent = 100f,
                    PowerType = WoWPowerType.Mana,
                    FreeBagSlots = 20
                }
            };
        }

        [Fact]
        public void SoftWait_EscalatesToHardBacktrack_WhenFollowerStallsBetweenSoftWaitAndHardBacktrackInDungeon()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 576U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 225U, ActiveDungeonMapId = 576U };

            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 75,
                MapId = 576U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 498.45f,
                Y = 153.31f,
                Z = -29.96f,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana
            };

            var belmondo = MakeClient("Belmondo", 2UL, SquadRole.DpsRanged, WoWClass.Druid, 458.10f, 170.10f, -35.02f);
            var sentino = MakeClient("Sentino", 3UL, SquadRole.DpsRanged, WoWClass.Mage, 461.61f, 167.02f, -35.02f);
            var clients = new[] { belmondo, sentino };

            long t = 100_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsWaitingForFollowerDebounced);
            Assert.False(coord.IsHardBacktracking);

            t += 2_500L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.True(coord.IsWaitingForFollowerDebounced);
            Assert.False(coord.IsHardBacktracking);

            t += SquadCoordinatorService.SoftWaitToBacktrackEscalationMs - 1_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);

            t += 1_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.True(coord.IsHardBacktracking);

            belmondo.LatestState!.X = 495f;
            belmondo.LatestState.Y = 154f;
            belmondo.LatestState.Z = -30f;
            sentino.LatestState!.X = 496f;
            sentino.LatestState.Y = 154f;
            sentino.LatestState.Z = -30f;
            t += 3_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);
        }

        [Fact]
        public void EvaluateTick_EscalatesGatherHoldDeadZoneToHardBacktrack_WithoutExceedingSoftWait()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 601U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 204U, ActiveDungeonMapId = 601U };

            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 80,
                MapId = 601U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 536.25f,
                Y = 503.19f,
                Z = 290.15f,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana
            };

            var ksionc = MakeClient("Ksionc", 2UL, SquadRole.Healer, WoWClass.Priest, 537.38f, 535.07f, 286.71f, mapId: 601U);
            var clients = new[] { ksionc };

            long t = 100_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsWaitingForFollowerDebounced);
            Assert.False(coord.IsHardBacktracking);

            t += 2_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsWaitingForFollowerDebounced);
            Assert.False(coord.IsHardBacktracking);

            t += SquadCoordinatorService.SoftWaitToBacktrackEscalationMs - 1_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);

            t += 1_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.True(coord.IsHardBacktracking);

            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, false, true, false, false, true, true, 32.1f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, false, false, true, false, true, true, 32.1f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, true, false, false, false, true, true, 32.1f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, true, false, false, false, false, true, true, 32.1f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                false, true, false, false, false, false, false, true, true, 32.1f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, false, false, false, false, false, false, 28.0f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, false, false, false, false, true, false, 26.0f, settings.ResumeDistance));
            Assert.False(SquadCoordinatorService.ShouldEscalateDungeonGatherHoldToBacktrack(
                true, true, false, false, false, false, false, true, true, 20.0f, settings.ResumeDistance));
        }

        [Fact]
        public void EvaluateTick_DoesNotEscalateGatherHold_AfterFollowerEntersHysteresisBandBelowGatherLimit()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 601U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 204U, ActiveDungeonMapId = 601U };

            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 80,
                MapId = 601U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 536.0f,
                Y = 500.0f,
                Z = 290.0f,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana
            };

            var ksionc = MakeClient("Ksionc", 2UL, SquadRole.Healer, WoWClass.Priest, 536.0f, 532.0f, 290.0f, mapId: 601U);
            var clients = new[] { ksionc };

            long t = 100_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            t += 2_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);

            ksionc.LatestState!.Y = 526.0f;
            t += SquadCoordinatorService.SoftWaitToBacktrackEscalationMs + 5_000L;
            coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);
        }

        [Fact]
        public void EvaluateTick_DoesNotRecordBreadcrumbs_WhileLeaderIsFalling()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 601U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 204U, ActiveDungeonMapId = 601U };

            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 80,
                MapId = 601U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 529.34f,
                Y = 546.57f,
                Z = 645.27f,
                HealthPercent = 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana
            };

            var ksionc = MakeClient("Ksionc", 2UL, SquadRole.Healer, WoWClass.Priest, 529.34f, 546.57f, 645.27f, mapId: 601U);
            var clients = new[] { ksionc };

            long t = 100_000L;
            SquadLeaderState s1 = coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon, leaderIsFalling: false);
            Assert.Single(s1.Breadcrumbs);

            foreach (float fallingZ in new[] { 590.55f, 520.0f, 450.0f, 380.0f, 320.0f })
            {
                leader.X = 539.58f;
                leader.Y = 555.87f;
                leader.Z = fallingZ;
                t += 500L;
                SquadLeaderState fallingState = coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon, leaderIsFalling: true);
                Assert.Single(fallingState.Breadcrumbs);
                Assert.Equal(645.27f, fallingState.Breadcrumbs[0].Z, 2);
            }

            leader.X = 531.22f;
            leader.Y = 552.65f;
            leader.Z = 285.69f;
            t += 500L;
            SquadLeaderState landedState = coord.EvaluateTick(settings, leader, clients, profile, 0, 0, 0, 0f, t, dungeon: dungeon, leaderIsFalling: false);
            Assert.Single(landedState.Breadcrumbs);
            Assert.Equal(645.27f, landedState.Breadcrumbs[0].Z, 2);
        }

        [Fact]
        public void CanClearBacktrackPathBlocker_AllowsClearingSingleBlocker_WhenTwoFollowersAreBlockedBehindIt()
        {
            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                LeaderName = "Bedogie",
                MapId = 576U,
                X = 498.45f,
                Y = 153.31f,
                Z = -29.96f,
                Members = new List<SquadMemberSummary>
                {
                    new() { Guid = 1UL, CharacterName = "Bedogie", Role = SquadRole.TankLeader, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 498.45f, Y = 153.31f, Z = -29.96f },
                    new() { Guid = 2UL, CharacterName = "Ksionc", Role = SquadRole.Healer, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 497.27f, Y = 154.71f, Z = -30.44f },
                    new() { Guid = 3UL, CharacterName = "Bedoes", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 499.70f, Y = 154.44f, Z = -29.65f },
                    new() { Guid = 4UL, CharacterName = "Belmondo", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 458.10f, Y = 170.10f, Z = -35.02f },
                    new() { Guid = 5UL, CharacterName = "Sentino", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 461.61f, Y = 167.02f, Z = -35.02f }
                }
            };

            Assert.True(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Belmondo", blockerFound: true, blockerPackSize: 1));

            leader.Members[2].X = 459f;
            leader.Members[2].Y = 169f;
            Assert.True(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Belmondo", blockerFound: true, blockerPackSize: 2));
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Belmondo", blockerFound: true, blockerPackSize: 3));
        }

        [Fact]
        public void NexusFollowCorridor_AllowsBelmondoAndSentinoToFollowClearedBreadcrumbsPastAllianceRanger()
        {
            long now = 1_797_600_950_000L;
            var ranger = (Location: new WoWPoint(460.96f, 147.60f, -35.02f), Level: 71);
            var idleHostiles = new[] { ranger };

            var breadcrumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 1, X = 458.10f, Y = 170.10f, Z = -35.02f, TimestampUtcMs = now - 25_000L },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 2, X = 466.40f, Y = 164.35f, Z = -35.02f, TimestampUtcMs = now - 20_000L },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 3, X = 480.60f, Y = 157.03f, Z = -34.62f, TimestampUtcMs = now - 10_000L },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 4, X = 498.45f, Y = 153.31f, Z = -29.96f, TimestampUtcMs = now - 3_000L }
            };

            var belmondo = new WoWPoint(458.10f, 170.10f, -35.02f);
            var sentino = new WoWPoint(461.61f, 167.02f, -35.02f);
            var tank = new WoWPoint(498.45f, 153.31f, -29.96f);
            var path = new[]
            {
                new WoWPoint(466.40f, 164.35f, -35.02f),
                new WoWPoint(480.60f, 157.03f, -34.62f),
                tank
            };

            Assert.True(PartyGrindBot.IsPathWithinClearedTankCorridor(belmondo, path, breadcrumbs, 576U, now));
            Assert.True(PartyGrindBot.IsDungeonFollowPathSafeWithClearedCorridor(
                belmondo, path, idleHostiles, playerLevel: 75, breadcrumbs, 576U, now));
            Assert.True(PartyGrindBot.IsDungeonFollowPathSafeWithClearedCorridor(
                sentino, path, idleHostiles, playerLevel: 75, breadcrumbs, 576U, now));

            var closeHostile = (Location: new WoWPoint(466.40f, 159.0f, -35.02f), Level: 75);
            Assert.False(PartyGrindBot.IsDungeonFollowPathSafeWithClearedCorridor(
                belmondo, path, new[] { closeHostile }, playerLevel: 75, breadcrumbs, 576U, now));
        }

        [Fact]
        public void FollowHoldEscalation_TriggersAfterTenSeconds_WhenPathIsClearAtAdvanceClearance()
        {
            ulong trackedGuid = 0UL;
            long since = 0L;
            long lastEval = 0L;
            long now = 50_000L;

            Assert.False(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now));
            Assert.False(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now + 3_000L));
            Assert.False(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now + 6_000L));
            Assert.False(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now + 9_000L));
            Assert.True(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now + 10_000L));
            Assert.True(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 35f, gatherLimit: 24f, pathClearedAtAdvanceClearance: true,
                ref trackedGuid, ref since, ref lastEval, now + 10_500L));

            Assert.False(PartyGrindBot.ShouldEscalateDungeonFollowHold(
                99UL, distanceToTank: 40f, gatherLimit: 24f, pathClearedAtAdvanceClearance: false,
                ref trackedGuid, ref since, ref lastEval, now + 11_000L));
            Assert.Equal(0UL, trackedGuid);
        }

        [Fact]
        public void CombatMeleeClearance_ReducesForEngagedRangedTarget_AllowsMeleeClosePast15YardIdleHostile()
        {
            float clearance = SquadTankBridge.ResolveCombatMeleeClearance(
                "combat-melee", targetEngaged: true, targetIsRangedOrCaster: true, playerLevel: 75, minHostileLevel: 71);
            Assert.Equal(SquadDungeonService.DungeonAdvanceTrashClearance, clearance);

            var from = new WoWPoint(453.00f, 173.94f, -35.02f);
            var targetDest = new WoWPoint(460.83f, 162.66f, -35.02f);
            var idleRanger = new WoWPoint(460.96f, 147.60f, -35.02f);

            Assert.False(SquadTankBridge.IsTankChasePathSafe(from, new[] { targetDest }, new[] { idleRanger }, SquadTankBridge.TankCombatMeleeClearance));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from, new[] { targetDest }, new[] { idleRanger }, clearance));

            Assert.Equal(
                SquadTankBridge.TankCombatMeleeClearance,
                SquadTankBridge.ResolveCombatMeleeClearance("combat-melee", targetEngaged: false, targetIsRangedOrCaster: true, 75, 71));
        }

        [Fact]
        public void PetGuard_RelaxesClearanceAndRangedTankDistance_WhileBlockingUnsafeCloseHostiles()
        {
            Assert.Equal(SquadPetGuard.RangedPetMaxTankDistance, SquadPetGuard.ResolvePetMaxTankDistance(isRangedPet: true, targetTargetingSquadAndRanged: false));
            Assert.Equal(SquadPetGuard.RangedPetMaxTankDistance, SquadPetGuard.ResolvePetMaxTankDistance(isRangedPet: false, targetTargetingSquadAndRanged: true));
            Assert.Equal(SquadPetGuard.DefaultPetMaxTankDistance, SquadPetGuard.ResolvePetMaxTankDistance(isRangedPet: false, targetTargetingSquadAndRanged: false));
            Assert.True(SquadPetGuard.IsRangedPet(510U));
            Assert.False(SquadPetGuard.IsRangedPet(17252U));
            Assert.True(SquadPetGuard.IsSafeTarget(true, true, true, 13.7f, true, SquadPetGuard.RangedPetMaxTankDistance));
            Assert.False(SquadPetGuard.IsSafeTarget(true, true, true, 18.5f, true, SquadPetGuard.RangedPetMaxTankDistance));
            Assert.Equal(15f, SquadPetGuard.PetAttackPathClearance);
            Assert.Equal(15f, SquadPetGuard.GetTemporarySummonSafetyRadius("Mirror Image"));
            Assert.Equal(15f, SquadPetGuard.GetTemporarySummonSafetyRadius("Mirror"));
        }

        [Fact]
        public void Provisioning_WaitsForDungeonMapTelemetry_AndExtendsTimeoutDuringActiveRitual()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 576U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 225U, ActiveDungeonMapId = 576U };

            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 75,
                MapId = 576U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 145.87f,
                Y = -10.55f,
                Z = -16.64f,
                HealthPercent = 100f,
                PowerPercent = 100f
            };

            var sentinoStale = MakeClient("Sentino", 2UL, SquadRole.DpsRanged, WoWClass.Mage, 5725f, 605f, 649f, mapId: 571U, insideDungeon: false);
            sentinoStale.LatestState!.CanProvideMageFood = true;
            sentinoStale.LatestState.CanProvideMageDrink = true;
            var bedoesStale = MakeClient("Bedoes", 3UL, SquadRole.DpsRanged, WoWClass.Warlock, 5726f, 605f, 649f, mapId: 571U, insideDungeon: false);
            bedoesStale.LatestState!.WantsFood = true;
            bedoesStale.LatestState.WantsDrink = true;

            long t = 200_000L;
            var staleTick = coord.EvaluateTick(settings, leader, new[] { sentinoStale, bedoesStale }, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.Empty(staleTick.ActiveProvisionerName);

            sentinoStale.LatestState.MapId = 576U;
            sentinoStale.LatestState.IsInsideDungeon = true;
            sentinoStale.LatestState.X = 145.87f;
            sentinoStale.LatestState.Y = -10.55f;
            sentinoStale.LatestState.Z = -16.64f;
            bedoesStale.LatestState.MapId = 576U;
            bedoesStale.LatestState.IsInsideDungeon = true;
            bedoesStale.LatestState.X = 146.01f;
            bedoesStale.LatestState.Y = -7.26f;
            bedoesStale.LatestState.Z = -16.64f;

            t += 1_000L;
            var assigned = coord.EvaluateTick(settings, leader, new[] { sentinoStale, bedoesStale }, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.Equal("Sentino", assigned.ActiveProvisionerName);
            Assert.Equal("Bedoes", assigned.ActiveTradeTargetName);

            sentinoStale.LatestState.IsProvisioningBusy = true;
            var stillActiveAt16s = coord.EvaluateTick(settings, leader, new[] { sentinoStale, bedoesStale }, profile, 0, 0, 0, 0f, t + 16_000L, dungeon: dungeon);
            Assert.Equal("Sentino", stillActiveAt16s.ActiveProvisionerName);

            var timedOutAt26s = coord.EvaluateTick(settings, leader, new[] { sentinoStale, bedoesStale }, profile, 0, 0, 0, 0f, t + 26_000L, dungeon: dungeon);
            Assert.Empty(timedOutAt26s.ActiveProvisionerName);
        }

        [Fact]
        public void ClearedCorridorTrust_RejectsStackedUpperRouteOverRamp_AndProvisionClearsOnMapChange()
        {
            long now = 300_000L;
            var rampBreadcrumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 1, X = 100f, Y = 100f, Z = 10f, TimestampUtcMs = now - 5_000L },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 2, X = 140f, Y = 100f, Z = 30f, TimestampUtcMs = now - 2_000L }
            };
            var upperOrigin = new WoWPoint(104f, 100f, 30f);
            var upperPath = new[] { new WoWPoint(112f, 100f, 30f) };
            Assert.False(PartyGrindBot.IsPathWithinClearedTankCorridor(upperOrigin, upperPath, rampBreadcrumbs, 576U, now));

            var onRampOrigin = new WoWPoint(110f, 100f, 15f);
            var onRampPath = new[] { new WoWPoint(130f, 100f, 25f) };
            Assert.True(PartyGrindBot.IsPathWithinClearedTankCorridor(onRampOrigin, onRampPath, rampBreadcrumbs, 576U, now));

            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 576U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 225U, ActiveDungeonMapId = 576U };
            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 75,
                MapId = 576U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 145f,
                Y = -10f,
                Z = -16f,
                HealthPercent = 100f,
                PowerPercent = 100f
            };
            var mage = MakeClient("Sentino", 2UL, SquadRole.DpsRanged, WoWClass.Mage, 145f, -10f, -16f);
            mage.LatestState!.CanProvideMageDrink = true;
            var receiver = MakeClient("Bedoes", 3UL, SquadRole.DpsRanged, WoWClass.Warlock, 146f, -9f, -16f);
            receiver.LatestState!.WantsDrink = true;

            var assigned = coord.EvaluateTick(settings, leader, new[] { mage, receiver }, profile, 0, 0, 0, 0f, now, dungeon: dungeon);
            Assert.Equal("Sentino", assigned.ActiveProvisionerName);

            mage.LatestState.IsProvisioningBusy = true;
            receiver.LatestState.MapId = 571U;
            receiver.LatestState.IsInsideDungeon = false;
            var released = coord.EvaluateTick(settings, leader, new[] { mage, receiver }, profile, 0, 0, 0, 0f, now + 1_000L, dungeon: dungeon);
            Assert.Empty(released.ActiveProvisionerName);
        }

        [Fact]
        public void CanClearBacktrackPathBlocker_RejectsWhenTrailingHealerNeedsRest()
        {
            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                LeaderName = "Bedogie",
                MapId = 576U,
                X = 498.45f,
                Y = 153.31f,
                Z = -29.96f,
                Members = new List<SquadMemberSummary>
                {
                    new() { Guid = 1UL, CharacterName = "Bedogie", Role = SquadRole.TankLeader, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 498.45f, Y = 153.31f, Z = -29.96f },
                    new() { Guid = 2UL, CharacterName = "Bedoes", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 499.70f, Y = 154.44f, Z = -29.65f },
                    new() { Guid = 3UL, CharacterName = "Ksionc", Role = SquadRole.Healer, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 458.10f, Y = 170.10f, Z = -35.02f, NeedsRest = true }
                }
            };

            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Ksionc", blockerFound: true, blockerPackSize: 2));
        }

        [Fact]
        public void NexusCrystallineFrayer_AllowsEngagedSoleFrayerToBreakCombat_WhileExcludingIdleSeedPodAndOffTarget()
        {
            Assert.True(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U, inCombat: false, targetingSquad: false, isSeedPod: false, hasEngagedNonFrayerInCombat: false));
            Assert.True(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U, inCombat: true, targetingSquad: true, isSeedPod: true, hasEngagedNonFrayerInCombat: false));
            Assert.True(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U, inCombat: true, targetingSquad: true, isSeedPod: false, hasEngagedNonFrayerInCombat: true));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U, inCombat: true, targetingSquad: false, isSeedPod: false, hasEngagedNonFrayerInCombat: false));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U, inCombat: false, targetingSquad: true, isSeedPod: false, hasEngagedNonFrayerInCombat: false));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(574U, 26793U, inCombat: false, targetingSquad: false, isSeedPod: false, hasEngagedNonFrayerInCombat: true));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(576U, 26794U, inCombat: false, targetingSquad: false, isSeedPod: false, hasEngagedNonFrayerInCombat: true));
        }

        [Fact]
        public void DungeonBridgeBacklineValidation_RejectsOffBridgeDriftDropAndEdge_AllowsSlopedBridgeCenter()
        {
            var tankOnBridge = new WoWPoint(633.82f, 11.66f, -8.48f);
            var sentinoOnBridge = new WoWPoint(633.00f, 24.00f, -13.00f);

            var offBridgeDest = new WoWPoint(644.01f, 28.87f, -8.48f);
            var clampedEdgePath = new[] { new WoWPoint(635.60f, 26.00f, -13.20f) };
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                sentinoOnBridge, offBridgeDest, tankOnBridge, clampedEdgePath, partial: false));

            var dropOffPath = new[] { new WoWPoint(635.69f, 26.00f, -13.50f), new WoWPoint(636.20f, 26.50f, -35.82f) };
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                sentinoOnBridge, new WoWPoint(636.20f, 26.50f, -35.82f), tankOnBridge, dropOffPath, partial: false));

            var edgeDest = new WoWPoint(628.66f, 40.30f, -17.58f);
            var ksioncOnBridge = new WoWPoint(629.37f, 40.15f, -19.37f);
            var edgePath = new[] { edgeDest };
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                ksioncOnBridge, edgeDest, new WoWPoint(631.50f, 32.00f, -16.00f), edgePath, partial: false,
                wallDistanceProvider: _ => 0.9f));

            var safeCenterDest = new WoWPoint(632.80f, 28.00f, -14.20f);
            var slopedBridgePath = new[] { new WoWPoint(633.00f, 26.00f, -13.60f), safeCenterDest };
            Assert.True(PartyGrindBot.IsSafeDungeonNavigatedPath(
                sentinoOnBridge, safeCenterDest, tankOnBridge, slopedBridgePath, partial: false,
                wallDistanceProvider: _ => 3.2f));
        }

        [Fact]
        public void IsSafeDungeonNavigatedPath_AllowsGradualStairSegment_StillRejectsSteepDrop()
        {
            var stairTop = new WoWPoint(1850.96f, 641.05f, 172.61f);
            var stairBottom = new WoWPoint(1838.56f, 640.07f, 164.94f);
            Assert.True(PartyGrindBot.IsSafeDungeonNavigatedPath(
                stairTop, stairBottom, stairBottom, new[] { stairBottom }, partial: false));

            var steepBottom = new WoWPoint(1848.96f, 641.05f, 164.94f);
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                stairTop, steepBottom, steepBottom, new[] { steepBottom }, partial: false));

            var tooDeepBottom = new WoWPoint(1830.96f, 641.05f, 159.61f);
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                stairTop, tooDeepBottom, tooDeepBottom, new[] { tooDeepBottom }, partial: false));
        }

        [Fact]
        public void IsSafeDungeonNavigatedPath_RejectsSteepUpwardJump_AllowsGradualUpwardStairs()
        {
            var floorOrigin = new WoWPoint(1899.85f, 784.72f, 38.65f);
            var floatingDest = new WoWPoint(1899.92f, 784.99f, 45.67f);
            Assert.False(PartyGrindBot.IsSafeDungeonNavigatedPath(
                floorOrigin, floatingDest, floatingDest, new[] { floatingDest }, partial: false));

            var stairBottom = new WoWPoint(1901.93f, 770.50f, 40.50f);
            var stairMid = new WoWPoint(1898.72f, 766.75f, 43.65f);
            Assert.True(PartyGrindBot.IsSafeDungeonNavigatedPath(
                stairBottom, stairMid, stairMid, new[] { stairMid }, partial: false));
        }

        [Fact]
        public void ResolveFollowRouteReferencePos_UsesCandidateForBreadcrumbsAndLeaderForOffset()
        {
            var leaderPos = new WoWPoint(1626.84f, 815.02f, 122.10f);
            var offsetFollowPos = new WoWPoint(1630.00f, 812.00f, 122.10f);
            var corridorBreadcrumb = new WoWPoint(1838.56f, 640.07f, 164.94f);

            Assert.Equal(leaderPos, PartyGrindBot.ResolveFollowRouteReferencePos(offsetFollowPos, leaderPos, offsetFollowPos));
            Assert.Equal(corridorBreadcrumb, PartyGrindBot.ResolveFollowRouteReferencePos(corridorBreadcrumb, leaderPos, offsetFollowPos));
            Assert.Equal(leaderPos, PartyGrindBot.ResolveFollowRouteReferencePos(leaderPos, leaderPos, offsetFollowPos));
        }

        [Fact]
        public void ComputeDungeonStandoffPosition_FallsBackToZeroLateralOnNarrowBridgeBreadcrumb()
        {
            var tank = new WoWPoint(633.82f, 11.66f, -8.48f);
            var focus = new WoWPoint(633.82f, 5.00f, -7.50f);
            var breadcrumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 576U, X = 633.82f, Y = 29.66f, Z = -14.00f }
            };

            bool BridgeOnlySafe(WoWPoint pt) => MathF.Abs(pt.X - 633.82f) <= 1.0f;

            WoWPoint chosen = SquadFormationService.ComputeDungeonStandoffPosition(
                tank,
                tankFacingRadians: -MathF.PI / 2f,
                focus,
                breadcrumbs,
                mapId: 576U,
                standoffDistance: 18f,
                backlineSlotIndex: 0,
                totalBacklineCount: 3,
                lineOfSightCheck: null,
                isReachableCheck: BridgeOnlySafe,
                isPointSafe: BridgeOnlySafe);

            Assert.NotEqual(WoWPoint.Zero, chosen);
            Assert.InRange(MathF.Abs(chosen.X - 633.82f), 0f, 1.0f);
            Assert.Equal(-14.00f, chosen.Z, 2);
        }

        [Fact]
        public void CombatMeleeClearance_ReducesForPriorityEncounterTrapChaoticRiftWithoutMana()
        {
            Assert.True(SquadTankBridge.ShouldUseReducedCombatMeleeClearance(
                targetEntry: 26918U, targetMaxMana: 0, targetIsCasting: false, targetChanneledCastingSpellId: 0));
            Assert.False(SquadTankBridge.ShouldUseReducedCombatMeleeClearance(
                targetEntry: 26734U, targetMaxMana: 0, targetIsCasting: false, targetChanneledCastingSpellId: 0));

            bool reduced = SquadTankBridge.ShouldUseReducedCombatMeleeClearance(26918U, 0, false, 0);
            float clearance = SquadTankBridge.ResolveCombatMeleeClearance(
                "combat-melee", targetEngaged: true, targetIsRangedOrCaster: reduced, playerLevel: 75, minHostileLevel: 72);
            Assert.Equal(SquadDungeonService.DungeonAdvanceTrashClearance, clearance);
        }

        [Fact]
        public void PrePullCrowdControl_CandidateSelection_PrefersExistingOwnMarkerAndAvoidsOtherPlannedMarkers()
        {
            var plannedMarkers = new[] { 2, 3 };

            int ownAffinity = SquadPrePullCrowdControl.ResolveCcCandidateMarkerAffinity(3, 3, plannedMarkers);
            int unmarkedAffinity = SquadPrePullCrowdControl.ResolveCcCandidateMarkerAffinity(3, 0, plannedMarkers);
            int otherMarkerAffinity = SquadPrePullCrowdControl.ResolveCcCandidateMarkerAffinity(3, 2, plannedMarkers);

            Assert.True(ownAffinity > unmarkedAffinity);
            Assert.True(unmarkedAffinity > otherMarkerAffinity);

            Assert.True(SquadPrePullCrowdControl.IsBetterCcCandidate(
                candidateMarkerAffinity: ownAffinity, candidateScore: 22f, candidateGuid: 900UL,
                currentMarkerAffinity: otherMarkerAffinity, currentScore: 14f, currentGuid: 100UL));
            Assert.True(SquadPrePullCrowdControl.IsBetterCcCandidate(
                candidateMarkerAffinity: unmarkedAffinity, candidateScore: 20f, candidateGuid: 900UL,
                currentMarkerAffinity: otherMarkerAffinity, currentScore: 12f, currentGuid: 100UL));
            Assert.False(SquadPrePullCrowdControl.IsBetterCcCandidate(
                candidateMarkerAffinity: otherMarkerAffinity, candidateScore: 12f, candidateGuid: 100UL,
                currentMarkerAffinity: ownAffinity, currentScore: 22f, currentGuid: 900UL));
        }

        [Fact]
        public void Provisioning_RetainsRitualTimeoutWindowAndAvoidsFalseHealthstoneUnavailableAfterReceiverSatisfied()
        {
            Assert.Equal(
                SquadCoordinatorService.ActiveRitualProvisionTimeoutMs,
                SquadCoordinatorService.ResolveProvisionTimeoutMs(
                    baseTimeoutMs: 15_000L,
                    assignedFoodOrDrink: false,
                    assignedHealthstone: true,
                    providerBusy: false,
                    ritualPending: false,
                    receiverStillNeeds: false,
                    usedRitualWindow: true));

            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();
            settings.EnableWarlockHealthstones = true;
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 576U };
            var dungeon = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 225U, ActiveDungeonMapId = 576U };
            var leader = new SquadMemberState
            {
                CharacterName = "Bedogie",
                Guid = 1UL,
                Role = SquadRole.TankLeader,
                Class = WoWClass.Paladin,
                Level = 75,
                MapId = 576U,
                HasValidMap = true,
                IsInsideDungeon = true,
                X = 145f,
                Y = -10f,
                Z = -16f,
                HealthPercent = 100f,
                PowerPercent = 100f,
                FreeBagSlots = 20,
                WantsHealthstone = true
            };
            var warlock = MakeClient("Bedoes", 2UL, SquadRole.DpsRanged, WoWClass.Warlock, 146f, -10f, -16f);
            warlock.LatestState!.CanProvideHealthstone = true;
            warlock.LatestState.HealthstoneMinReceiverLevel = 60;

            long t = 400_000L;
            var assigned = coord.EvaluateTick(settings, leader, new[] { warlock }, profile, 0, 0, 0, 0f, t, dungeon: dungeon);
            Assert.Equal("Bedoes", assigned.ActiveProvisionerName);
            Assert.Equal("Bedogie", assigned.ActiveTradeTargetName);

            warlock.LatestState.IsHealthstoneRitualPending = true;
            warlock.LatestState.IsProvisioningBusy = true;
            var duringRitual = coord.EvaluateTick(settings, leader, new[] { warlock }, profile, 0, 0, 0, 0f, t + 10_000L, dungeon: dungeon);
            Assert.Equal("Bedoes", duringRitual.ActiveProvisionerName);

            warlock.LatestState.IsHealthstoneRitualPending = false;
            warlock.LatestState.CanProvideHealthstone = false;
            leader.WantsHealthstone = false;
            var finishingTradeAt16s = coord.EvaluateTick(settings, leader, new[] { warlock }, profile, 0, 0, 0, 0f, t + 16_000L, dungeon: dungeon);
            Assert.Equal("Bedoes", finishingTradeAt16s.ActiveProvisionerName);

            warlock.LatestState.IsProvisioningBusy = false;
            var completed = coord.EvaluateTick(settings, leader, new[] { warlock }, profile, 0, 0, 0, 0f, t + 17_000L, dungeon: dungeon);
            Assert.Empty(completed.ActiveProvisionerName);

            warlock.LatestState.CanProvideHealthstone = true;
            leader.WantsHealthstone = true;
            var reassignedWithoutCooldown = coord.EvaluateTick(settings, leader, new[] { warlock }, profile, 0, 0, 0, 0f, t + 17_500L, dungeon: dungeon);
            Assert.Equal("Bedoes", reassignedWithoutCooldown.ActiveProvisionerName);
            Assert.Equal("Bedogie", reassignedWithoutCooldown.ActiveTradeTargetName);
        }

        [Fact]
        public void AvoidanceEscape_EnforcesMandatoryValidatorEvenDuringRelaxedPass_AndBacktrackBlockerRespectsLootWindow()
        {
            var origin = new WoWPoint(100f, 200f, 0f);
            var avoids = new[] { new global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone(origin, 5f) };
            int mandatoryCalls = 0;
            WoWPoint escaped = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.SelectSafeEscapePoint(
                origin,
                minDistance: 6f,
                avoids,
                isPointInAvoidance: pt => pt.Distance2D(origin) <= 5f,
                canNavigate: (_, _) => true,
                isPointSafeExtra: _ => false,
                adjustHeight: pt => pt,
                isPointPreferred: null,
                isPointMandatorySafe: _ =>
                {
                    mandatoryCalls++;
                    return false;
                });
            Assert.True(mandatoryCalls > 0);
            Assert.Equal(origin, escaped);

            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                LeaderName = "Bedogie",
                MapId = 576U,
                X = 498.45f,
                Y = 153.31f,
                Z = -29.96f,
                IsLootWindowActive = true,
                Members = new List<SquadMemberSummary>
                {
                    new() { Guid = 1UL, CharacterName = "Bedogie", Role = SquadRole.TankLeader, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 498.45f, Y = 153.31f, Z = -29.96f },
                    new() { Guid = 2UL, CharacterName = "Ksionc", Role = SquadRole.Healer, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 497.27f, Y = 154.71f, Z = -30.44f },
                    new() { Guid = 3UL, CharacterName = "Bedoes", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 499.70f, Y = 154.44f, Z = -29.65f },
                    new() { Guid = 4UL, CharacterName = "Belmondo", Role = SquadRole.DpsRanged, IsConnected = true, HasTelemetry = true, MapId = 576U, X = 458.10f, Y = 170.10f, Z = -35.02f }
                }
            };
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Belmondo", blockerFound: true, blockerPackSize: 1));
            leader.IsLootWindowActive = false;
            leader.ActiveProvisionerName = "Sentino";
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, maxPullGatherDistance: 24f, trailingMemberName: "Belmondo", blockerFound: true, blockerPackSize: 1));
        }

        [Fact]
        public void NexusTelestraFourMobPack_IncludedTransitivelyForPullApproachAndPrePullCc_WhileBlockingSeparatePacks()
        {
            var steward = (Guid: 780UL, Location: new WoWPoint(577.02f, 67.40f, -16.64f));
            var ascendant = (Guid: 338UL, Location: new WoWPoint(580.11f, 63.02f, -16.64f));
            var initiate1 = (Guid: 559UL, Location: new WoWPoint(582.52f, 67.78f, -16.64f));
            var initiate2 = (Guid: 560UL, Location: new WoWPoint(583.91f, 72.94f, -16.64f));
            var separatePackMob = (Guid: 999UL, Location: new WoWPoint(598.00f, 82.00f, -16.64f));

            var idleAroundAscendant = new[] { steward, initiate1, initiate2, separatePackMob };
            int connectedPackSize = SquadTankBridge.CountConnectedPullPackSize(
                ascendant.Guid, ascendant.Location, idleAroundAscendant);
            Assert.Equal(4, connectedPackSize);

            var tankPullExempt = SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "pull-approach", ascendant.Guid, 26734U, targetEngaged: false, ascendant.Location, idleAroundAscendant, connectedPackSize);
            Assert.Contains(steward.Guid, tankPullExempt);
            Assert.Contains(initiate1.Guid, tankPullExempt);
            Assert.Contains(initiate2.Guid, tankPullExempt);
            Assert.DoesNotContain(separatePackMob.Guid, tankPullExempt);

            var prePullCcExempt = SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "prepull-cc", ascendant.Guid, 26734U, targetEngaged: false, ascendant.Location, idleAroundAscendant, connectedPackSize);
            Assert.Contains(steward.Guid, prePullCcExempt);
            Assert.Contains(initiate1.Guid, prePullCcExempt);
            Assert.Contains(initiate2.Guid, prePullCcExempt);
            Assert.DoesNotContain(separatePackMob.Guid, prePullCcExempt);

            Assert.Equal(SquadTankBridge.PrePullCcApproachClearance, SquadTankBridge.ResolvePrePullCcPackMemberClearance(75, 75));
            Assert.Equal(SquadDungeonService.DungeonAdvanceTrashClearance, SquadTankBridge.ResolvePrePullCcPackMemberClearance(75, 71));
            Assert.Equal(SquadTankBridge.PrePullCcPackMemberMinClearance, SquadTankBridge.ResolvePrePullCcPackMemberClearance(75, 73));

            var megaPack = new[]
            {
                steward, initiate1, initiate2,
                (Guid: 561UL, Location: new WoWPoint(584.50f, 70.00f, -16.64f)),
                (Guid: 562UL, Location: new WoWPoint(581.50f, 65.00f, -16.64f))
            };
            Assert.Equal(6, SquadTankBridge.CountConnectedPullPackSize(ascendant.Guid, ascendant.Location, megaPack));
            Assert.Empty(SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "pull-approach", ascendant.Guid, 26734U, targetEngaged: false, ascendant.Location, megaPack, 6));
        }

        [Fact]
        public void PrePullCrowdControl_EvaluateMarkerSetLuaResult_AcceptsAsyncServerEchoAndDetectsConflicts()
        {
            Assert.True(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(100, wantedMarker: 2, out int asyncMarker, out bool asyncConflict));
            Assert.Equal(2, asyncMarker);
            Assert.False(asyncConflict);

            Assert.True(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(3, wantedMarker: 3, out int immediateMarker, out bool immediateConflict));
            Assert.Equal(3, immediateMarker);
            Assert.False(immediateConflict);

            Assert.False(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(-4, wantedMarker: 2, out int conflictMarker, out bool hasConflict));
            Assert.Equal(4, conflictMarker);
            Assert.True(hasConflict);

            Assert.False(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(-99, wantedMarker: 2, out int mismatchMarker, out bool mismatchConflict));
            Assert.Equal(0, mismatchMarker);
            Assert.False(mismatchConflict);

            Assert.False(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(0, wantedMarker: 2, out int zeroMarker, out bool zeroConflict));
            Assert.Equal(0, zeroMarker);
            Assert.False(zeroConflict);
        }
    }
}
