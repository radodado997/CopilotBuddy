using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DungeonAvoidanceManager = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class UtgardeAndCrashFixTests
    {
        [Fact]
        public void WorldTransitionDescriptors_RejectsInvalidPowerTypeAndCorruptLevel()
        {
            Assert.True(WoWUnit.IsSupportedPowerType(WoWPowerType.Mana));
            Assert.True(WoWUnit.IsSupportedPowerType(WoWPowerType.Rage));
            Assert.True(WoWUnit.IsSupportedPowerType(WoWPowerType.Focus));
            Assert.True(WoWUnit.IsSupportedPowerType(WoWPowerType.Energy));
            Assert.True(WoWUnit.IsSupportedPowerType(WoWPowerType.RunicPower));
            Assert.False(WoWUnit.IsSupportedPowerType(WoWPowerType.Unknown));
            Assert.False(WoWUnit.IsSupportedPowerType((WoWPowerType)255));

            Assert.True(PartyGrindBot.HasStablePlayerDescriptors(true, true, 80, WoWPowerType.Mana));
            Assert.False(PartyGrindBot.HasStablePlayerDescriptors(true, true, 218103808, WoWPowerType.Mana));
            Assert.False(PartyGrindBot.HasStablePlayerDescriptors(true, true, 0, WoWPowerType.Mana));
            Assert.False(PartyGrindBot.HasStablePlayerDescriptors(true, true, 80, WoWPowerType.Unknown));
            Assert.False(PartyGrindBot.HasStablePlayerDescriptors(true, true, 80, (WoWPowerType)200));

            long now = 1_000_000L;
            Assert.True(PartyGrindBot.IsTransientWorldTransition(true, 0L, now, descriptorsStable: false));
            Assert.False(PartyGrindBot.IsTransientWorldTransition(true, 0L, now, descriptorsStable: true));
        }

        [Fact]
        public void RitualOfRefreshment_IsDungeonOnlyAndRequiresMultipleNeeders()
        {
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true,
                otherNeedingMemberCount: 3, isInsideDungeon: false, mageNeedsFoodOrDrink: true));

            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true,
                otherNeedingMemberCount: 1, isInsideDungeon: true, mageNeedsFoodOrDrink: false));

            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true,
                otherNeedingMemberCount: 0, isInsideDungeon: true, mageNeedsFoodOrDrink: true));

            Assert.True(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true,
                otherNeedingMemberCount: 1, isInsideDungeon: true, mageNeedsFoodOrDrink: true));

            Assert.True(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true,
                otherNeedingMemberCount: 2, isInsideDungeon: true, mageNeedsFoodOrDrink: false));
        }

        [Fact]
        public void ShouldSuppressSelfConjureForRitual_BlocksSelfConjureAfterRitualCastAndNearTable()
        {
            Assert.True(SquadProvisioningService.ShouldSuppressSelfConjureForRitual(
                useRitualTablesWhenAvailable: true, preferRitual: false, canCastRitual: false,
                ritualPending: true, tableNearby: false, startedUtcMs: 1_000L, nowUtcMs: 5_000L));

            Assert.True(SquadProvisioningService.ShouldSuppressSelfConjureForRitual(
                useRitualTablesWhenAvailable: true, preferRitual: false, canCastRitual: false,
                ritualPending: false, tableNearby: true, startedUtcMs: 0L, nowUtcMs: 50_000L));

            Assert.True(SquadProvisioningService.ShouldSuppressSelfConjureForRitual(
                useRitualTablesWhenAvailable: true, preferRitual: true, canCastRitual: false,
                ritualPending: false, tableNearby: false, startedUtcMs: 1_000L, nowUtcMs: 10_000L));

            Assert.False(SquadProvisioningService.ShouldSuppressSelfConjureForRitual(
                useRitualTablesWhenAvailable: true, preferRitual: true, canCastRitual: false,
                ritualPending: false, tableNearby: false, startedUtcMs: 1_000L, nowUtcMs: 25_000L));

            Assert.False(SquadProvisioningService.ShouldSuppressSelfConjureForRitual(
                useRitualTablesWhenAvailable: false, preferRitual: true, canCastRitual: true,
                ritualPending: true, tableNearby: true, startedUtcMs: 1_000L, nowUtcMs: 5_000L));
        }

        [Fact]
        public void ShouldDeferMageProvisioningOutsideDungeon_OnlyDefersBeforeDungeonEntryWhenMageHasRitualAndMultipleNeeders()
        {
            var settings = new SquadSettings { EnableMageProvisioning = true, UseRitualTablesWhenAvailable = true };
            var mage80 = new SquadMemberState
            {
                CharacterName = "Sentino",
                Class = WoWClass.Mage,
                Level = 80,
                CanProvideMageFood = true,
                CanProvideMageDrink = true,
                CanProvideRefreshmentRitual = true,
                WantsDrink = true
            };
            var mageNoPowder = new SquadMemberState
            {
                CharacterName = "SentinoNoPowder",
                Class = WoWClass.Mage,
                Level = 80,
                CanProvideMageFood = true,
                CanProvideMageDrink = true,
                CanProvideRefreshmentRitual = false,
                WantsDrink = true
            };
            var healer80 = new SquadMemberState
            {
                CharacterName = "Ksionc",
                Class = WoWClass.Priest,
                Level = 80,
                WantsDrink = true
            };
            var mage60 = new SquadMemberState
            {
                CharacterName = "LowMage",
                Class = WoWClass.Mage,
                Level = 60,
                CanProvideMageFood = true,
                CanProvideMageDrink = true,
                CanProvideRefreshmentRitual = false,
                WantsDrink = true
            };

            Assert.True(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(true, false, settings, new[] { mage80, healer80 }));
            Assert.False(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(true, false, settings, new[] { mageNoPowder, healer80 }));
            Assert.False(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(true, false, settings, new[] { mage80 }));
            Assert.False(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(true, true, settings, new[] { mage80, healer80 }));
            Assert.False(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(false, false, settings, new[] { mage80, healer80 }));
            Assert.False(SquadCoordinatorService.ShouldDeferMageProvisioningOutsideDungeon(true, false, settings, new[] { mage60, healer80 }));
            Assert.Equal(20.5f, PartyGrindBot.GetRangedRetreatExitRange(11.0f));
        }

        [Fact]
        public void ResolveSafePartialAdvanceStep_SkipsIneligibleBlacklistPointAndReturnsFurtherSafeStep()
        {
            var from = new Styx.Logic.Pathing.WoWPoint(0f, 0f, 0f);
            var target = new Styx.Logic.Pathing.WoWPoint(10f, 0f, 0f);
            var step = SquadDungeonService.ResolveSafePartialAdvanceStep(
                from,
                null,
                target,
                isSafeStep: p => p.X <= 6.5f,
                minProgressYards: 2.0f,
                sampleIntervalYards: 1.0f,
                isEligibleDestination: p => p.X > 3.5f);

            Assert.Equal(6.0f, step.X, precision: 2);
        }

        [Fact]
        public void ShouldRetreatRangedFromCloseTarget_RespectsRoleEngagementAndHysteresis()
        {
            Assert.True(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: true, inLineOfSpellSight: true, targetDistance: 4.0f, combatReach: 4.5f, wasRetreating: false));
            Assert.False(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: true, inLineOfSpellSight: true, targetDistance: 12.0f, combatReach: 4.5f, wasRetreating: false));
            Assert.True(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: true, inLineOfSpellSight: true, targetDistance: 12.0f, combatReach: 4.5f, wasRetreating: true));
            Assert.False(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: true, inLineOfSpellSight: true, targetDistance: 15.0f, combatReach: 4.5f, wasRetreating: true));
            Assert.False(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsMelee, engaged: true, inLineOfSpellSight: true, targetDistance: 2.0f, combatReach: 4.5f, wasRetreating: false));
            Assert.False(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: false, inLineOfSpellSight: true, targetDistance: 2.0f, combatReach: 4.5f, wasRetreating: false));
            Assert.False(PartyGrindBot.ShouldRetreatRangedFromCloseTarget(
                SquadRole.DpsRanged, engaged: true, inLineOfSpellSight: false, targetDistance: 2.0f, combatReach: 4.5f, wasRetreating: false));
        }

        [Fact]
        public void UtgardeKeepDungeonScript_CompilesCleanlyAtRuntime_AndExposesNormalAndHeroicIds()
        {
            _ = typeof(global::Bots.DungeonBuddy.Dungeon).Assembly;

            string deployedWotlkDir = Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "WotLK");
            Assert.True(File.Exists(Path.Combine(deployedWotlkDir, "Utgarde Keep.cs")));

            var loader = new Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(deployedWotlkDir, compileSource: true);
            Assert.NotNull(loader.CompilerResults);
            string errors = string.Join(Environment.NewLine,
                loader.CompilerResults!.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            var normal = loader.FirstOrDefault(d => d.DungeonId == 202U);
            var heroic = loader.FirstOrDefault(d => d.DungeonId == 242U);
            Assert.NotNull(normal);
            Assert.NotNull(heroic);

            Type ukType = normal!.GetType();
            Assert.NotNull(ukType.GetMethod("TrashHandler"));
            Assert.NotNull(ukType.GetMethod("PrinceKelesethHandler"));
            Assert.NotNull(ukType.GetMethod("SkarvaldAndDalronnHandler"));
            Assert.NotNull(ukType.GetMethod("DalronnHandler"));
            Assert.NotNull(ukType.GetMethod("IngvarHandler"));
            Assert.NotNull(ukType.GetMethod("IngvarResurrectedHandler"));
            Assert.Equal(1257.1f, normal.Entrance.X, 1);
            Assert.Equal(-4854.5f, normal.Entrance.Y, 1);
            Assert.Equal(41.2f, normal.Entrance.Z, 1);
        }

        [Fact]
        public void GhostPortalSweep_PreservesForwardHeadingProbesTriggersAndCapsAttempts()
        {
            var initialApproach = new WoWPoint(1212f, -4900f, 41f);
            var entrance = new WoWPoint(1212f, -4868f, 41f);
            var pastEntrance = new WoWPoint(1212f, -4863f, 41f);
            var areaTrigger = new WoWPoint(1224f, -4860f, 41f);

            WoWPoint attempt0 = PartyGrindBot.SelectGhostPortalSweepTarget(
                initialApproach, new WoWPoint(1212f, -4870f, 41f), entrance, 0);
            Assert.Equal(entrance.X, attempt0.X, precision: 2);
            Assert.True(attempt0.Y > entrance.Y + 4.5f);

            WoWPoint attempt1 = PartyGrindBot.SelectGhostPortalSweepTarget(
                initialApproach, pastEntrance, entrance, 1, new[] { entrance, areaTrigger });
            Assert.True(attempt1.Y > attempt0.Y + 5f);

            WoWPoint attempt2 = PartyGrindBot.SelectGhostPortalSweepTarget(
                initialApproach, pastEntrance, entrance, 2, new[] { entrance, areaTrigger });
            Assert.True(attempt2.X > areaTrigger.X);
            Assert.True(attempt2.Y > areaTrigger.Y);

            WoWPoint attempt3 = PartyGrindBot.SelectGhostPortalSweepTarget(
                initialApproach, pastEntrance, entrance, 3);
            WoWPoint attempt4 = PartyGrindBot.SelectGhostPortalSweepTarget(
                initialApproach, pastEntrance, entrance, 4);
            Assert.True(attempt3.Distance2D(attempt4) > 2f);

            Assert.False(PartyGrindBot.ShouldRejectGhostEntranceSource(7));
            Assert.True(PartyGrindBot.ShouldRejectGhostEntranceSource(8));
        }

        [Fact]
        public void SelectSafeEscapePoint_RotatesPastBlockedWallsAndOverlappingHazards()
        {
            var from = new WoWPoint(0f, 0f, 10f);
            var avoids = new[]
            {
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(5f, 0f, 10f), 12.5f),
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(-4f, 12f, 10f), 6.5f)
            };

            WoWPoint escaped = DungeonAvoidanceManager.SelectSafeEscapePoint(
                from,
                10f,
                avoids,
                isPointInAvoidance: pt => avoids.Any(a => pt.Distance2D(a.Location) <= a.Radius),
                canNavigate: (_, candidate) => candidate.X >= -6f,
                isPointSafeExtra: pt => pt.Y <= -2f);

            Assert.NotEqual(from, escaped);
            Assert.All(avoids, a => Assert.True(escaped.Distance2D(a.Location) > a.Radius));
            Assert.True(escaped.Y <= -2f);

            WoWPoint emergency = DungeonAvoidanceManager.SelectSafeEscapePoint(
                from,
                10f,
                new[] { avoids[0] },
                isPointInAvoidance: pt => pt.Distance2D(avoids[0].Location) <= avoids[0].Radius,
                canNavigate: (_, candidate) => candidate.X >= -6f,
                isPointSafeExtra: _ => false);

            Assert.NotEqual(from, emergency);
            Assert.True(emergency.Distance2D(avoids[0].Location) > avoids[0].Radius);

            var nestedAvoids = new[]
            {
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(100f, 100f, 10f), 2f),
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(102f, 100f, 10f), 20f)
            };
            var nestedFrom = new WoWPoint(100f, 100f, 10f);
            WoWPoint nestedEscaped = DungeonAvoidanceManager.SelectSafeEscapePoint(
                nestedFrom,
                10f,
                nestedAvoids,
                isPointInAvoidance: pt => nestedAvoids.Any(a => pt.Distance2D(a.Location) <= a.Radius),
                canNavigate: (_, _) => true);
            Assert.NotEqual(nestedFrom, nestedEscaped);
            Assert.All(nestedAvoids, a => Assert.True(nestedEscaped.Distance2D(a.Location) > a.Radius));

            var chainAvoids = new[]
            {
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(100f, 100f, 10f), 10f),
                new DungeonAvoidanceManager.AvoidZone(new WoWPoint(120f, 100f, 10f), 6f)
            };
            var chainFrom = new WoWPoint(108f, 100f, 10f);
            WoWPoint chainEscaped = DungeonAvoidanceManager.SelectSafeEscapePoint(
                chainFrom,
                10f,
                chainAvoids,
                isPointInAvoidance: pt => chainAvoids.Any(a => pt.Distance2D(a.Location) <= a.Radius),
                canNavigate: (_, candidate) => MathF.Abs(candidate.Y - 100f) <= 2f && candidate.X > 108f);
            Assert.NotEqual(chainFrom, chainEscaped);
            Assert.All(chainAvoids, a => Assert.True(chainEscaped.Distance2D(a.Location) > a.Radius));
        }

        [Fact]
        public void AvoidanceMoveSafetyGuards_EliminatePhantomCastStopAndProtectTankRimEscape()
        {
            Assert.False(SquadDungeonService.HasActiveSpellCast(0, 0));
            Assert.True(SquadDungeonService.HasActiveSpellCast(26985, 0));
            Assert.True(SquadDungeonService.HasActiveSpellCast(0, 47855));

            var hazard = new DungeonAvoidanceManager.AvoidZone(new WoWPoint(230f, -320f, 180f), 12.5f);
            var rimPos = new WoWPoint(239.5f, -330f, 180f);
            var safeDest = new WoWPoint(244f, -335f, 180f);

            Assert.True(SquadTankBridge.ShouldSuppressUnsafeTankStopForAvoidance(
                rimPos,
                safeDest,
                isInAvoidance: false,
                new[] { hazard },
                WoWPoint.Zero,
                0L,
                nowMs: 1000L));

            Assert.True(SquadTankBridge.ShouldSuppressUnsafeTankStopForAvoidance(
                new WoWPoint(260f, -350f, 180f),
                safeDest,
                isInAvoidance: false,
                Array.Empty<DungeonAvoidanceManager.AvoidZone>(),
                safeDest,
                latchedEscapeUntilMs: 2500L,
                nowMs: 1500L));

            Assert.False(SquadTankBridge.ShouldSuppressUnsafeTankStopForAvoidance(
                new WoWPoint(260f, -350f, 180f),
                new WoWPoint(270f, -360f, 180f),
                isInAvoidance: false,
                new[] { hazard },
                safeDest,
                latchedEscapeUntilMs: 2500L,
                nowMs: 3000L));
            var otherFloorHazard = new DungeonAvoidanceManager.AvoidZone(new WoWPoint(239.5f, -330f, 200f), 12.5f);
            Assert.False(SquadTankBridge.ShouldSuppressUnsafeTankStopForAvoidance(
                rimPos,
                safeDest,
                isInAvoidance: false,
                new[] { otherFloorHazard },
                WoWPoint.Zero,
                0L,
                nowMs: 1000L));
        }

        [Fact]
        public void BacklineBossCrossingGuard_AndOutsideEntranceCapture_RejectUnsafePathsAndFarCities()
        {
            var boss = new WoWPoint(237.5f, -325.8f, 180.5f);
            var magePos = new WoWPoint(216.0f, -299.6f, 180.5f);
            var acrossBoss = new WoWPoint(253.6f, -340.8f, 180.5f);
            var safeFlank = new WoWPoint(212.0f, -322.0f, 180.5f);
            var groundAxe = new DungeonAvoidanceManager.AvoidZone(new WoWPoint(214.0f, -311.0f, 180.5f), 6.5f);

            Assert.True(PartyGrindBot.DoesBacklinePathCrossBossOrHazard(magePos, acrossBoss, boss, 4.5f, null));
            Assert.False(PartyGrindBot.DoesBacklinePathCrossBossOrHazard(magePos, safeFlank, boss, 4.5f, null));
            Assert.True(PartyGrindBot.DoesBacklinePathCrossBossOrHazard(magePos, safeFlank, boss, 4.5f, new[] { groundAxe }));

            var detourThroughBoss = new[] { magePos, new WoWPoint(238.0f, -324.0f, 180.5f), safeFlank };
            Assert.True(PartyGrindBot.DoesBacklinePathCrossBossOrHazard(magePos, safeFlank, boss, 4.5f, null, detourThroughBoss));

            var ukEntrance = new WoWPoint(1211.8f, -4868.4f, 41.3f);
            Assert.True(SquadDungeonService.ShouldCaptureOutsideEntrance(new WoWPoint(1208f, -4885f, 41f), ukEntrance));
            Assert.False(SquadDungeonService.ShouldCaptureOutsideEntrance(new WoWPoint(5804f, 624f, 647f), ukEntrance));
        }

        [Fact]
        public void DungeonFollowStandoff_AndRangedRoutineMoveGuard_StopFollowRetreatPingPong()
        {
            Assert.Equal(
                DungeonTankFollowAction.Stop,
                PartyGrindBot.EvaluateDungeonTankFollowAction(SquadRole.DpsRanged, distanceToTank: 15f, tankInLineOfSight: true, standoffDistance: 18f));
            Assert.Equal(
                DungeonTankFollowAction.Move,
                PartyGrindBot.EvaluateDungeonTankFollowAction(SquadRole.DpsRanged, distanceToTank: 25f, tankInLineOfSight: true, standoffDistance: 18f));
            Assert.Equal(
                DungeonTankFollowAction.Move,
                PartyGrindBot.EvaluateDungeonTankFollowAction(SquadRole.DpsRanged, distanceToTank: 14f, tankInLineOfSight: false, standoffDistance: 18f));
            Assert.Equal(
                DungeonTankFollowAction.Keep,
                PartyGrindBot.EvaluateDungeonTankFollowAction(SquadRole.DpsMelee, distanceToTank: 8f, tankInLineOfSight: true, standoffDistance: 18f));

            var me = new WoWPoint(220f, -305f, 180f);
            var target = new WoWPoint(238f, -324f, 180f);
            var idle = new[] { new WoWPoint(242f, -345f, 180f) };

            Assert.True(PartyGrindBot.ShouldBlockRangedRoutineMove(
                me, target, target, targetInLineOfSight: true, currentTargetDistance: 26.2f, idle, destinationInAvoidance: false));
            Assert.False(PartyGrindBot.ShouldBlockRangedRoutineMove(
                me, new WoWPoint(223f, -308f, 180f), target, targetInLineOfSight: true, currentTargetDistance: 33.5f, idle, destinationInAvoidance: false));
            Assert.True(PartyGrindBot.ShouldBlockRangedRoutineMove(
                me, new WoWPoint(235f, -330f, 180f), target, targetInLineOfSight: false, currentTargetDistance: 33.5f, idle, destinationInAvoidance: false));
        }

        [Fact]
        public void ComputeDungeonStandoffPosition_UsesClearedBreadcrumbsAndAvoidsUnpulledHostiles()
        {
            var crumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 574U, X = 342f, Y = 165f, Z = 30.8f, Sequence = 1, RouteGeneration = 1 },
                new() { MapId = 574U, X = 342f, Y = 175f, Z = 30.8f, Sequence = 2, RouteGeneration = 1 }
            };
            var tank = new WoWPoint(342f, 191f, 30.8f);
            var overshotMob = new WoWPoint(342f, 186f, 30.8f);
            var unpulledNorth = new[] { new WoWPoint(343f, 212f, 30.8f) };

            WoWPoint chosen = SquadFormationService.ComputeDungeonStandoffPosition(
                tank,
                0f,
                overshotMob,
                crumbs,
                574U,
                18f,
                0,
                1,
                isPointSafe: pt => SquadTankBridge.IsPointSafeFromIdleHostiles(pt, unpulledNorth, 22f));

            Assert.NotEqual(WoWPoint.Zero, chosen);
            Assert.True(chosen.Y < tank.Y);
            Assert.True(SquadTankBridge.IsPointSafeFromIdleHostiles(chosen, unpulledNorth, 22f));

            var originNearIdle = new WoWPoint(343f, 195f, 30.8f);
            Assert.False(SquadTankBridge.IsPointSafeFromIdleHostiles(new WoWPoint(343f, 200f, 30.8f), unpulledNorth, 22f, originNearIdle));
            Assert.True(SquadTankBridge.IsPointSafeFromIdleHostiles(new WoWPoint(343f, 185f, 30.8f), unpulledNorth, 22f, originNearIdle));

            var focusSideCrumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 574U, X = 106f, Y = 0f, Z = 0f, Sequence = 1, RouteGeneration = 1 }
            };
            WoWPoint chosenLeft = SquadFormationService.ComputeDungeonStandoffPosition(
                new WoWPoint(100f, 0f, 0f),
                0f,
                new WoWPoint(108f, 0f, 0f),
                focusSideCrumbs,
                574U,
                18f,
                0,
                1,
                isPointSafe: _ => true);
            Assert.True(chosenLeft.X < 100f);

            var beyondFocusCrumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 574U, X = 130f, Y = 0f, Z = 0f, Sequence = 1, RouteGeneration = 1 }
            };
            WoWPoint rearOverBeyondFocus = SquadFormationService.ComputeDungeonStandoffPosition(
                new WoWPoint(100f, 0f, 0f),
                0f,
                new WoWPoint(105f, 0f, 0f),
                beyondFocusCrumbs,
                574U,
                16f,
                0,
                1,
                isPointSafe: _ => true);
            Assert.True(rearOverBeyondFocus.X < 100f);

            WoWPoint noForwardWithoutBreadcrumb = SquadFormationService.ComputeDungeonStandoffPosition(
                new WoWPoint(0f, 0f, 0f),
                0f,
                new WoWPoint(10f, 0f, 0f),
                Array.Empty<SquadBreadcrumb>(),
                574U,
                18f,
                0,
                1,
                isPointSafe: pt => pt.X > 15f);
            Assert.Equal(WoWPoint.Zero, noForwardWithoutBreadcrumb);
        }

        [Fact]
        public void IdleHostileFilter_AndGatherAwareFollow_PreventPostPullDeadlock()
        {
            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                isValid: true,
                isDead: false,
                inCombat: false,
                attackable: true,
                isFriendly: false,
                isPlayer: false,
                isPet: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                targetingSquad: false,
                guid: 17379391366974406723UL,
                excludedGuid: 0UL,
                secondaryExcludedGuid: 0UL,
                dungeonMode: true,
                mapId: 574U,
                entry: 24137U,
                isHorde: true,
                npcFlags: NpcFlags.Gossip | NpcFlags.QuestGiver,
                myReaction: WoWUnitReaction.Friendly));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                isValid: true,
                isDead: false,
                inCombat: false,
                attackable: true,
                isFriendly: false,
                isPlayer: false,
                isPet: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                targetingSquad: false,
                guid: 9001UL,
                excludedGuid: 0UL,
                secondaryExcludedGuid: 0UL,
                dungeonMode: true,
                mapId: 574U,
                entry: 99999U,
                isHorde: false,
                npcFlags: NpcFlags.QuestGiver,
                myReaction: WoWUnitReaction.Neutral));

            Assert.True(SquadTankBridge.IsIdleHostileUnit(
                isValid: true,
                isDead: false,
                inCombat: false,
                attackable: true,
                isFriendly: false,
                isPlayer: false,
                isPet: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                targetingSquad: false,
                guid: 17379391364021616703UL,
                excludedGuid: 0UL,
                secondaryExcludedGuid: 0UL,
                dungeonMode: true,
                mapId: 574U,
                entry: 23956U,
                isHorde: true,
                npcFlags: NpcFlags.None,
                myReaction: WoWUnitReaction.Hostile));

            Assert.Equal(
                DungeonTankFollowAction.Move,
                PartyGrindBot.EvaluateDungeonTankFollowAction(
                    SquadRole.Healer, distanceToTank: 21.0f, tankInLineOfSight: true, standoffDistance: 22f, maxPullGatherDistance: 24f));
            Assert.Equal(
                DungeonTankFollowAction.Stop,
                PartyGrindBot.EvaluateDungeonTankFollowAction(
                    SquadRole.Healer, distanceToTank: 18.0f, tankInLineOfSight: true, standoffDistance: 22f, maxPullGatherDistance: 24f));
            Assert.Equal(
                DungeonTankFollowAction.Keep,
                PartyGrindBot.EvaluateDungeonTankFollowAction(
                    SquadRole.Healer, distanceToTank: 22.0f, tankInLineOfSight: true, standoffDistance: 22f, maxPullGatherDistance: 28f));
            Assert.Equal(
                DungeonTankFollowAction.Move,
                PartyGrindBot.EvaluateDungeonTankFollowAction(
                    SquadRole.DpsMelee, distanceToTank: 9.0f, tankInLineOfSight: true, standoffDistance: 18f, maxPullGatherDistance: 12f));
            Assert.Equal(18.5f, PartyGrindBot.ResolveDungeonFollowStandoffDistance(22f, 24f));
            Assert.Null(PartyGrindBot.ResolveDungeonFollowStandoffDistance(20f, 15f));
        }

        [Fact]
        public void SelectDungeonTankFollowDestination_AdvancesUpRampToSafeSlotOrBreadcrumbWhenTankOutOfLosNearMobs()
        {
            var meOnRamp = new WoWPoint(195.96f, 1.43f, 167.68f);
            var tankTop = new WoWPoint(219.88f, 0.14f, 178.51f);
            var safeTopSlot = new WoWPoint(204.82f, 5.27f, 173.82f);
            var idleAhead = new[]
            {
                new WoWPoint(228.06f, -5.74f, 178.51f),
                new WoWPoint(230.45f, -13.79f, 178.51f)
            };
            bool IsSafe(WoWPoint pt) =>
                SquadTankBridge.IsPointSafeFromIdleHostiles(pt, idleAhead, 22f, meOnRamp);

            WoWPoint chosenSlot = PartyGrindBot.SelectDungeonTankFollowDestination(
                meOnRamp,
                tankTop,
                tankInLineOfSight: false,
                tankPointSafe: IsSafe(tankTop),
                computedBackGoal: safeTopSlot,
                breadcrumbs: Array.Empty<SquadBreadcrumb>(),
                mapId: 574U,
                pathPrecision: 2.0f,
                isPointSafe: IsSafe);
            Assert.Equal(safeTopSlot, chosenSlot);

            var crumbs = new List<SquadBreadcrumb>
            {
                new() { MapId = 574U, X = 193.52f, Y = 0.55f, Z = 165.85f, Sequence = 1, RouteGeneration = 1 },
                new() { MapId = 574U, X = 204.82f, Y = 5.27f, Z = 173.82f, Sequence = 2, RouteGeneration = 1 },
                new() { MapId = 574U, X = 209.64f, Y = 1.75f, Z = 176.22f, Sequence = 3, RouteGeneration = 1 }
            };
            WoWPoint chosenCrumb = PartyGrindBot.SelectDungeonTankFollowDestination(
                meOnRamp,
                tankTop,
                tankInLineOfSight: false,
                tankPointSafe: IsSafe(tankTop),
                computedBackGoal: WoWPoint.Zero,
                breadcrumbs: crumbs,
                mapId: 574U,
                pathPrecision: 2.0f,
                isPointSafe: IsSafe);
            Assert.Equal(safeTopSlot, chosenCrumb);

            WoWPoint alreadyAtSlotSafeTank = PartyGrindBot.SelectDungeonTankFollowDestination(
                new WoWPoint(0f, 0f, 0f),
                new WoWPoint(16f, 0f, 0f),
                tankInLineOfSight: false,
                tankPointSafe: true,
                computedBackGoal: new WoWPoint(0f, 0f, 0f),
                breadcrumbs: Array.Empty<SquadBreadcrumb>(),
                mapId: 574U,
                pathPrecision: 2.0f,
                isPointSafe: _ => true);
            Assert.Equal(new WoWPoint(16f, 0f, 0f), alreadyAtSlotSafeTank);

            WoWPoint alreadyAtSlotUnsafeTank = PartyGrindBot.SelectDungeonTankFollowDestination(
                safeTopSlot,
                tankTop,
                tankInLineOfSight: false,
                tankPointSafe: IsSafe(tankTop),
                computedBackGoal: safeTopSlot,
                breadcrumbs: crumbs,
                mapId: 574U,
                pathPrecision: 2.0f,
                isPointSafe: IsSafe);
            Assert.Equal(tankTop, alreadyAtSlotUnsafeTank);
        }
    }
}
