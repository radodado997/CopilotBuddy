using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DungeonAvoidanceManager = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager;
using ScriptHelpers = global::Bots.DungeonBuddy.Helpers.ScriptHelpers;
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

            string deployedWotlkDir = ResolveDeployedWotlkScriptDirectory("Utgarde Keep.cs");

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
            Assert.True(PartyGrindBot.ShouldPreferGhostPortalInteract(true, 0, 0));
            Assert.False(PartyGrindBot.ShouldPreferGhostPortalInteract(true, 1, 0));
            Assert.True(PartyGrindBot.ShouldPreferGhostPortalInteract(true, 1, 1));
            Assert.False(PartyGrindBot.ShouldPreferGhostPortalInteract(true, 3, 3));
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
                    SquadRole.Healer, distanceToTank: 20.25f, tankInLineOfSight: true, standoffDistance: 22f, maxPullGatherDistance: 24f));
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

        [Fact]
        public void TechnicalUtgardeAndFlyingIdleUnits_AreExcludedFromIdleHostiles()
        {
            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                1UL, 0UL, 0UL, true, 574U, 23997U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: true, isFlying: false, isNonAttackable: false));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                2UL, 0UL, 0UL, true, 574U, 24849U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: true, isFlying: false, isNonAttackable: false));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                3UL, 0UL, 0UL, true, 576U, 26723U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: true, isFlying: false, isNonAttackable: true));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                4UL, 0UL, 0UL, true, 576U, 26799U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: false, isFlying: false, isNonAttackable: false));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                5UL, 0UL, 0UL, true, 576U, 26799U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: true, isFlying: true, isNonAttackable: false));

            Assert.True(SquadTankBridge.IsIdleHostileUnit(
                true, false, false, true, false, false, false, false, false, false, false,
                6UL, 0UL, 0UL, true, 576U, 26799U, true, NpcFlags.None, WoWUnitReaction.Hostile,
                canSelect: true, isFlying: false, isNonAttackable: false));
        }

        [Fact]
        public void NexusTargetingAndLuaLeaderApi_HandleChaoticRiftRiftShieldAndWotlkLeader()
        {
            Assert.True(SquadTankBridge.IsPriorityEncounterTrap(23965U));
            Assert.True(SquadTankBridge.IsPriorityEncounterTrap(26918U));

            var targetList = new ulong[] { 200UL };
            Assert.False(PartyGrindBot.IsUnitAllowedByTargetingFilter(100UL, unitInCombat: true, targetList));
            Assert.True(PartyGrindBot.IsUnitAllowedByTargetingFilter(200UL, unitInCombat: true, targetList));
            Assert.True(PartyGrindBot.IsUnitAllowedByTargetingFilter(100UL, unitInCombat: false, targetList));

            string lua = WoWPartyMember.BuildGroupLeaderLua("party1");
            Assert.DoesNotContain("UnitIsGroupLeader", lua);
            Assert.Contains("GetPartyLeaderIndex", lua);
            Assert.Contains("IsPartyLeader", lua);
            Assert.Equal(string.Empty, WoWPartyMember.BuildGroupLeaderLua(string.Empty));
        }

        [Fact]
        public void DungeonCliffSafetyAndReachabilityCap_PreventFallAndTpsDrop()
        {
            var tankRef = new WoWPoint(633f, 33f, -16f);
            Assert.False(PartyGrindBot.IsSafeDungeonBacklinePoint(
                new WoWPoint(643.2f, 29.4f, -8.58f), tankRef, wallDistance: 0.4f, hasWallCheck: true));
            Assert.False(PartyGrindBot.IsSafeDungeonBacklinePoint(
                new WoWPoint(643.2f, 29.4f, -8.58f), tankRef, wallDistance: 5.0f, hasWallCheck: true));
            Assert.False(PartyGrindBot.IsSafeDungeonBacklinePoint(
                new WoWPoint(635f, 30f, -16f), tankRef, wallDistance: 0.8f, hasWallCheck: true));
            Assert.True(PartyGrindBot.IsSafeDungeonBacklinePoint(
                new WoWPoint(635f, 30f, -15f), tankRef, wallDistance: 2.5f, hasWallCheck: true));

            int probes = 0;
            WoWPoint capResult = SquadFormationService.ComputeDungeonStandoffPosition(
                new WoWPoint(100f, 100f, 0f),
                0f,
                new WoWPoint(110f, 100f, 0f),
                Array.Empty<SquadBreadcrumb>(),
                576U,
                18f,
                0,
                1,
                lineOfSightCheck: null,
                isReachableCheck: _ =>
                {
                    probes++;
                    return false;
                },
                isPointSafe: _ => true);
            Assert.Equal(WoWPoint.Zero, capResult);
            Assert.InRange(probes, 1, 10);
        }

        [Fact]
        public void EncounterScriptStallTimeoutAndAvoidanceBossPreference_RecoverFromStuckObjectsAndPreferAwayFromBoss()
        {
            var anchor = WoWPoint.Zero;
            long sinceMs = 0L;
            var loc = new WoWPoint(283.36f, -27.01f, -16.63f);

            Assert.False(SquadDungeonService.ShouldTimeOutStalledEncounterScript(false, false, loc, ref anchor, ref sinceMs, 1000L));
            Assert.False(SquadDungeonService.ShouldTimeOutStalledEncounterScript(false, false, new WoWPoint(284.5f, -24.0f, -16.6f), ref anchor, ref sinceMs, 20000L));
            Assert.True(SquadDungeonService.ShouldTimeOutStalledEncounterScript(false, false, new WoWPoint(284.5f, -24.0f, -16.6f), ref anchor, ref sinceMs, 21000L));
            Assert.False(SquadDungeonService.ShouldTimeOutStalledEncounterScript(true, false, loc, ref anchor, ref sinceMs, 22000L));
            Assert.False(SquadDungeonService.ShouldRunEncounterHandlersScript(inCombat: false, nowUtcMs: 22000L, suppressedUntilUtcMs: 36000L));
            Assert.True(SquadDungeonService.ShouldRunEncounterHandlersScript(inCombat: true, nowUtcMs: 22000L, suppressedUntilUtcMs: 36000L));
            Assert.True(SquadDungeonService.ShouldRunEncounterHandlersScript(inCombat: false, nowUtcMs: 36000L, suppressedUntilUtcMs: 36000L));

            var origin = new WoWPoint(224.95f, -306.12f, 180.5f);
            var boss = new WoWPoint(237.5f, -325.8f, 180.5f);
            var towardBoss = new WoWPoint(229.93f, -313.85f, 180.5f);
            var awayFromBoss = new WoWPoint(218.0f, -296.0f, 180.5f);
            Assert.False(SquadDungeonService.IsAvoidanceCandidateAwayFromBoss(origin, towardBoss, boss));
            Assert.True(SquadDungeonService.IsAvoidanceCandidateAwayFromBoss(origin, awayFromBoss, boss));

            var axe = new DungeonAvoidanceManager.AvoidZone(new WoWPoint(225f, -306f, 180.5f), 8f);
            WoWPoint chosen = DungeonAvoidanceManager.SelectSafeEscapePoint(
                origin,
                10f,
                new[] { axe },
                isPointInAvoidance: pt => pt.Distance2D(axe.Location) <= axe.Radius,
                canNavigate: (_, _) => true,
                isPointSafeExtra: _ => true,
                adjustHeight: null,
                isPointPreferred: candidate => SquadDungeonService.IsAvoidanceCandidateAwayFromBoss(origin, candidate, boss));
            Assert.True(SquadDungeonService.IsAvoidanceCandidateAwayFromBoss(origin, chosen, boss));
        }

        [Fact]
        public void ShouldWaitForTankToPullInSquad_DoesNotFreezeDpsBeyondGatherLimitOrWhileTankInCombat()
        {
            var belmondo = new WoWPoint(485.34f, 150.39f, -33.95f);
            var bedogie = new WoWPoint(515.35f, 154.31f, -25.81f);
            var nearTank = new WoWPoint(508.0f, 153.0f, -26.0f);
            var farWaitSpot = new WoWPoint(545.62f, 108.41f, -16.64f);

            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                belmondo, bedogie, tankInCombat: false, waitLocation: null, maxPullGatherDistance: 24.0f));
            Assert.True(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                nearTank, bedogie, tankInCombat: false, waitLocation: null, maxPullGatherDistance: 24.0f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                nearTank, bedogie, tankInCombat: true, waitLocation: null, maxPullGatherDistance: 24.0f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                belmondo, bedogie, tankInCombat: false, waitLocation: farWaitSpot, maxPullGatherDistance: 24.0f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                nearTank, bedogie, tankInCombat: false, waitLocation: farWaitSpot, maxPullGatherDistance: 24.0f));
            Assert.True(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldWaitForTankToPullInSquad(
                belmondo, bedogie, tankInCombat: false, waitLocation: nearTank, maxPullGatherDistance: 24.0f));

            string nexusDir = ResolveDeployedWotlkScriptDirectory("The Nexus.cs");
            Assert.True(File.Exists(Path.Combine(nexusDir, "The Nexus Heroic.cs")));

            var loader = new Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(nexusDir, compileSource: true);
            Assert.NotNull(loader.CompilerResults);
            string errors = string.Join(Environment.NewLine,
                loader.CompilerResults!.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            var normal = loader.FirstOrDefault(d => d.DungeonId == 225U);
            var heroic = loader.FirstOrDefault(d => d.DungeonId == 226U);
            Assert.NotNull(normal);
            Assert.NotNull(heroic);
            Assert.NotNull(normal!.GetType().GetMethod("GrandMagusTelestraEncounter"));
            Assert.NotNull(normal.GetType().GetMethod("OrmorokTheTreeShaperEncounter"));
            Assert.NotNull(normal.GetType().GetMethod("KeristraszaEncounter"));
            Assert.NotNull(heroic!.GetType().GetMethod("GrandMagusTelestraEncounter"));
            Assert.NotNull(heroic.GetType().GetMethod("KeristraszaEncounter"));
        }

        private static string ResolveDeployedWotlkScriptDirectory(string requiredScriptFile)
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            if (!File.Exists(Path.Combine(dir, requiredScriptFile)))
                dir = Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "WotLK");
            Assert.True(File.Exists(Path.Combine(dir, requiredScriptFile)));
            return dir;
        }

        [Fact]
        public void CombatMeleePackAndBacktrackBlocker_ClearBlockingEnforcerAndApproachChaoticRift()
        {
            var riftLoc = new WoWPoint(571.52f, -120.98f, -26.62f);
            var wraith1 = new WoWPoint(572.52f, -119.98f, -26.79f);
            var wraith2 = new WoWPoint(574.86f, -123.32f, -26.21f);
            var wraith3 = new WoWPoint(568.13f, -128.60f, -25.81f);
            var farMob = new WoWPoint(544.23f, -3.27f, -15.02f);
            var idleUnits = new[]
            {
                (101UL, wraith1),
                (102UL, wraith2),
                (103UL, wraith3),
                (104UL, farMob)
            };

            var excludedTrapAdds = SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "combat-melee", 9001UL, 26918U, targetEngaged: true, riftLoc, idleUnits, packSize: 4);
            Assert.Contains(101UL, excludedTrapAdds);
            Assert.Contains(102UL, excludedTrapAdds);
            Assert.Contains(103UL, excludedTrapAdds);
            Assert.DoesNotContain(104UL, excludedTrapAdds);
            Assert.True(SquadTankBridge.IsPriorityEncounterTrap(28619U));

            Assert.Empty(SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "backtrack", 9001UL, 26918U, targetEngaged: true, riftLoc, idleUnits, packSize: 2));

            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                LeaderName = "Bedogie",
                MapId = 576U,
                X = 587.69f,
                Y = -120.47f,
                Z = -28.18f,
                Members = new List<SquadMemberSummary>
                {
                    new SquadMemberSummary { Guid = 1UL, CharacterName = "Bedogie", IsConnected = true, HasTelemetry = true, MapId = 576U, X = 587.69f, Y = -120.47f, Z = -28.18f },
                    new SquadMemberSummary { Guid = 2UL, CharacterName = "Bedoes", IsConnected = true, HasTelemetry = true, MapId = 576U, X = 572.0f, Y = -120.0f, Z = -28.0f },
                    new SquadMemberSummary { Guid = 3UL, CharacterName = "Belmondo", IsConnected = true, HasTelemetry = true, MapId = 576U, X = 589.39f, Y = -123.45f, Z = -28.17f },
                    new SquadMemberSummary { Guid = 4UL, CharacterName = "Sentino", IsConnected = true, HasTelemetry = true, MapId = 576U, X = 590.01f, Y = -124.87f, Z = -28.18f },
                    new SquadMemberSummary { Guid = 5UL, CharacterName = "Ksionc", IsConnected = true, HasTelemetry = true, MapId = 576U, X = 467.62f, Y = -9.22f, Z = -15.69f }
                }
            };

            Assert.True(SquadTankBridge.CanClearBacktrackPathBlocker(leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 1));
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 1, blockerIsBoss: true, bossPullBlocked: true));
            Assert.True(SquadTankBridge.CanClearBacktrackPathBlocker(
                leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 1, blockerIsBoss: true, bossPullBlocked: false));
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 8));
            leader.Members[0].IsConnected = false;
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 1));
            leader.Members[0].IsConnected = true;
            leader.Members[2].NeedsRest = true;
            Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(leader, 24f, "Ksionc", blockerFound: true, blockerPackSize: 1));

            long tickNow = Environment.TickCount64;
            const ulong testBlacklistGuid = 9900112233UL;
            SquadTankBridge.BlacklistPullTarget(testBlacklistGuid, tickNow, 15000L);
            try
            {
                Assert.True(SquadTankBridge.IsTemporarilyPullBlacklisted(testBlacklistGuid, tickNow + 1000L));
                Assert.False(SquadTankBridge.IsTemporarilyPullBlacklisted(testBlacklistGuid, tickNow + 16000L));
            }
            finally
            {
                SquadTankBridge.IsTemporarilyPullBlacklisted(testBlacklistGuid, tickNow + 16000L);
            }
        }

        [Fact]
        public void StuckJumpCliffGuard_AndUnreachableCorpseRelease_PreventBridgeDropAndLongRessHold()
        {
            Assert.False(DefaultStuckHandler.IsJumpLandingElevationSafe(-28.98f, new[] { -40.94f }, null));
            Assert.False(DefaultStuckHandler.IsJumpLandingElevationSafe(-28.98f, Array.Empty<float>(), null));
            Assert.False(DefaultStuckHandler.IsJumpLandingElevationSafe(40.0f, new[] { 25.0f, 43.0f }, null));
            Assert.True(DefaultStuckHandler.IsJumpLandingElevationSafe(40.0f, new[] { 41.5f }, null));
            Assert.True(DefaultStuckHandler.IsJumpLandingElevationSafe(-28.98f, new[] { -29.10f }, null));

            var tankRef = new WoWPoint(592.71f, -118.41f, -27.75f);
            Assert.False(PartyGrindBot.IsSafeDungeonBacklinePoint(
                new WoWPoint(612.08f, -122.81f, -27.40f), tankRef, wallDistance: 1.50f, hasWallCheck: true));

            var roster = new List<SquadMemberState>
            {
                new SquadMemberState { Guid = 1UL, CharacterName = "Bedogie", HasValidMap = true, MapId = 576U, X = 592.71f, Y = -118.41f, Z = -27.75f, CanResurrect = true },
                new SquadMemberState { Guid = 2UL, CharacterName = "Belmondo", HasValidMap = true, MapId = 576U, X = 595.51f, Y = -116.51f, Z = -25.91f, CanResurrect = true },
                new SquadMemberState { Guid = 3UL, CharacterName = "Ksionc", HasValidMap = true, MapId = 576U, X = 581.93f, Y = -90.07f, Z = -268.56f, IsDead = true }
            };
            Assert.True(SquadCoordinatorService.AreAllDeadMembersUnreachableForResurrection(roster));

            long unreachableSince = 0L;
            Assert.False(SquadCoordinatorService.ShouldTriggerUnreachableCorpseRelease(true, ref unreachableSince, 1000L));
            Assert.False(SquadCoordinatorService.ShouldTriggerUnreachableCorpseRelease(false, ref unreachableSince, 2000L));
            Assert.Equal(0L, unreachableSince);
            Assert.False(SquadCoordinatorService.ShouldTriggerUnreachableCorpseRelease(true, ref unreachableSince, 31000L));
            Assert.False(SquadCoordinatorService.ShouldTriggerUnreachableCorpseRelease(true, ref unreachableSince, 35999L));
            Assert.True(SquadCoordinatorService.ShouldTriggerUnreachableCorpseRelease(true, ref unreachableSince, 36000L));

            roster[2].X = 590f;
            roster[2].Y = -117f;
            roster[2].Z = -27.5f;
            Assert.False(SquadCoordinatorService.AreAllDeadMembersUnreachableForResurrection(roster));

            roster[2].X = 581.93f;
            roster[2].Y = -90.07f;
            roster[2].Z = -268.56f;
            roster.Add(new SquadMemberState { Guid = 4UL, CharacterName = "Sentino", HasValidMap = true, MapId = 576U, X = 590f, Y = -115f, Z = -27.5f, IsDead = true });
            Assert.False(SquadCoordinatorService.AreAllDeadMembersUnreachableForResurrection(roster));
        }

        [Fact]
        public void ScriptHelpersPullToLocation_AbortsWhenAllyTargetedOrPullTargetRangedCasting()
        {
            Assert.True(ScriptHelpers.ShouldContinuePullNpcMove(
                canRun: true,
                inCombat: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                anyAllyTargetedByCombatHostile: false));

            Assert.False(ScriptHelpers.ShouldContinuePullNpcMove(
                canRun: true,
                inCombat: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                anyAllyTargetedByCombatHostile: true));

            Assert.False(ScriptHelpers.ShouldContinuePullNpcMove(
                canRun: false,
                inCombat: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                anyAllyTargetedByCombatHostile: false));

            Assert.False(ScriptHelpers.ShouldContinuePullNpcMove(
                canRun: true,
                inCombat: true,
                anyPartyMemberDead: false,
                myHealthPercent: 70.0,
                pullUnitValidAlive: true,
                anyAllyTargetedByCombatHostile: false));

            Assert.False(ScriptHelpers.ShouldStopWaitingAtPullLocation(
                canRun: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                currentTargetInMeleeRange: false,
                pullUnitInMeleeRange: false,
                anyCombatHostileInMeleeRange: false,
                anyAllyTargetedByCombatHostile: false,
                pullUnitStationaryOrCastingInLos: false));

            Assert.True(ScriptHelpers.ShouldStopWaitingAtPullLocation(
                canRun: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                currentTargetInMeleeRange: false,
                pullUnitInMeleeRange: false,
                anyCombatHostileInMeleeRange: false,
                anyAllyTargetedByCombatHostile: true,
                pullUnitStationaryOrCastingInLos: false));

            Assert.True(ScriptHelpers.ShouldStopWaitingAtPullLocation(
                canRun: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                currentTargetInMeleeRange: false,
                pullUnitInMeleeRange: false,
                anyCombatHostileInMeleeRange: false,
                anyAllyTargetedByCombatHostile: false,
                pullUnitStationaryOrCastingInLos: true));

            Assert.True(ScriptHelpers.ShouldStopWaitingAtPullLocation(
                canRun: true,
                anyPartyMemberDead: false,
                myHealthPercent: 85.0,
                pullUnitValidAlive: true,
                currentTargetInMeleeRange: false,
                pullUnitInMeleeRange: false,
                anyCombatHostileInMeleeRange: true,
                anyAllyTargetedByCombatHostile: false,
                pullUnitStationaryOrCastingInLos: false));
        }

        [Fact]
        public void PriestHealPriority_PrefersGreaterHealOverHeal_AndDoesNotFallbackToLesserHealAtModerateHp()
        {
            var fullSpells = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Power Word: Shield", "Renew", "Flash Heal", "Heal", "Greater Heal", "Lesser Heal"
            };

            var combatModerate = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 70.0,
                isTank: true,
                inCombat: true,
                emergencyOnly: false,
                injured78Count: 1,
                injured82Count: 1,
                hasWeakenedSoul: true,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: fullSpells.Contains);
            Assert.Equal("Greater Heal", combatModerate.SpellName);

            var combatHealthy = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 78.0,
                isTank: true,
                inCombat: true,
                emergencyOnly: false,
                injured78Count: 0,
                injured82Count: 1,
                hasWeakenedSoul: true,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: fullSpells.Contains);
            Assert.Null(combatHealthy.SpellName);

            var oocModerate = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 70.0,
                isTank: true,
                inCombat: false,
                emergencyOnly: false,
                injured78Count: 1,
                injured82Count: 1,
                hasWeakenedSoul: false,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: fullSpells.Contains);
            Assert.Null(oocModerate.SpellName);

            var oocLesserOnlyAboveThreshold = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 70.0,
                isTank: true,
                inCombat: false,
                emergencyOnly: false,
                injured78Count: 1,
                injured82Count: 1,
                hasWeakenedSoul: false,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: s => s == "Lesser Heal");
            Assert.Null(oocLesserOnlyAboveThreshold.SpellName);

            var combatLesserOnlyAboveThreshold = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 76.0,
                isTank: true,
                inCombat: true,
                emergencyOnly: false,
                injured78Count: 0,
                injured82Count: 1,
                hasWeakenedSoul: true,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: s => s == "Lesser Heal");
            Assert.Null(combatLesserOnlyAboveThreshold.SpellName);

            var combatLesserOnlyWithinThreshold = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest,
                hp: 70.0,
                isTank: true,
                inCombat: true,
                emergencyOnly: false,
                injured78Count: 1,
                injured82Count: 1,
                hasWeakenedSoul: true,
                hasAuraFromHealer: aura => aura == "Renew",
                hasSpell: fullSpells.Contains,
                canCastSpell: s => s == "Lesser Heal");
            Assert.Equal("Lesser Heal", combatLesserOnlyWithinThreshold.SpellName);
        }

        [Fact]
        public void GhostPortalTransitionAction_SwallowsPortalSehAndInvalidPointerExceptionsCleanly()
        {
            bool executed = false;
            Assert.False(PartyGrindBot.ExecutePortalTransitionAction(false, () => executed = true));
            Assert.False(executed);

            Assert.True(PartyGrindBot.ExecutePortalTransitionAction(true, () => executed = true));
            Assert.True(executed);

            Assert.False(PartyGrindBot.ExecutePortalTransitionAction(
                true,
                () => throw new GreenMagic.InjectionSEHException(0xC0000005u)));
            Assert.False(PartyGrindBot.ExecutePortalTransitionAction(
                true,
                () => throw new Styx.InvalidObjectPointerException("stale")));

            Assert.Throws<InvalidOperationException>(() =>
                PartyGrindBot.ExecutePortalTransitionAction(true, () => throw new InvalidOperationException("unexpected")));
        }

        [Fact]
        public void GhostPortalTransitionGuard_BlocksActionWhenNotInWorldOrUnstable()
        {
            bool executed = false;
            Assert.False(PartyGrindBot.ExecutePortalTransitionAction(inGameAndValid: false, () => executed = true));
            Assert.False(executed);

            Assert.True(PartyGrindBot.IsPortalTransitionMemoryException(new GreenMagic.InjectionSEHException(0xC0000005u)));
            Assert.True(PartyGrindBot.IsPortalTransitionMemoryException(new AccessViolationException("av")));
            Assert.True(PartyGrindBot.IsPortalTransitionMemoryException(new Styx.InvalidObjectPointerException("ptr")));
            Assert.False(PartyGrindBot.IsPortalTransitionMemoryException(new InvalidOperationException("other")));
        }

        [Fact]
        public void CurvedDungeonBreadcrumbs_AndCorridorFollow_PreserveClearedRouteWithoutShortcuts()
        {
            var route = new List<SquadBreadcrumb>();
            long seq = 0;
            void AddLeg(WoWPoint a, WoWPoint b, int steps)
            {
                for (int i = 0; i < steps; i++)
                {
                    float t = (float)i / steps;
                    route.Add(new SquadBreadcrumb
                    {
                        MapId = 576U,
                        RouteGeneration = 1,
                        Sequence = ++seq,
                        X = a.X + (b.X - a.X) * t,
                        Y = a.Y + (b.Y - a.Y) * t,
                        Z = a.Z + (b.Z - a.Z) * t
                    });
                }
            }

            var entrance = new WoWPoint(145.9f, -10.5f, -16.6f);
            var northBend = new WoWPoint(295f, 104f, -17.0f);
            var telestra = new WoWPoint(494.7f, 89.1f, -16.1f);
            var eastRing = new WoWPoint(634f, -0.9f, -5.9f);
            var anomalusEdge = new WoWPoint(576.2f, -122.2f, -27.1f);

            AddLeg(entrance, northBend, 25);
            AddLeg(northBend, telestra, 25);
            AddLeg(telestra, eastRing, 25);
            AddLeg(eastRing, anomalusEdge, 25);
            route.Add(new SquadBreadcrumb
            {
                MapId = 576U,
                RouteGeneration = 1,
                Sequence = ++seq,
                X = anomalusEdge.X,
                Y = anomalusEdge.Y,
                Z = anomalusEdge.Z
            });

            // Curved backtrack step must move back along East->North trail (~12-15 yd), even though Euclidean
            // distance to Entrance temporarily increases from 445 yd to ~460 yd.
            WoWPoint? backtrackTarget = SquadCoordinatorService.ResolveBacktrackTarget(route, anomalusEdge, entrance);
            Assert.NotNull(backtrackTarget);
            Assert.True(backtrackTarget!.Value.X > anomalusEdge.X, $"Expected east corridor retreat, got {backtrackTarget}");
            Assert.True(backtrackTarget.Value.Y > anomalusEdge.Y, $"Expected north corridor retreat, got {backtrackTarget}");
            Assert.True(backtrackTarget.Value.Distance(anomalusEdge) >= 10f);

            // Rejoining follower at entrance must walk along the cleared North hallway, never jump straight to anomalusEdge.
            WoWPoint followTarget = PartyGrindBot.SelectDungeonTankFollowDestination(
                entrance,
                anomalusEdge,
                tankInLineOfSight: false,
                tankPointSafe: true,
                computedBackGoal: anomalusEdge,
                breadcrumbs: route,
                mapId: 576U,
                pathPrecision: 2.0f,
                isPointSafe: _ => true,
                isPathSafe: _ => true);
            Assert.True(followTarget.Y > 0f, $"Expected cleared North wing step, got {followTarget}");
            Assert.True(followTarget.Distance(entrance) <= 50f);

            // Follower respawning at entrance with stale high LastReachedSequence must rewind to entrance breadcrumbs.
            var progress = new SquadTravelProgress { MapId = 576U, LeaderGuid = 1UL, RouteGeneration = 1, LastReachedSequence = seq - 2 };
            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                MapId = 576U,
                X = anomalusEdge.X,
                Y = anomalusEdge.Y,
                Z = anomalusEdge.Z,
                Breadcrumbs = route
            };
            WoWPoint travelFollow = SquadFormationService.ComputeDungeonFollowPosition(entrance, leader, 0, progress);
            Assert.True(travelFollow.Y > entrance.Y && travelFollow.Distance(entrance) < 25f);
            Assert.True(progress.LastReachedSequence < 10);
        }

        [Fact]
        public void ResolveFallbackBacktrackTarget_SkipsUnreachableCliffBreadcrumbAndPrefersReachableTrailingOrCorridor()
        {
            var bedoes = new WoWPoint(1637.00f, 782.00f, 143.00f);
            var upperCorridor = new WoWPoint(1625.00f, 795.00f, 142.80f);
            var cliffMidAir = new WoWPoint(1618.10f, 815.74f, 131.68f);
            var bedogie = new WoWPoint(1626.84f, 815.02f, 122.10f);
            var route = new List<SquadBreadcrumb>
            {
                new() { MapId = 604U, RouteGeneration = 1, Sequence = 1, X = bedoes.X, Y = bedoes.Y, Z = bedoes.Z },
                new() { MapId = 604U, RouteGeneration = 1, Sequence = 2, X = upperCorridor.X, Y = upperCorridor.Y, Z = upperCorridor.Z },
                new() { MapId = 604U, RouteGeneration = 1, Sequence = 3, X = cliffMidAir.X, Y = cliffMidAir.Y, Z = cliffMidAir.Z },
                new() { MapId = 604U, RouteGeneration = 1, Sequence = 4, X = bedogie.X, Y = bedogie.Y, Z = bedogie.Z }
            };

            WoWPoint? toTrailing = SquadCoordinatorService.ResolveFallbackBacktrackTarget(
                route, bedogie, bedoes, cliffMidAir, pt => pt == bedoes);
            Assert.Equal(bedoes, toTrailing);

            WoWPoint? toCorridor = SquadCoordinatorService.ResolveFallbackBacktrackTarget(
                route, bedogie, bedoes, cliffMidAir, pt => pt == upperCorridor);
            Assert.Equal(upperCorridor, toCorridor);

            WoWPoint? noneReachable = SquadCoordinatorService.ResolveFallbackBacktrackTarget(
                route, bedogie, bedoes, cliffMidAir, _ => false);
            Assert.Null(noneReachable);

            int calls = 0;
            WoWPoint? bounded = SquadCoordinatorService.ResolveFallbackBacktrackTarget(
                route, bedogie, bedoes, cliffMidAir, _ => { calls++; return false; }, maxCandidates: 2);
            Assert.Null(bounded);
            Assert.Equal(2, calls);
        }

        [Fact]
        public void FollowerCombatDeferral_RoutineMovePathGuard_AndPeelSafety_PreventUnsafeFollowBypass()
        {
            Assert.True(PartyGrindBot.ShouldFollowerDeferCombatForFollow(
                isDungeon: true,
                SquadRole.DpsRanged,
                meInCombat: false,
                hasSelfOrPetThreat: false,
                hasHealCandidateNearby: false,
                distanceToTank: 163.2f,
                hasFocusTargetWithinJoinRange: false));

            Assert.False(PartyGrindBot.ShouldFollowerDeferCombatForFollow(
                isDungeon: true,
                SquadRole.DpsRanged,
                meInCombat: true,
                hasSelfOrPetThreat: false,
                hasHealCandidateNearby: false,
                distanceToTank: 163.2f,
                hasFocusTargetWithinJoinRange: false));

            Assert.False(PartyGrindBot.ShouldFollowerDeferCombatForFollow(
                isDungeon: true,
                SquadRole.DpsRanged,
                meInCombat: false,
                hasSelfOrPetThreat: false,
                hasHealCandidateNearby: false,
                distanceToTank: 38.0f,
                hasFocusTargetWithinJoinRange: false));

            Assert.False(PartyGrindBot.ShouldFollowerDeferCombatForFollow(
                isDungeon: true,
                SquadRole.TankLeader,
                meInCombat: false,
                hasSelfOrPetThreat: false,
                hasHealCandidateNearby: false,
                distanceToTank: 163.2f,
                hasFocusTargetWithinJoinRange: false));

            // Endpoint at tank is >= 22 yd from idle hostiles, yet intermediate routine path crosses through unpulled trash.
            var me = new WoWPoint(378.49f, -8.08f, -16.64f);
            var safeTankSideDest = new WoWPoint(376.79f, -178.79f, -14.09f);
            var idleMidPath = new[] { new WoWPoint(375.50f, -100.00f, -15.00f) };
            var waypoints = new[] { new WoWPoint(378f, -60f, -16f), safeTankSideDest };

            Assert.False(PartyGrindBot.ShouldBlockRangedRoutineMove(
                me, safeTankSideDest, safeTankSideDest, targetInLineOfSight: false, currentTargetDistance: 170f,
                idleMidPath, destinationInAvoidance: false));
            Assert.True(PartyGrindBot.ShouldBlockRangedRoutineMove(
                me, safeTankSideDest, safeTankSideDest, targetInLineOfSight: false, currentTargetDistance: 170f,
                idleMidPath, destinationInAvoidance: false, waypoints));

            Assert.False(PartyGrindBot.ShouldFollowerRunToTankWithAggro(isDungeon: true, distanceToTank: 155f, pathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldFollowerRunToTankWithAggro(isDungeon: true, distanceToTank: 40f, pathSafeFromIdleHostiles: false));
            Assert.True(PartyGrindBot.ShouldFollowerRunToTankWithAggro(isDungeon: true, distanceToTank: 40f, pathSafeFromIdleHostiles: true));
        }

        [Fact]
        public void NexusCrystallineFrayer_TankTargetingExclusion_IsScopedToPartyGrindNexusDungeon()
        {
            string? dir = AppContext.BaseDirectory;
            string? repoRoot = null;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "BotRoutines")) &&
                    File.Exists(Path.Combine(dir, "CopilotBuddy.csproj")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            var collection = new Styx.Helpers.ClassCollection<Styx.Combat.CombatRoutine.CombatRoutine>();
            collection.CompileAndLoadFrom(Path.Combine(repoRoot!, "BotRoutines"), out _);
            Assert.NotEmpty(collection);

            var tankManager = collection
                .Select(r => r.GetType().Assembly.GetType("Singular.Managers.TankManager"))
                .FirstOrDefault(t => t != null);
            Assert.NotNull(tankManager);
            var shouldExclude = tankManager!.GetMethod(
                "ShouldExcludeNexusFrayerFromTankTargeting",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.NotNull(shouldExclude);

            Assert.Equal(true, shouldExclude!.Invoke(null, new object[] { true, 576U, 26793U, false, false, false }));
            Assert.Equal(true, shouldExclude.Invoke(null, new object[] { true, 576U, 26793U, true, true, false }));
            Assert.Equal(true, shouldExclude.Invoke(null, new object[] { true, 576U, 26793U, true, false, true }));
            Assert.Equal(false, shouldExclude.Invoke(null, new object[] { true, 576U, 26793U, true, false, false }));
            Assert.Equal(false, shouldExclude.Invoke(null, new object[] { false, 576U, 26793U, false, false, false }));
            Assert.Equal(false, shouldExclude.Invoke(null, new object[] { true, 574U, 26793U, false, false, false }));
            Assert.Equal(false, shouldExclude.Invoke(null, new object[] { true, 576U, 26794U, false, false, false }));
        }

        [Fact]
        public void NexusCrystallineFrayer_DeprioritizationAndRepullCooldown_PreferKillableTargets()
        {
            Assert.True(SquadTankBridge.IsRegeneratingNexusFrayer(576U, 26793U, ormorokDead: false));
            Assert.False(SquadTankBridge.IsRegeneratingNexusFrayer(576U, 26793U, ormorokDead: true));
            Assert.False(SquadTankBridge.IsRegeneratingNexusFrayer(576U, 28231U, ormorokDead: false));
            Assert.False(SquadTankBridge.IsRegeneratingNexusFrayer(574U, 26793U, ormorokDead: false));

            double tankedFrayer = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 4f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: true);
            double rangedCasterTender = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 25f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: false);
            double healerPeelFrayer = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 15f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: true);
            double healerPeelReal = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 15f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: false);
            double healerPeelFrayerMelee = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 5f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: true);
            double tankedRealMelee = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 5f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: false);

            Assert.True(rangedCasterTender > tankedFrayer);
            Assert.True(healerPeelReal > healerPeelFrayer);
            Assert.True(healerPeelFrayer > tankedFrayer);
            Assert.True(healerPeelFrayerMelee > tankedRealMelee);

            long now = 50_000L;
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 1UL,
                candidateFocusGuid: 2UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: now - 1000L,
                nowUtcMs: now,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: true));

            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 2UL,
                candidateFocusGuid: 1UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: now - 1000L,
                nowUtcMs: now,
                candidateIsDeprioritizedFrayer: true,
                currentIsDeprioritizedFrayer: false));

            SquadTankBridge.ResetPullStateForTests();
            try
            {
                const ulong frayerGuid = 0xF1300068A9000028UL;
                SquadTankBridge.RecordDownedFrayerPullCooldown(frayerGuid, now);
                Assert.True(SquadTankBridge.IsFrayerPullDeprioritized(frayerGuid, now + 5000L));
                Assert.False(SquadTankBridge.IsFrayerPullDeprioritized(frayerGuid, now + SquadTankBridge.RegeneratingFrayerPullCooldownMs + 1L));

                var leader = new SquadLeaderState
                {
                    LeaderGuid = 1UL,
                    LeaderName = "Bedogie",
                    MapId = 576U,
                    Members = new List<SquadMemberSummary>
                    {
                        new() { Guid = 1UL, CharacterName = "Bedogie", IsConnected = true, HasTelemetry = true, MapId = 576U },
                        new() { Guid = 2UL, CharacterName = "Sentino", IsConnected = true, HasTelemetry = true, MapId = 576U }
                    }
                };
                Assert.False(SquadTankBridge.CanClearBacktrackPathBlocker(
                    leader, 24f, "Bedoes", blockerFound: true, blockerPackSize: 1,
                    blockerIsBoss: false, bossPullBlocked: false, blockerIsDeprioritizedFrayer: true));
            }
            finally
            {
                SquadTankBridge.ResetPullStateForTests();
            }
        }

        [Fact]
        public void HardBacktrack_Over80Yards_PreservesBreadcrumbsWhileSuddenJumpClears()
        {
            var coord = new SquadCoordinatorService();
            var settings = new SquadSettings
            {
                BotMode = SquadBotMode.Dungeon,
                Role = SquadRole.TankLeader,
                IsCoordinator = true,
                CoordinatorName = "Bedogie",
                ExpectedMemberNamesCsv = "Bedogie,Bedoes",
                HardBacktrackDistance = 75f,
                SoftWaitDistance = 40f
            };
            var profile = new SquadProfileSnapshot { HasProfile = true, MapId = 576U };
            var dungeon = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 225U,
                ActiveDungeonMapId = 576U
            };

            SquadMemberState MakeMember(string name, ulong guid, SquadRole role, float x) =>
                new()
                {
                    CharacterName = name,
                    Guid = guid,
                    Role = role,
                    Class = role == SquadRole.TankLeader ? WoWClass.Paladin : WoWClass.Warlock,
                    Level = 72,
                    HealthPercent = 100f,
                    PowerPercent = 100f,
                    PowerType = WoWPowerType.Mana,
                    MapId = 576U,
                    X = x,
                    Y = 0f,
                    Z = 0f,
                    IsInsideDungeon = true,
                    HasDungeonTelemetry = true
                };

            long now = 50_000L;
            var followerState = MakeMember("Bedoes", 2UL, SquadRole.DpsRanged, 0f);
            SquadConnectedMemberSnapshot WrapFollower(long ts) =>
                new()
                {
                    CharacterName = "Bedoes",
                    IsConnected = true,
                    LastReceivedUtcMs = ts,
                    Handshake = new SquadHandshake { CharacterName = "Bedoes", Guid = 2UL, Role = SquadRole.DpsRanged, Class = WoWClass.Warlock, Level = 72 },
                    LatestState = followerState
                };

            SquadLeaderState latest = null!;
            for (int step = 0; step <= 18; step++)
            {
                float tankX = step * 10f;
                followerState.X = tankX;
                now += 200L;
                var tankState = MakeMember("Bedogie", 1UL, SquadRole.TankLeader, tankX);
                latest = coord.EvaluateTick(settings, tankState, new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            }

            Assert.False(coord.IsHardBacktracking);
            int preBacktrackCount = latest.Breadcrumbs.Count;
            int generationBefore = latest.Breadcrumbs[^1].RouteGeneration;
            Assert.True(preBacktrackCount >= 18);

            // Follower respawns back at entrance (x=0), activating hard backtrack with tail frozen at x=180.
            followerState.X = 0f;
            for (int back = 0; back <= 9; back++)
            {
                float tankX = 180f - back * 10f;
                now += 200L;
                var tankState = MakeMember("Bedogie", 1UL, SquadRole.TankLeader, tankX);
                latest = coord.EvaluateTick(settings, tankState, new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
                Assert.True(coord.IsHardBacktracking);
            }

            Assert.Equal(preBacktrackCount, latest.Breadcrumbs.Count);
            Assert.Equal(generationBefore, latest.Breadcrumbs[^1].RouteGeneration);

            // When follower catches up at x=90, resuming forward movement must trim the abandoned x=100..180 suffix.
            followerState.X = 90f;
            now += 200L;
            var catchupTank = MakeMember("Bedogie", 1UL, SquadRole.TankLeader, 90f);
            catchupTank.Y = 10f;
            var afterRebase = coord.EvaluateTick(settings, catchupTank, new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            Assert.False(coord.IsHardBacktracking);
            Assert.True(afterRebase.Breadcrumbs.Count < preBacktrackCount);
            Assert.True(afterRebase.Breadcrumbs[^1].RouteGeneration > generationBefore);
            Assert.All(afterRebase.Breadcrumbs, b => Assert.Equal(afterRebase.Breadcrumbs[^1].RouteGeneration, b.RouteGeneration));
            Assert.Equal(90f, afterRebase.Breadcrumbs[^1].X, precision: 1);
            Assert.Equal(10f, afterRebase.Breadcrumbs[^1].Y, precision: 1);

            followerState.X = 0f;
            now += 200L;
            var jumpedTank = MakeMember("Bedogie", 1UL, SquadRole.TankLeader, 250f);
            coord.EvaluateTick(settings, MakeMember("Bedogie", 1UL, SquadRole.TankLeader, 90f), new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            now += 200L;
            var afterJump = coord.EvaluateTick(settings, jumpedTank, new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            Assert.Empty(afterJump.Breadcrumbs);

            // An invalid-map frame (HasValidMap=false) during zoning must not clear an active breadcrumb trail.
            var coord2 = new SquadCoordinatorService();
            SquadLeaderState validRoute = null!;
            for (int step = 0; step < 3; step++)
            {
                now += 200L;
                followerState.X = step * 10f;
                validRoute = coord2.EvaluateTick(settings, MakeMember("Bedogie", 1UL, SquadRole.TankLeader, step * 10f),
                    new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            }
            Assert.Equal(3, validRoute.Breadcrumbs.Count);
            int genValid = validRoute.Breadcrumbs[^1].RouteGeneration;

            now += 200L;
            var invalidMapTank = MakeMember("Bedogie", 1UL, SquadRole.TankLeader, 500f);
            invalidMapTank.MapId = 0U;
            invalidMapTank.HasValidMap = false;
            var duringInvalidMap = coord2.EvaluateTick(settings, invalidMapTank, new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            Assert.Equal(3, duringInvalidMap.Breadcrumbs.Count);
            Assert.Equal(genValid, duringInvalidMap.Breadcrumbs[^1].RouteGeneration);

            now += 200L;
            var resumedValid = coord2.EvaluateTick(settings, MakeMember("Bedogie", 1UL, SquadRole.TankLeader, 25f),
                new[] { WrapFollower(now) }, profile, 0UL, 0UL, 0L, 0f, now, dungeon: dungeon);
            Assert.Equal(4, resumedValid.Breadcrumbs.Count);
            Assert.Equal(genValid, resumedValid.Breadcrumbs[^1].RouteGeneration);
        }

        [Fact]
        public void FollowerAtRouteTail_DoesNotRewindBackward_AndCorridorFallbackStaysSafe()
        {
            var route = new List<SquadBreadcrumb>
            {
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 1, X = 0f, Y = 0f, Z = 0f },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 2, X = 10f, Y = 0f, Z = 0f },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 3, X = 20f, Y = 0f, Z = 0f },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 4, X = 30f, Y = 0f, Z = 0f },
                new() { MapId = 576U, RouteGeneration = 1, Sequence = 5, X = 40f, Y = 0f, Z = 0f }
            };
            var progress = new SquadTravelProgress
            {
                MapId = 576U,
                LeaderGuid = 1UL,
                RouteGeneration = 1,
                LastReachedSequence = 5
            };
            var leader = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                MapId = 576U,
                X = 65f,
                Y = 0f,
                Z = 0f,
                Breadcrumbs = route
            };

            WoWPoint nextPos = SquadFormationService.ComputeDungeonFollowPosition(
                new WoWPoint(47f, 0f, 0f), leader, 0, progress);
            Assert.Equal(5, progress.LastReachedSequence);
            Assert.True(nextPos.X > 55f, $"Expected forward follow toward leader, got {nextPos}");

            var longRoute = Enumerable.Range(0, 12)
                .Select(i => new SquadBreadcrumb { MapId = 576U, RouteGeneration = 1, Sequence = i + 1, X = i * 10f, Y = 0f, Z = 0f })
                .ToList();
            var longProgress = new SquadTravelProgress { MapId = 576U, LeaderGuid = 1UL, RouteGeneration = 1, LastReachedSequence = 12 };
            var farLeader = new SquadLeaderState { LeaderGuid = 1UL, MapId = 576U, X = 115f, Y = 0f, Z = 0f, Breadcrumbs = longRoute };
            WoWPoint rewound = SquadFormationService.ComputeDungeonFollowPosition(
                new WoWPoint(5f, 0f, 0f), farLeader, 0, longProgress);
            Assert.True(rewound.X > 5f && rewound.X < 25f, $"Expected forward rewind after >60y drop behind route tail, got {rewound}");
            Assert.True(longProgress.LastReachedSequence < 12);

            WoWPoint fallbackWhenUnsafe = PartyGrindBot.SelectDungeonTankFollowDestination(
                currentLocation: new WoWPoint(0f, 0f, 0f),
                tankLocation: new WoWPoint(50f, 0f, 0f),
                tankInLineOfSight: false,
                tankPointSafe: false,
                computedBackGoal: new WoWPoint(50f, 0f, 0f),
                breadcrumbs: route,
                mapId: 576U,
                pathPrecision: 2.0f,
                isPointSafe: pt => pt.X < 5f,
                isPathSafe: _ => true);
            Assert.Equal(new WoWPoint(50f, 0f, 0f), fallbackWhenUnsafe);

            var trimmedRoute = Enumerable.Range(0, 5)
                .Select(i => new SquadBreadcrumb { MapId = 576U, RouteGeneration = 1, Sequence = i + 1, X = i * 10f, Y = 0f, Z = 0f })
                .ToList();
            var trimmedProgress = new SquadTravelProgress { MapId = 576U, LeaderGuid = 1UL, RouteGeneration = 1, LastReachedSequence = 9 };
            var trimmedLeader = new SquadLeaderState { LeaderGuid = 1UL, MapId = 576U, X = 60f, Y = 0f, Z = 0f, Breadcrumbs = trimmedRoute };
            WoWPoint rejoinedAfterTrim = SquadFormationService.ComputeDungeonFollowPosition(
                new WoWPoint(15f, 0f, 0f), trimmedLeader, 0, trimmedProgress);
            Assert.True(trimmedProgress.LastReachedSequence < 9);
            Assert.InRange(rejoinedAfterTrim.X, 19f, 41f);
        }

        [Fact]
        public void CombatMeleePackExemption_ExcludesNormalMobIdleNeighbors_KeepsTrapExemption()
        {
            var engagedPos = new WoWPoint(125f, 0f, 0f);
            var adjacentPackMob = new WoWPoint(130f, 0f, 0f);
            var idleUnits = new[] { (501UL, adjacentPackMob) };

            var normalCombatMelee = SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "combat-melee", 401UL, 26795U, targetEngaged: true, engagedPos, idleUnits, packSize: 2);
            Assert.Empty(normalCombatMelee);

            var trapCombatMelee = SquadTankBridge.ExpectedTargetAdjacentIdleMembers(
                "combat-melee", 402UL, 26918U, targetEngaged: true, engagedPos, idleUnits, packSize: 2);
            Assert.Contains(501UL, trapCombatMelee);
            Assert.False(SquadTankBridge.WasObservedEngagedNexusFrayer(402UL));

            var coordPos = new WoWPoint(500f, 0f, 0f);
            var rosterTankPos = new WoWPoint(540f, 0f, 0f);
            var pugTankPos = new WoWPoint(535f, 0f, 0f);
            var dungeonLeaderWithRosterTank = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                EffectiveTankGuid = 2UL,
                MapId = 576U,
                X = coordPos.X,
                Y = coordPos.Y,
                Z = coordPos.Z,
                Members = new List<SquadMemberSummary>
                {
                    new SquadMemberSummary
                    {
                        Guid = 2UL,
                        Role = SquadRole.TankLeader,
                        IsConnected = true,
                        IsDead = false,
                        IsGhost = false,
                        MapId = 576U,
                        X = rosterTankPos.X,
                        Y = rosterTankPos.Y,
                        Z = rosterTankPos.Z
                    }
                }
            };
            Assert.True(PartyGrindBot.TryResolveDungeonPeelTargetPosition(true, dungeonLeaderWithRosterTank, 576U, 3UL, pugTankPos, out var resolvedLocal));
            Assert.Equal(pugTankPos, resolvedLocal);
            Assert.True(PartyGrindBot.TryResolveDungeonPeelTargetPosition(true, dungeonLeaderWithRosterTank, 576U, 3UL, null, out var resolvedRoster));
            Assert.Equal(rosterTankPos, resolvedRoster);

            var dungeonLeaderMissingTank = new SquadLeaderState
            {
                LeaderGuid = 1UL,
                EffectiveTankGuid = 99UL,
                MapId = 576U,
                X = coordPos.X,
                Y = coordPos.Y,
                Z = coordPos.Z
            };
            Assert.False(PartyGrindBot.TryResolveDungeonPeelTargetPosition(true, dungeonLeaderMissingTank, 576U, 3UL, null, out _));
            Assert.True(PartyGrindBot.TryResolveDungeonPeelTargetPosition(false, dungeonLeaderMissingTank, 576U, 3UL, pugTankPos, out var resolvedNonDungeon));
            Assert.Equal(coordPos, resolvedNonDungeon);
        }

        [Fact]
        public void NexusCrystallineFrayer_SkippedWhenIdle_RetainsNonFrayerFocusOverDpsAndHealerPeel_AndExcludedFromAdvanceSafetyAndCc()
        {
            Assert.True(SquadTankBridge.ShouldSkipRegeneratingNexusFrayerForTrashOrPull(
                isRegeneratingFrayer: true,
                inCombat: false,
                targetingSquad: false));
            Assert.False(SquadTankBridge.ShouldSkipRegeneratingNexusFrayerForTrashOrPull(
                isRegeneratingFrayer: true,
                inCombat: true,
                targetingSquad: false));
            Assert.False(SquadTankBridge.ShouldSkipRegeneratingNexusFrayerForTrashOrPull(
                isRegeneratingFrayer: false,
                inCombat: false,
                targetingSquad: false));

            Assert.False(PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true,
                isDead: false,
                canSelect: true,
                attackable: true,
                isHostile: true,
                inCombat: false,
                isFriendly: false,
                isPlayer: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 15f,
                scanRadius: 65f,
                isIdleRegeneratingFrayer: true));
            Assert.True(PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true,
                isDead: false,
                canSelect: true,
                attackable: true,
                isHostile: true,
                inCombat: false,
                isFriendly: false,
                isPlayer: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 15f,
                scanRadius: 65f,
                isIdleRegeneratingFrayer: false));

            double dpsPeelFrayer = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 5f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: true);
            double tankedKeeper = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 5f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false,
                isDeprioritizedFrayer: false);
            Assert.True(tankedKeeper > dpsPeelFrayer);

            long now = 75_000L;
            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 2UL,
                candidateFocusGuid: 1UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: true,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: now - 5000L,
                nowUtcMs: now,
                candidateIsDeprioritizedFrayer: true,
                currentIsDeprioritizedFrayer: false));

            Assert.True(SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("advance", isRegeneratingFrayer: true));
            Assert.True(SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("follow", isRegeneratingFrayer: true));
            Assert.False(SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("advance", isRegeneratingFrayer: false));
            Assert.False(SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("pull-approach", isRegeneratingFrayer: true));
            Assert.False(SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("combat-melee", isRegeneratingFrayer: true));

            Assert.False(SquadCombatCrowdControl.IsCandidateEligibleForCombatCc(
                unitGuid: 999UL,
                focusGuid: 100UL,
                isAliveAttackableHostile: true,
                isBoss: false,
                isCrowdControlled: false,
                isEngagedWithSquad: true,
                hasActiveDamagingDot: false,
                spellName: "Banish",
                isDeprioritizedFrayer: true));
        }

        [Fact]
        public void ShouldUseFlyingGhostApproach_OnlyAllowsFlyingDungeonGhostsOnOutlandOrNorthrend()
        {
            Assert.False(PartyGrindBot.ShouldUseFlyingGhostApproach(false, true, true, true, 571U));
            Assert.False(PartyGrindBot.ShouldUseFlyingGhostApproach(true, false, true, true, 571U));
            Assert.False(PartyGrindBot.ShouldUseFlyingGhostApproach(true, true, false, false, 571U));
            Assert.False(PartyGrindBot.ShouldUseFlyingGhostApproach(true, true, true, true, 0U));
            Assert.True(PartyGrindBot.ShouldUseFlyingGhostApproach(true, true, false, true, 571U));
            Assert.True(PartyGrindBot.ShouldUseFlyingGhostApproach(true, true, true, false, 571U));
            Assert.True(PartyGrindBot.ShouldUseFlyingGhostApproach(true, true, true, false, 530U));
        }
    }
}
