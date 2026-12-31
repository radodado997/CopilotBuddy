using System;
using System.Collections.Generic;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class DungeonPullAndManaGuardTests
    {
        private static readonly WoWPoint Origin = new WoWPoint(100f, 200f, 30f);

        [Theory]
        [InlineData(true, 79f, 80, false, true)]
        [InlineData(true, 80f, 80, false, false)]
        [InlineData(true, 79f, 80, true, false)]
        [InlineData(false, 0f, 80, false, false)]
        public void RestDrinkingRequiresManaBelowTargetAndNoActiveDrink(
            bool usesMana, float mana, int target, bool aura, bool expected)
        {
            Assert.Equal(expected, PartyGrindBot.ShouldDrinkDuringRest(usesMana, mana, target, aura));
        }

        [Fact]
        public void DungeonPull_ApproachesToRangedStandoffAndDoesNotMeleeForLineOfSight()
        {
            var from = new WoWPoint(0f, 0f, 0f);
            var target = new WoWPoint(50f, 0f, 0f);
            var ranged = SquadTankBridge.GetPullApproachPoint(from, target, 28f, false);
            Assert.Equal(26f, ranged.Distance(target), 2);
            var losStep = SquadTankBridge.GetPullApproachPoint(new WoWPoint(22f, 0f, 0f), target, 28f, true);
            Assert.Equal(25f, losStep.Distance(target), 2);
            var alreadyClose = new WoWPoint(30f, 0f, 0f);
            Assert.Equal(alreadyClose, SquadTankBridge.GetPullApproachPoint(alreadyClose, target, 28f, true));
        }

        [Fact]
        public void DungeonPaladin_WaitsForRangedOpenerInsteadOfFallingBackToMelee()
        {
            Assert.True(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, false, SquadTankBridge.DungeonPullAction.Approach));
            Assert.True(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, false, SquadTankBridge.DungeonPullAction.CastOpener));
            Assert.False(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, false, hasWaitablePullSpell: false, SquadTankBridge.DungeonPullAction.Approach));
            Assert.False(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, false, hasWaitablePullSpell: false, SquadTankBridge.DungeonPullAction.CastOpener));
            Assert.False(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, true, SquadTankBridge.DungeonPullAction.Approach));
            Assert.False(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Paladin, false, SquadTankBridge.DungeonPullAction.AbandonAndBlacklist));
            Assert.False(SquadTankBridge.ShouldHoldPaladinDungeonPull(WoWClass.Warrior, false, SquadTankBridge.DungeonPullAction.Approach));
        }

        [Fact]
        public void PostGraceAdvanceHoldEscalatesAfterStallTimeout()
        {
            long holdStarted = 0;
            Assert.False(PartyGrindBot.IsPostGraceAdvanceHoldStalled(ref holdStarted, 1000L, 4000L));
            Assert.Equal(1000L, holdStarted);
            Assert.False(PartyGrindBot.IsPostGraceAdvanceHoldStalled(ref holdStarted, 4999L, 4000L));
            Assert.True(PartyGrindBot.IsPostGraceAdvanceHoldStalled(ref holdStarted, 5000L, 4000L));
            Assert.Equal(0L, holdStarted);
        }

        [Fact]
        public void TankShieldGuard_RejectsDirectAndSecondBounceIntoIdlePack()
        {
            var target = new WoWPoint(100f, 100f, 0f);
            var engaged = new[] { new WoWPoint(109f, 100f, 0f) };
            Assert.False(SquadTankBridge.IsShieldBounceSafe(target, engaged, new[] { new WoWPoint(105f, 100f, 0f) }));
            Assert.False(SquadTankBridge.IsShieldBounceSafe(target, engaged, new[] { new WoWPoint(118f, 100f, 0f) }));
            Assert.True(SquadTankBridge.IsShieldBounceSafe(target, engaged, new[] { new WoWPoint(130f, 100f, 0f) }));
            Assert.True(SquadTankBridge.IsShieldBounceSafe(target, engaged, Array.Empty<WoWPoint>()));
        }

        [Fact]
        public void PullApproach_AllowsOnlyTheSmallSelectedPackButNotOtherIdleHostiles()
        {
            var start = new WoWPoint(55.8f, 11.32f, -13.21f);
            var approach = new WoWPoint(59.84f, 18.28f, -13.22f);
            var target = new WoWPoint(68f, 43f, -13.22f);
            var packMate = new WoWPoint(66.48f, 41.37f, -13.22f);
            var outsider = new WoWPoint(60f, 30f, -13.22f);
            var units = new[] { (Guid: 2UL, Location: packMate), (Guid: 3UL, Location: outsider) };

            Assert.False(SquadTankBridge.IsTankChasePathSafe(start, new[] { approach }, new[] { packMate }));
            var expected = SquadTankBridge.ExpectedPullPackMembers(1UL, target, units, 2);
            Assert.Contains(2UL, expected);
            Assert.DoesNotContain(3UL, expected);
            Assert.True(SquadTankBridge.IsTankChasePathSafe(start, new[] { approach }, Array.Empty<WoWPoint>()));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(start, new[] { approach }, new[] { outsider }));
            Assert.Empty(SquadTankBridge.ExpectedPullPackMembers(1UL, target, units, 4));
            Assert.Empty(SquadTankBridge.ExpectedPullPackMembers(0UL, target, units, 2));
        }

        [Theory]
        [InlineData(false, 1300L, 1000L, 0f, true)]
        [InlineData(false, 1299L, 1000L, 0f, false)]
        [InlineData(true, 1300L, 1000L, 0f, false)]
        [InlineData(false, 1300L, 1000L, 0.16f, false)]
        [InlineData(false, 900L, 1000L, 0f, false)]
        [InlineData(false, 1300L, 0L, 0f, false)]
        public void CastTimePullWaitsForStationarySettling(bool moving, long now, long since, float displacement, bool expected)
        {
            Assert.Equal(expected, SquadTankBridge.IsPullCastSettled(moving, now, since, displacement));
        }

        [Fact]
        public void TankChaseGuard_ChecksEveryPathSegmentAndAllowsRetreat()
        {
            var from = new WoWPoint(100f, 100f, 0f);
            var hostile = new WoWPoint(140f, 100f, 0f);
            Assert.False(SquadTankBridge.IsTankChasePathSafe(from,
                new[] { new WoWPoint(130f, 100f, 0f) }, new[] { hostile }));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(from,
                new[] { new WoWPoint(100f, 130f, 0f), new WoWPoint(130f, 100f, 0f) }, new[] { hostile }));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from,
                new[] { new WoWPoint(100f, 130f, 0f) }, new[] { hostile }));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(new WoWPoint(125f, 100f, 0f),
                new[] { new WoWPoint(110f, 100f, 0f) }, new[] { hostile }));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(new WoWPoint(140f, 100f, 20f),
                new[] { new WoWPoint(110f, 100f, 0f), new WoWPoint(130f, 100f, 0f) }, new[] { hostile }));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(new WoWPoint(125f, 100f, 0f),
                new[] { new WoWPoint(130f, 100f, 0f) }, new[] { hostile }));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from,
                new[] { new WoWPoint(140f, 100f, 0f) }, new[] { new WoWPoint(140f, 100f, 30f) }));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from,
                new[] { new WoWPoint(140f, 100f, 0f) }, Array.Empty<WoWPoint>()));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(
                new WoWPoint(110f, 100f, 0f),
                new[] { new WoWPoint(130f, 100f, 0f), new WoWPoint(111f, 100f, 0f) },
                new[] { hostile }));
        }

        [Fact]
        public void TankChaseGuard_AllowsExpiredDungeonAdvanceToApproachBlockerButKeepsCloseBuffer()
        {
            var from = new WoWPoint(374.26f, -39.19f, 24.60f);
            var destination = new WoWPoint(378.87f, -22.40f, 24.72f);
            var blocker = new WoWPoint(396.62f, -6.06f, 22.76f);

            Assert.Equal(SquadTankBridge.TankChaseClearance, SquadTankBridge.GetTankMoveClearance("combat"));
            Assert.Equal(SquadTankBridge.DungeonAdvanceBypassClearance,
                SquadTankBridge.GetTankMoveClearance("advance"));
            Assert.Equal(SquadTankBridge.PrePullCcApproachClearance,
                SquadTankBridge.GetTankMoveClearance("prepull-cc"));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(from, new[] { destination }, new[] { blocker }));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from, new[] { destination }, new[] { blocker },
                SquadTankBridge.GetTankMoveClearance("advance")));
            Assert.True(SquadTankBridge.IsTankChasePathSafe(from, new[] { destination }, new[] { blocker },
                SquadTankBridge.GetTankMoveClearance("prepull-cc")));
            Assert.False(SquadTankBridge.IsTankChasePathSafe(new WoWPoint(0f, 0f, 0f),
                new[] { new WoWPoint(10f, 0f, 0f) }, new[] { new WoWPoint(29f, 0f, 0f) },
                SquadTankBridge.DungeonAdvanceBypassClearance));
        }

        [Fact]
        public void DungeonAdvanceStep_ClampsDistantBossApproachToASingleBreadcrumb()
        {
            var from = Origin;
            var boss = new WoWPoint(190f, 200f, 30f);

            WoWPoint step = SquadDungeonService.ResolveDungeonAdvanceStep(from, boss, Array.Empty<WoWPoint>());

            Assert.NotEqual(WoWPoint.Zero, step);
            Assert.Equal(SquadDungeonService.DungeonAdvanceStepDistance, step.Distance(from), 2);
            Assert.True(step.X > from.X && step.X < boss.X);
            Assert.Equal(from.Y, step.Y, 3);
        }

        [Fact]
        public void DungeonAdvanceStep_KeepsTheFinalCrumbWhenItIsCloserThanOneStep()
        {
            var from = Origin;
            var crumb = new WoWPoint(106f, 208f, 30f);

            WoWPoint step = SquadDungeonService.ResolveDungeonAdvanceStep(from, crumb, new List<WoWPoint>());

            Assert.Equal(crumb, step);
        }

        [Fact]
        public void DungeonAdvanceStep_RefusesCorridorThatStillHoldsLiveTrash()
        {
            var from = Origin;
            var objective = new WoWPoint(160f, 200f, 30f);
            var trash = new[] { new WoWPoint(110f, 204f, 30f) };

            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, trash));
        }

        [Fact]
        public void DungeonAdvanceStep_IgnoresTrashBesideTheCorridorAndOnAnotherFloor()
        {
            var from = Origin;
            var objective = new WoWPoint(160f, 200f, 30f);

            var beside = new[] { new WoWPoint(110f, 230f, 30f) };
            Assert.NotEqual(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, beside));

            var upstairs = new[] { new WoWPoint(110f, 200f, 70f) };
            Assert.NotEqual(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, upstairs));
        }

        [Fact]
        public void DungeonAdvanceStep_IgnoresTrashTrailingBehindTheLeader()
        {
            var from = Origin;
            var objective = new WoWPoint(160f, 200f, 30f);
            var trailing = new[] { new WoWPoint(95f, 200f, 30f) };

            Assert.NotEqual(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, trailing));
        }

        [Fact]
        public void DungeonAdvanceStep_CanBeForcedForwardWhenTheCorridorStaysBlocked()
        {
            var from = Origin;
            var objective = new WoWPoint(160f, 200f, 30f);
            var trash = new[] { new WoWPoint(110f, 204f, 30f) };

            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, trash));
            Assert.NotEqual(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, trash, clearance: 0f));
        }

        [Fact]
        public void DungeonAdvanceStep_ReturnsZeroWithoutAnObjective()
        {
            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(WoWPoint.Zero, new WoWPoint(110f, 200f, 30f), null));
            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolveDungeonAdvanceStep(Origin, WoWPoint.Zero, null));
        }

        [Fact]
        public void CorridorSegmentDistance_MeasuresPerpendicularOffsetAndEndpoints()
        {
            var from = Origin;
            var to = new WoWPoint(110f, 200f, 30f);

            Assert.Equal(0f, SquadDungeonService.DistanceToCorridorSegment(new WoWPoint(105f, 200f, 30f), from, to), 3);
            Assert.Equal(5f, SquadDungeonService.DistanceToCorridorSegment(new WoWPoint(105f, 205f, 30f), from, to), 3);
            Assert.Equal(10f, SquadDungeonService.DistanceToCorridorSegment(new WoWPoint(90f, 200f, 30f), from, to), 3);
        }

        [Theory]
        [InlineData(75.0, 100.0, 75.0)]
        [InlineData(75.0, 50.0, 75.0)]
        [InlineData(75.0, 44.0, 60.0)]
        [InlineData(75.0, 25.0, 50.0)]
        [InlineData(75.0, 10.0, 35.0)]
        [InlineData(30.0, 10.0, 30.0)]
        public void ManaReserve_LowersHealThresholdOnlyWhileTheHealerIsLowOnMana(
            double baseline, double healerManaPercent, double expected)
        {
            Assert.Equal(expected, SquadHealBridge.ApplyManaReserveThreshold(baseline, healerManaPercent), 3);
        }

        [Fact]
        public void BlessingAssignment_GivesEveryTargetOneOwningPaladin()
        {
            var protectionPaladin = new[] { "Blessing of Sanctuary", "Blessing of Kings", "Blessing of Might", "Blessing of Wisdom" };
            var retributionPaladin = new[] { "Blessing of Kings", "Blessing of Might" };
            var known = new List<IReadOnlyList<string>> { protectionPaladin, retributionPaladin };

            var tank = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.TankLeader, WoWClass.Paladin, known);
            Assert.Equal(0, tank.CasterIndex);
            Assert.Equal("Blessing of Sanctuary", tank.SpellName);

            var healer = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.Healer, WoWClass.Priest, known);
            Assert.Equal(0, healer.CasterIndex);
            Assert.Equal("Blessing of Wisdom", healer.SpellName);

            var melee = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.DpsMelee, WoWClass.Rogue, known);
            Assert.Equal(0, melee.CasterIndex);
            Assert.Equal("Blessing of Might", melee.SpellName);

            var balanceDruid = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.DpsRanged, WoWClass.Druid, known);
            Assert.Equal(0, balanceDruid.CasterIndex);
            Assert.Equal("Blessing of Wisdom", balanceDruid.SpellName);

            var eleShaman = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.DpsRanged, WoWClass.Shaman, known);
            Assert.Equal(0, eleShaman.CasterIndex);
            Assert.Equal("Blessing of Wisdom", eleShaman.SpellName);

            var hybridOffHeal = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.HybridOffHeal, WoWClass.Druid, known);
            Assert.Equal(0, hybridOffHeal.CasterIndex);
            Assert.Equal("Blessing of Wisdom", hybridOffHeal.SpellName);

            var feralDruid = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.DpsMelee, WoWClass.Druid, known);
            Assert.Equal(0, feralDruid.CasterIndex);
            Assert.Equal("Blessing of Might", feralDruid.SpellName);
        }

        [Fact]
        public void ShouldApplyFocusRaidMarker_RequiresMatchingLocalTargetAndNoCcReservation()
        {
            Assert.True(SquadPartyBuffService.ShouldApplyFocusRaidMarker(500UL, 500UL, false));
            Assert.False(SquadPartyBuffService.ShouldApplyFocusRaidMarker(501UL, 500UL, false));
            Assert.False(SquadPartyBuffService.ShouldApplyFocusRaidMarker(500UL, 500UL, true));
            Assert.False(SquadPartyBuffService.ShouldApplyFocusRaidMarker(0UL, 0UL, false));
        }

        [Fact]
        public void BlessingAssignment_HandsTheTargetToThePaladinThatKnowsTheBlessing()
        {
            var lowLevel = new[] { "Blessing of Might" };
            var veteran = new[] { "Blessing of Might", "Blessing of Kings", "Blessing of Wisdom" };
            var known = new List<IReadOnlyList<string>> { lowLevel, veteran };

            var might = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.DpsMelee, WoWClass.Rogue, known);
            Assert.Equal(0, might.CasterIndex);
            Assert.Equal("Blessing of Might", might.SpellName);

            var wisdom = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.Healer, WoWClass.Priest, known);
            Assert.Equal(1, wisdom.CasterIndex);
            Assert.Equal("Blessing of Wisdom", wisdom.SpellName);

            var tank = SquadPartyBuffService.SelectBlessingAssignment(SquadRole.TankLeader, WoWClass.Warrior, known);
            Assert.Equal(1, tank.CasterIndex);
            Assert.Equal("Blessing of Kings", tank.SpellName);
        }

        [Fact]
        public void BlessingAssignment_ReturnsNoOwnerWhenNobodyKnowsABlessing()
        {
            var none = SquadPartyBuffService.SelectBlessingAssignment(
                SquadRole.DpsMelee, WoWClass.Rogue, new List<IReadOnlyList<string>>());
            Assert.Equal(-1, none.CasterIndex);
            Assert.Equal(string.Empty, none.SpellName);

            var emptySpellLists = SquadPartyBuffService.SelectBlessingAssignment(
                SquadRole.TankLeader,
                WoWClass.Warrior,
                new List<IReadOnlyList<string>> { Array.Empty<string>(), Array.Empty<string>() });
            Assert.Equal(-1, emptySpellLists.CasterIndex);
            Assert.Equal(string.Empty, emptySpellLists.SpellName);
        }

        [Fact]
        public void AnyExistingBlessing_LocksTheBuffSlotAgainstOtherPaladins()
        {
            Assert.True(SquadPartyBuffService.HasAnyPaladinBlessing(aura => aura == "Blessing of Kings"));
            Assert.True(SquadPartyBuffService.HasAnyPaladinBlessing(aura => aura == "Greater Blessing of Might"));
            Assert.False(SquadPartyBuffService.HasAnyPaladinBlessing(aura => aura == "Arcane Intellect"));
            Assert.False(SquadPartyBuffService.HasAnyPaladinBlessing(_ => false));
        }

        [Fact]
        public void DungeonPullOpener_PrefersSingleTargetSpellWhenTheTargetHasPackNeighbours()
        {
            string[] packed = SquadTankBridge.GetPullSpellPriority(WoWClass.Paladin, isolatedTarget: false);
            Assert.Equal(new[] { "Hand of Reckoning", "Exorcism" }, packed);

            string[] packedUndead = SquadTankBridge.GetPullSpellPriority(
                WoWClass.Paladin, isolatedTarget: false, targetIsUndeadOrDemon: true);
            Assert.Equal(packed, packedUndead);

            string[] isolated = SquadTankBridge.GetPullSpellPriority(WoWClass.Paladin, isolatedTarget: true);
            Assert.Equal(new[] { "Avenger's Shield", "Exorcism", "Hand of Reckoning" }, isolated);

            Assert.Equal(new[] { "Heroic Throw", "Taunt", "Shoot", "Throw" },
                SquadTankBridge.GetPullSpellPriority(WoWClass.Warrior, isolatedTarget: false));
            Assert.Empty(SquadTankBridge.GetPullSpellPriority(WoWClass.Hunter, isolatedTarget: true));
        }

        [Fact]
        public void TankCombatTargetWeight_PenalizesDistantCastersOverNearbyMeleeMobs_ThrottlesTaunt_AndClearsDeadCoordinator()
        {
            double nearbyMeleeMob = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 4.5f,
                tankInCombat: true);
            double nearbyHealerPeel = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 6.0f,
                tankInCombat: true);
            double distantCasterHittingHealer = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 20.0f,
                tankInCombat: true);

            Assert.True(nearbyHealerPeel > nearbyMeleeMob);
            Assert.True(nearbyMeleeMob > distantCasterHittingHealer);

            Assert.False(SquadTankBridge.CanAttemptTauntPeel(lastGlobalTauntMs: 10000L, lastMobTauntMs: 0L, nowMs: 11500L));
            Assert.False(SquadTankBridge.CanAttemptTauntPeel(lastGlobalTauntMs: 5000L, lastMobTauntMs: 9000L, nowMs: 12000L));
            Assert.True(SquadTankBridge.CanAttemptTauntPeel(lastGlobalTauntMs: 5000L, lastMobTauntMs: 5000L, nowMs: 10000L));

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.ShouldClearCoordinatorTargetsWhenDead(isDead: true, isGhost: false));
            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.ShouldClearCoordinatorTargetsWhenDead(isDead: false, isGhost: true));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.ShouldClearCoordinatorTargetsWhenDead(isDead: false, isGhost: false));
        }

        [Fact]
        public void DungeonPolylineAdvanceStep_FollowsNavmeshCorridorAroundObstacle()
        {
            var from = new WoWPoint(2519.44f, 917.63f, 46.07f);
            var objective = new WoWPoint(2517.19f, 859.79f, 47.68f);
            var polyPath = new[]
            {
                from,
                new WoWPoint(2529.44f, 917.63f, 46.07f),
                new WoWPoint(2529.44f, 907.63f, 46.57f),
                new WoWPoint(2518.74f, 899.65f, 46.57f)
            };

            WoWPoint step = SquadDungeonService.ResolvePolylineAdvanceStep(
                from,
                polyPath,
                objective,
                Array.Empty<WoWPoint>());

            Assert.NotEqual(WoWPoint.Zero, step);
            Assert.Equal(2529.44f, step.X, 2);
            Assert.Equal(909.64f, step.Y, 2);
            Assert.Equal(8.0f, new WoWPoint(2529.44f, 917.63f, 46.07f).Distance(step), 2);
            Assert.True(step.Distance(new WoWPoint(2518.74f, 899.65f, 46.57f)) > 5f);
        }

        [Fact]
        public void DungeonPolylineAdvanceStep_RefusesBlockedSegmentAndFallsBackWhenEmpty()
        {
            var from = Origin;
            var objective = new WoWPoint(160f, 200f, 30f);
            var polyPath = new[]
            {
                from,
                new WoWPoint(110f, 200f, 30f),
                new WoWPoint(110f, 208f, 30f)
            };
            var trashOnTurn = new[] { new WoWPoint(110f, 206f, 30f) };

            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolvePolylineAdvanceStep(
                from, polyPath, objective, trashOnTurn));

            WoWPoint besideTrash = SquadDungeonService.ResolvePolylineAdvanceStep(
                from, polyPath, objective, new[] { new WoWPoint(130f, 206f, 30f) });
            Assert.Equal(new WoWPoint(110f, 208f, 30f), besideTrash);

            WoWPoint fallback = SquadDungeonService.ResolvePolylineAdvanceStep(
                from, Array.Empty<WoWPoint>(), objective, Array.Empty<WoWPoint>());
            Assert.Equal(SquadDungeonService.ResolveDungeonAdvanceStep(from, objective, Array.Empty<WoWPoint>()), fallback);
        }

        [Fact]
        public void DungeonPullLosRecovery_AdvancesCloserAndBlacklistsAfterRepeatFailure()
        {
            Assert.True(SquadTankBridge.IsLineOfSightErrorMessage("Target not in line of sight"));
            Assert.True(SquadTankBridge.IsLineOfSightErrorMessage("You are not in LINE OF SIGHT"));
            Assert.True(SquadTankBridge.IsLineOfSightErrorMessage("Ziel nicht im Sichtfeld", "Ziel nicht im Sichtfeld"));
            Assert.False(SquadTankBridge.IsLineOfSightErrorMessage("Out of range.", "Ziel nicht im Sichtfeld"));
            Assert.False(SquadTankBridge.IsLineOfSightErrorMessage("Out of range."));
            Assert.False(SquadTankBridge.IsLineOfSightErrorMessage(null));

            Assert.Equal(
                SquadTankBridge.DungeonPullAction.CastOpener,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, false, long.MaxValue, false, 0, 22f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.HoldAfterCast,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 300L, false, 0, 22f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.HoldAfterCast,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1600L, false, 0, 22f, isCasting: true));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.Approach,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 50L, true, 1, 20f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.Approach,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1300L, false, 1, 20f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.CastOpener,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1300L, true, 1, 5.0f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.AbandonAndBlacklist,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 50L, true, 2, 5.0f));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.HoldAfterCast,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 300L, false, 2, 5.2f, isBossInMeleeClearLos: true));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.CastOpener,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1250L, false, 2, 5.2f, isBossInMeleeClearLos: true));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.CastOpener,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1250L, false, 3, 5.2f, isBossInMeleeClearLos: true));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.AbandonAndBlacklist,
                SquadTankBridge.EvaluateDungeonPullStep(true, true, true, 1250L, false, 4, 5.2f, isBossInMeleeClearLos: true));
        }

        [Fact]
        public void DungeonPullElevationPenalty_StronglyPrefersSameFloorOverElevatedLedge()
        {
            double olafFloor = SquadTankBridge.ComputeDungeonPullElevationPenalty(-48.5f, -49.0f);
            double baelogLedge = SquadTankBridge.ComputeDungeonPullElevationPenalty(-44.45f, -49.0f);

            Assert.Equal(0.0, olafFloor);
            Assert.True(baelogLedge < -150.0);
        }

        [Fact]
        public void BacklineCornerLos_MovesTowardTankWhenFar_YieldsNearTank_AndPrefersLosBreadcrumb()
        {
            Assert.Equal(
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.BacklineCornerAction.MoveTowardTankForLos,
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateEngagedNoLosBacklineAction(
                    engaged: true, inLineOfSpellSight: false, distanceToTank: 18f, hasTankPosition: true));
            Assert.Equal(
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.BacklineCornerAction.YieldToCombatRoutine,
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateEngagedNoLosBacklineAction(
                    engaged: true, inLineOfSpellSight: false, distanceToTank: 8f, hasTankPosition: true));
            Assert.Equal(
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.BacklineCornerAction.None,
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateEngagedNoLosBacklineAction(
                    engaged: true, inLineOfSpellSight: true, distanceToTank: 18f, hasTankPosition: true));
            Assert.Equal(
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.BacklineCornerAction.None,
                CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateEngagedNoLosBacklineAction(
                    engaged: false, inLineOfSpellSight: false, distanceToTank: 18f, hasTankPosition: true));

            var tankPos = new WoWPoint(100f, 100f, 0f);
            var mobPos = new WoWPoint(110f, 100f, 0f);
            var blindCrumb = new SquadBreadcrumb { X = 84f, Y = 100f, Z = 0f, MapId = 70U };
            var losCrumb = new SquadBreadcrumb { X = 88f, Y = 94f, Z = 0f, MapId = 70U };
            var crumbs = new[] { losCrumb, blindCrumb };

            WoWPoint chosen = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos,
                0f,
                mobPos,
                crumbs,
                70U,
                16f,
                0,
                1,
                lineOfSightCheck: (candidate, _) => candidate.Y < 99.0f);

            Assert.NotEqual(WoWPoint.Zero, chosen);
            Assert.True(chosen.Y < 99.0f);
            Assert.True(chosen.Distance(mobPos) >= 16f);

            WoWPoint unreachable = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos,
                0f,
                mobPos,
                crumbs,
                70U,
                16f,
                0,
                1,
                lineOfSightCheck: null,
                isReachableCheck: _ => false);
            Assert.Equal(WoWPoint.Zero, unreachable);
        }

        [Fact]
        public void DungeonObjectScripts_YieldToCombatAndLoot_AndApplyEscalatingCooldown()
        {
            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(
                inDungeonMode: true,
                meInCombat: false,
                leaderInCombat: false,
                leaderFocusTargetGuid: 0UL,
                combatOrHealNeeded: false,
                hasNearbyThreat: false,
                lootNeeded: false,
                restOrProvisionNeeded: false));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, true, false, 0UL, false, false, false, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, true, 0UL, false, false, false, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, false, 999UL, false, false, false, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, false, 0UL, true, false, false, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, false, 0UL, false, true, false, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, false, 0UL, false, false, true, false));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.CanRunDungeonObjectScripts(true, false, false, 0UL, false, false, false, true));

            var service = new SquadDungeonService();
            const ulong altarGuid = 0x130511UL;

            service.RecordObjectScriptSuccess(altarGuid, 10_000L);
            Assert.True(service.IsObjectSuppressedAt(altarGuid, 14_999L));
            Assert.False(service.IsObjectSuppressedAt(altarGuid, 15_000L));

            service.RecordObjectScriptSuccess(altarGuid, 20_000L);
            Assert.True(service.IsObjectSuppressedAt(altarGuid, 79_999L));
            Assert.False(service.IsObjectSuppressedAt(altarGuid, 80_000L));

            service.RecordObjectScriptSuccess(altarGuid, 90_000L);
            Assert.True(service.IsObjectSuppressedAt(altarGuid, 389_999L));

            service.ClearObjectScriptTracking();
            Assert.False(service.IsObjectSuppressedAt(altarGuid, 95_000L));

            service.RecordObjectScriptTimeout(altarGuid, 100_000L);
            Assert.True(service.IsObjectSuppressedAt(altarGuid, 129_999L));
        }

        [Fact]
        public void DungeonChestLooting_HandlesUnlockedFlags_AndDelegatesOnlyToEffectiveTank()
        {
            Assert.True(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.NoDespawn));

            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Active,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Destroyed,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.InUse));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.NotSelectable));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.CanLootUnlockedChest(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.ConditionInteract));

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadBotMode.Dungeon, isInsideDungeonMap: true, SquadRole.TankLeader, localGuid: 100UL, effectiveTankGuid: 100UL));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadBotMode.Dungeon, isInsideDungeonMap: true, SquadRole.DpsRanged, localGuid: 200UL, effectiveTankGuid: 100UL));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadBotMode.Dungeon, isInsideDungeonMap: true, SquadRole.Healer, localGuid: 300UL, effectiveTankGuid: 0UL));
            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadBotMode.Dungeon, isInsideDungeonMap: false, SquadRole.DpsRanged, localGuid: 200UL, effectiveTankGuid: 100UL));
            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadBotMode.OpenWorldGrind, isInsideDungeonMap: false, SquadRole.DpsRanged, localGuid: 200UL, effectiveTankGuid: 100UL));
        }

        [Fact]
        public void ComputeDungeonStandoffPosition_PrefersReachableLoSGeometricOverBlindBreadcrumb()
        {
            var tankPos = new WoWPoint(100f, 100f, 0f);
            var targetPos = new WoWPoint(110f, 100f, 0f);
            var breadcrumbs = new[]
            {
                new SquadBreadcrumb { MapId = 70U, X = 100f, Y = 88f, Z = 0f, TimestampUtcMs = 1000L }
            };

            WoWPoint chosen = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos,
                tankFacingRadians: 0f,
                mapId: 70U,
                standoffDistance: 16f,
                backlineSlotIndex: 0,
                totalBacklineCount: 1,
                breadcrumbs: breadcrumbs,
                focusTargetPos: targetPos,
                lineOfSightCheck: (from, _) => from.Y > 92f,
                isReachableCheck: _ => true);

            Assert.True(chosen.Y > 92f);
            Assert.NotEqual(WoWPoint.Zero, chosen);
        }

        [Fact]
        public void ComputeDungeonStandoffPosition_DeduplicatesRepeatedProjectedDestinations()
        {
            var tankPos = new WoWPoint(100f, 100f, 0f);
            var targetPos = new WoWPoint(100f, 110f, 0f);
            var breadcrumbs = new[]
            {
                new SquadBreadcrumb { MapId = 70U, X = 80f, Y = 100f, Z = 0f, TimestampUtcMs = 1000L },
                new SquadBreadcrumb { MapId = 70U, X = 82f, Y = 100f, Z = 0f, TimestampUtcMs = 2000L },
                new SquadBreadcrumb { MapId = 70U, X = 84f, Y = 100f, Z = 0f, TimestampUtcMs = 3000L }
            };

            var checkedPoints = new List<WoWPoint>();
            WoWPoint chosen = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos,
                tankFacingRadians: 0f,
                mapId: 70U,
                standoffDistance: 16f,
                backlineSlotIndex: 0,
                totalBacklineCount: 1,
                breadcrumbs: breadcrumbs,
                focusTargetPos: targetPos,
                lineOfSightCheck: null,
                isReachableCheck: pt =>
                {
                    checkedPoints.Add(pt);
                    return false;
                });

            Assert.Equal(WoWPoint.Zero, chosen);
            Assert.Equal(2, checkedPoints.Count);
            Assert.Equal(1, checkedPoints.Count(p => p == new WoWPoint(84f, 100f, 0f)));
            Assert.Equal(1, checkedPoints.Count(p => p == new WoWPoint(100f, 84f, 0f)));
        }
    }

    public sealed class DungeonPullBlacklistStateTests : IDisposable
    {
        public DungeonPullBlacklistStateTests()
        {
            SquadTankBridge.ResetPullStateForTests();
        }

        public void Dispose()
        {
            SquadTankBridge.ResetPullStateForTests();
            SquadContext.TryConsumeSkipBossRequest(out _);
        }

        [Fact]
        public void TempBlacklist_BlocksUntilExpiryAndClearsOnReset()
        {
            const ulong baelogGuid = 0xDEAD0001UL;
            SquadTankBridge.BlacklistPullTarget(baelogGuid, 10_000L);
            Assert.True(SquadTankBridge.IsTemporarilyPullBlacklisted(baelogGuid, 17_999L));
            Assert.False(SquadTankBridge.IsTemporarilyPullBlacklisted(baelogGuid, 18_000L));
            SquadTankBridge.BlacklistPullTarget(baelogGuid, 20_000L);
            Assert.True(SquadTankBridge.IsTemporarilyPullBlacklisted(baelogGuid, 21_000L));
            SquadTankBridge.ResetPullStateForTests();
            Assert.False(SquadTankBridge.IsTemporarilyPullBlacklisted(baelogGuid, 21_000L));
            Assert.True(SquadTankBridge.ShouldRejectIdlePullTarget(isTemporarilyBlacklisted: true, targetEngaged: false));
            Assert.False(SquadTankBridge.ShouldRejectIdlePullTarget(isTemporarilyBlacklisted: true, targetEngaged: true));
        }

        [Fact]
        public void CorridorBlock_SlowTwoSecondTicksDoNotResetEightSecondGraceWindow()
        {
            uint blockedMap = 0U;
            WoWPoint blockedObj = WoWPoint.Zero;
            long lastEval = 0L;
            long blockedSince = 0L;
            long now = 5_000_000L;
            var reveloshPos = new WoWPoint(-233.5f, 171.1f, -44.6f);

            bool firstHold = CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonCorridorBlock(
                bypassTrashGrace: false,
                hasTrashOnSegment: true,
                70U,
                reveloshPos,
                ref blockedMap,
                ref blockedObj,
                ref lastEval,
                ref blockedSince,
                now,
                out bool newlyBlocked,
                out bool graceExpired);
            Assert.True(firstHold);
            Assert.True(newlyBlocked);
            Assert.False(graceExpired);

            for (int tick = 1; tick <= 4; tick++)
            {
                now += 1700L;
                bool hold = CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonCorridorBlock(
                    bypassTrashGrace: false,
                    hasTrashOnSegment: true,
                    70U,
                    reveloshPos,
                    ref blockedMap,
                    ref blockedObj,
                    ref lastEval,
                    ref blockedSince,
                    now,
                    out bool restarted,
                    out bool tickExpired);
                Assert.True(hold);
                Assert.False(restarted);
                Assert.False(tickExpired);
            }

            now += 1700L;
            bool holdAtEnd = CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonCorridorBlock(
                bypassTrashGrace: false,
                hasTrashOnSegment: true,
                70U,
                reveloshPos,
                ref blockedMap,
                ref blockedObj,
                ref lastEval,
                ref blockedSince,
                now,
                out _,
                out bool expiredAtEnd);
            Assert.False(holdAtEnd);
            Assert.True(expiredAtEnd);
            Assert.Equal(0L, blockedSince);
        }

        [Fact]
        public void DungeonTrashScan_MatchesPullEligibilityAndExcludesUnpullableUnits()
        {
            float radius = CopilotBuddy.Bots.PartyGrind.PartyGrindBot.DungeonTrashScanRadius;

            Assert.Equal(35f, radius);
            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: true, inCombat: false, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 34.5f, scanRadius: radius));

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: false, inCombat: true, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 15f, scanRadius: radius));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: true, inCombat: false, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 38f, scanRadius: radius));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: false, inCombat: false, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 12f, scanRadius: radius));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: false, attackable: true,
                isHostile: true, inCombat: false, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: false,
                distance: 12f, scanRadius: radius));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: true, inCombat: false, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: true,
                distance: 12f, scanRadius: radius));

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.IsEligibleDungeonTrashUnit(
                isValid: true, isDead: false, canSelect: true, attackable: true,
                isHostile: true, inCombat: true, isFriendly: false, isPlayer: false,
                isCritter: false, isNonCombatPet: false, hasControllingPlayer: false,
                inPullBlackspot: true,
                distance: 12f, scanRadius: radius));
        }

        [Fact]
        public void DungeonObjectTimeout_SuspendsWhileCastingOrChanneling()
        {
            long started = 100_000L;
            long afterCutoff = started + SquadDungeonService.ObjectRunningTimeoutMs;

            Assert.False(SquadDungeonService.ShouldTimeOutDungeonObjectHandler(started, afterCutoff, isCastingOrChanneling: true));
            Assert.True(SquadDungeonService.ShouldTimeOutDungeonObjectHandler(started, afterCutoff, isCastingOrChanneling: false));
            Assert.False(SquadDungeonService.ShouldTimeOutDungeonObjectHandler(started, afterCutoff - 1L, isCastingOrChanneling: false));
        }

        [Fact]
        public void PullAndLeaderNavCaches_ReuseWithinTtlAndMoveToleranceOnly()
        {
            var origin = new WoWPoint(-250f, 134f, -47f);
            var target = new WoWPoint(-233.5f, 171.1f, -44.6f);

            Assert.True(SquadTankBridge.ShouldReusePullNavCache(
                70U, origin, target, 35f, 10_000L,
                70U, new WoWPoint(-249.5f, 134f, -47f), target, 35f, 10_400L));
            Assert.False(SquadTankBridge.ShouldReusePullNavCache(
                70U, origin, target, 35f, 10_000L,
                70U, origin, target, 35f, 10_500L));
            Assert.False(SquadTankBridge.ShouldReusePullNavCache(
                70U, origin, target, 35f, 10_000L,
                70U, new WoWPoint(-247f, 134f, -47f), target, 35f, 10_100L));
            Assert.False(SquadTankBridge.ShouldReusePullNavCache(
                70U, origin, target, 35f, 10_000L,
                109U, origin, target, 35f, 10_100L));

            Assert.True(SquadDungeonService.ShouldReuseLeaderTargetCache(
                10_000L, 70U, origin, 6910U, PoiType.None, WoWPoint.Zero, 0, target,
                10_250L, 70U, new WoWPoint(-249f, 134f, -47f), 6910U, PoiType.None, WoWPoint.Zero, 0));
            Assert.False(SquadDungeonService.ShouldReuseLeaderTargetCache(
                10_000L, 70U, origin, 6910U, PoiType.None, WoWPoint.Zero, 0, target,
                10_400L, 70U, origin, 6910U, PoiType.None, WoWPoint.Zero, 0));
            Assert.False(SquadDungeonService.ShouldReuseLeaderTargetCache(
                10_000L, 70U, origin, 6910U, PoiType.None, WoWPoint.Zero, 0, target,
                10_100L, 70U, origin, 7228U, PoiType.None, WoWPoint.Zero, 0));
            Assert.False(SquadDungeonService.ShouldReuseLeaderTargetCache(
                10_000L, 70U, origin, 6910U, PoiType.None, WoWPoint.Zero, 0, target,
                10_100L, 70U, new WoWPoint(-234f, 170f, -44.6f), 6910U, PoiType.None, WoWPoint.Zero, 0));
        }

        [Fact]
        public void SquadDungeonService_ObjectDelegationAndEmptyBossArrivalGuards_WorkAsExpected()
        {
            var p1 = new WoWPoint(10f, 20f, 30f);
            var p2 = new WoWPoint(40f, 50f, 30f);

            Assert.True(SquadDungeonService.ShouldDelegateObjectHotspotAndSkipCooldown(
                PoiType.None, WoWPoint.Zero, PoiType.Hotspot, p1));
            Assert.True(SquadDungeonService.ShouldDelegateObjectHotspotAndSkipCooldown(
                PoiType.Hotspot, p1, PoiType.Hotspot, p2));
            Assert.False(SquadDungeonService.ShouldDelegateObjectHotspotAndSkipCooldown(
                PoiType.Hotspot, p1, PoiType.Hotspot, p1));
            Assert.False(SquadDungeonService.ShouldDelegateObjectHotspotAndSkipCooldown(
                PoiType.None, WoWPoint.Zero, PoiType.Kill, p1));

            Assert.False(SquadDungeonService.ShouldRecordObjectSuccessCooldown(delegatedHotspotMove: true, isContinuousEvent: false));
            Assert.False(SquadDungeonService.ShouldRecordObjectSuccessCooldown(delegatedHotspotMove: false, isContinuousEvent: true));
            Assert.True(SquadDungeonService.ShouldRecordObjectSuccessCooldown(delegatedHotspotMove: false, isContinuousEvent: false));

            var pathOnlyBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss();
            pathOnlyBoss.Path.Add(p2);
            Assert.Equal(p2, SquadDungeonService.ResolveProfileBossNavTarget(pathOnlyBoss));

            var pointBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss { X = 1f, Y = 2f, Z = 3f };
            Assert.Equal(new WoWPoint(1f, 2f, 3f), SquadDungeonService.ResolveProfileBossNavTarget(pointBoss));
            Assert.Equal(WoWPoint.Zero, SquadDungeonService.ResolveProfileBossNavTarget(new global::Bots.DungeonBuddy.Profiles.Handlers.Boss()));

            long arrivedAt = 50_000L;
            Assert.False(SquadDungeonService.ShouldMarkMissingProfileBossDead(
                false, true, p1, p1, SquadDungeonService.HotspotArrivalDistance,
                arrivedAt, arrivedAt + SquadDungeonService.EmptyBossArrivalGraceMs - 1L,
                false, false));
            Assert.False(SquadDungeonService.ShouldMarkMissingProfileBossDead(
                false, true, p1, p1, SquadDungeonService.HotspotArrivalDistance,
                arrivedAt, arrivedAt + SquadDungeonService.EmptyBossArrivalGraceMs,
                false, hasActiveObjectHandler: true));
            Assert.True(SquadDungeonService.ShouldMarkMissingProfileBossDead(
                false, true, p1, p1, SquadDungeonService.HotspotArrivalDistance,
                arrivedAt, arrivedAt + SquadDungeonService.EmptyBossArrivalGraceMs,
                false, false));

            var talkComposite = Assert.IsType<TreeSharp.Decorator>(
                global::Bots.DungeonBuddy.Helpers.ScriptHelpers.CreateTalkToNpc(999999));
            Assert.IsType<TreeSharp.PrioritySelector>(talkComposite.DecoratedChild);
        }

        [Fact]
        public void SquadDungeonService_EventBoss_IsExcludedFromEmptyArrivalAutoMarkDead()
        {
            Assert.True(SquadDungeonService.IsEventBoss(28234U));
            Assert.False(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(28234U));

            Assert.True(SquadDungeonService.IsEventBoss(31134U));
            Assert.False(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(31134U));

            Assert.False(SquadDungeonService.IsEventBoss(27978U));
            Assert.True(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(27978U));
        }

        [Fact]
        public void SquadDungeonService_AltBossNavTarget_KeepsBreadcrumbProgressAndOnlyEndsAtTheEncounterEndpoint()
        {
            var firstCrumb = new WoWPoint(100f, 100f, 0f);
            var secondCrumb = new WoWPoint(120f, 100f, 0f);
            var encounterEndpoint = new WoWPoint(140f, 100f, 0f);
            var pathOnlyBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss { Entry = 5711U };
            pathOnlyBoss.Path.Add(firstCrumb);
            pathOnlyBoss.Path.Add(secondCrumb);
            pathOnlyBoss.Path.Add(encounterEndpoint);

            int breadcrumbIndex = 0;
            Assert.Equal(firstCrumb, SquadDungeonService.ResolveProfileBossNavTarget(
                pathOnlyBoss, new WoWPoint(95f, 100f, 0f), ref breadcrumbIndex));
            Assert.Equal(0, breadcrumbIndex);

            Assert.Equal(secondCrumb, SquadDungeonService.ResolveProfileBossNavTarget(
                pathOnlyBoss, firstCrumb, ref breadcrumbIndex));
            Assert.Equal(1, breadcrumbIndex);

            Assert.Equal(encounterEndpoint, SquadDungeonService.ResolveProfileBossNavTarget(
                pathOnlyBoss, secondCrumb, ref breadcrumbIndex));
            Assert.Equal(2, breadcrumbIndex);

            Assert.Equal(encounterEndpoint, SquadDungeonService.ResolveProfileBossNavTarget(
                pathOnlyBoss, encounterEndpoint, ref breadcrumbIndex));
            Assert.Equal(3, breadcrumbIndex);

            var locatedBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss { X = 5f, Y = 6f, Z = 7f };
            locatedBoss.Path.Add(firstCrumb);
            int locatedBreadcrumbIndex = 2;
            Assert.Equal(new WoWPoint(5f, 6f, 7f), SquadDungeonService.ResolveProfileBossNavTarget(
                locatedBoss, firstCrumb, ref locatedBreadcrumbIndex));
            Assert.Equal(2, locatedBreadcrumbIndex);
        }

        [Fact]
        public void TankBonusPrioritizesEngagedBossOverAddsAndIgnoresPriorityTrapForTankWhileDpsAllowsIt()
        {
            double healerPeelAdd = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: true,
                isTargetingHealer: true,
                alreadyInCombatWithSquad: true,
                distanceToTank: 4f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: false);
            double engagedDistantBoss = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 16f,
                tankInCombat: true,
                isBoss: true,
                isPriorityTrap: false);
            double engagedTrapForTank = SquadTankBridge.ComputeTankTargetBonus(
                isTargetingNonTankPartyMember: false,
                isTargetingHealer: false,
                alreadyInCombatWithSquad: true,
                distanceToTank: 18f,
                tankInCombat: true,
                isBoss: false,
                isPriorityTrap: true);

            Assert.True(engagedDistantBoss > healerPeelAdd);
            Assert.True(engagedTrapForTank < 0.0);

            var leader = new SquadLeaderState { FocusTargetGuid = 100UL, SecondaryTargetGuid = 0UL };
            Assert.True(SquadTankBridge.IsAllowedDpsTarget(
                unitGuid: 500UL,
                unitInCombat: true,
                targetingMeOrPet: false,
                targetingPartyMember: false,
                myAggroGuid: 0UL,
                leader: leader,
                distanceToTank: 18f,
                tankAlive: true,
                isPriorityTrap: true));
            Assert.False(SquadTankBridge.IsAllowedDpsTarget(
                unitGuid: 500UL,
                unitInCombat: true,
                targetingMeOrPet: false,
                targetingPartyMember: false,
                myAggroGuid: 0UL,
                leader: leader,
                distanceToTank: 18f,
                tankAlive: true,
                isPriorityTrap: false));
        }

        [Fact]
        public void ShouldRetainCombatFocusSwitchesToBossOverAddAndHoldsBossFocus()
        {
            long now = 50000L;
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 200UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: true,
                currentIsBoss: false,
                focusChangedUtcMs: now - 100L,
                nowUtcMs: now));

            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 200UL,
                candidateFocusGuid: 100UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: true,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: true,
                focusChangedUtcMs: now - 20000L,
                nowUtcMs: now));
        }

        [Fact]
        public void LiveAuraAndTableGuardsRejectWorldTransitionsAndCorruptAuraCounts()
        {
            Assert.False(PartyGrindBot.CanReadLiveUnitAuras(isInWorld: false, inWorldTransition: false));
            Assert.False(PartyGrindBot.CanReadLiveUnitAuras(isInWorld: true, inWorldTransition: true));
            Assert.True(PartyGrindBot.CanReadLiveUnitAuras(isInWorld: true, inWorldTransition: false));

            Assert.False(Styx.WoWInternals.WoWObjects.WoWUnit.IsPlausibleAuraTable(0x1000U, -1));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWUnit.IsPlausibleAuraTable(0x1000U, 0));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWUnit.IsPlausibleAuraTable(0x1000U, 500000));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWUnit.IsPlausibleAuraTable(0U, 12));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWUnit.IsPlausibleAuraTable(0x1000U, 24));
        }

        [Fact]
        public void HealCancellationIncludesShackleUndeadAndRangedAssist()
        {
            Assert.True(SquadHealBridge.IsCancellableCastForHeal("Shackle Undead"));
            Assert.True(SquadHealBridge.IsCancellableCastForHeal("Smite"));
            Assert.False(SquadHealBridge.IsCancellableCastForHeal("Flash Heal"));
            Assert.False(SquadHealBridge.IsCancellableCastForHeal(null));
        }

        [Fact]
        public void DungeonPull_AllowsNavigableGroundNonLosTargetsAndPrefersVisibleTargetsFirst()
        {
            Assert.True(SquadTankBridge.IsDungeonPullLineOfSightOrNavigable(
                inLineOfSight: false, isFlying: false, isNavigatorLoaded: true, canNavigateWithinDistance: true));
            Assert.False(SquadTankBridge.IsDungeonPullLineOfSightOrNavigable(
                inLineOfSight: false, isFlying: false, isNavigatorLoaded: false, canNavigateWithinDistance: true));
            Assert.False(SquadTankBridge.IsDungeonPullLineOfSightOrNavigable(
                inLineOfSight: false, isFlying: false, isNavigatorLoaded: true, canNavigateWithinDistance: false));
            Assert.False(SquadTankBridge.IsDungeonPullLineOfSightOrNavigable(
                inLineOfSight: false, isFlying: true, isNavigatorLoaded: true, canNavigateWithinDistance: true));
            Assert.True(SquadTankBridge.IsDungeonPullLineOfSightOrNavigable(
                inLineOfSight: true, isFlying: true, isNavigatorLoaded: true, canNavigateWithinDistance: false));
            Assert.True(SquadTankBridge.ComputeDungeonPullLineOfSightPenalty(true) >
                        SquadTankBridge.ComputeDungeonPullLineOfSightPenalty(false));
        }

        [Fact]
        public void DungeonPullApproach_ClosesInBeyondRangedStandoffWhenSpellSightIsBlocked()
        {
            var from = new WoWPoint(119.05f, 82.81f, 105.24f);
            var target = new WoWPoint(111.59f, 61.40f, 109.01f);

            WoWPoint losHoldPoint = SquadTankBridge.GetDungeonPullApproachDestination(
                from, target, 28.5f, inApproachRange: true, forceMeleeFallback: false,
                inLineOfSpellSight: true, pathPrecision: 1f);
            Assert.Equal(from, losHoldPoint);

            WoWPoint blockedLosAdvancePoint = SquadTankBridge.GetDungeonPullApproachDestination(
                from, target, 28.5f, inApproachRange: true, forceMeleeFallback: false,
                inLineOfSpellSight: false, pathPrecision: 1f);
            Assert.True(blockedLosAdvancePoint.Distance(target) < from.Distance(target) - 5f);
        }

        [Fact]
        public void DungeonAdvance_ResolvesSafePartialStepAndForcesPastExpiredIdleHostileDeadlock()
        {
            var from = new WoWPoint(119.05f, 82.81f, 105.24f);
            var fullStep = new WoWPoint(120.03f, 65.70f, 109.09f);
            var blocker = new WoWPoint(111.59f, 61.40f, 109.01f);

            WoWPoint partialStep = SquadDungeonService.ResolveSafePartialAdvanceStep(
                from,
                new[] { from, fullStep },
                fullStep,
                pt => SquadTankBridge.IsTankChasePathSafe(
                    from,
                    new[] { pt },
                    new[] { blocker },
                    SquadTankBridge.DungeonAdvanceBypassClearance),
                minProgressYards: 2.0f);
            Assert.NotEqual(WoWPoint.Zero, partialStep);
            Assert.True(from.Distance(partialStep) >= 2.0f);
            Assert.True(partialStep.Distance2D(blocker) >= SquadTankBridge.DungeonAdvanceBypassClearance);

            WoWPoint noProgressPartial = SquadDungeonService.ResolveSafePartialAdvanceStep(
                new WoWPoint(119.5f, 79.0f, 106.2f),
                null,
                fullStep,
                pt => SquadTankBridge.IsTankChasePathSafe(
                    new WoWPoint(119.5f, 79.0f, 106.2f),
                    new[] { pt },
                    new[] { blocker },
                    SquadTankBridge.DungeonAdvanceBypassClearance),
                minProgressYards: 2.0f);
            Assert.Equal(WoWPoint.Zero, noProgressPartial);

            long holdStarted = 0L;
            Assert.False(PartyGrindBot.ShouldForcePastPostGraceIdleHostileBlock(
                hasPullFocus: false, inCombat: false, canNavigateStep: true,
                SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, ref holdStarted, 1000L, 4500L));
            Assert.Equal(1000L, holdStarted);
            Assert.False(PartyGrindBot.ShouldForcePastPostGraceIdleHostileBlock(
                hasPullFocus: false, inCombat: false, canNavigateStep: true,
                SquadTankBridge.TankMoveBlockReason.PathUnavailable, ref holdStarted, 6000L, 4500L));
            Assert.Equal(0L, holdStarted);
            Assert.False(PartyGrindBot.ShouldForcePastPostGraceIdleHostileBlock(
                hasPullFocus: false, inCombat: false, canNavigateStep: true,
                SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, ref holdStarted, 2000L, 4500L));
            Assert.True(PartyGrindBot.ShouldForcePastPostGraceIdleHostileBlock(
                hasPullFocus: false, inCombat: false, canNavigateStep: true,
                SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, ref holdStarted, 6500L, 4500L));
            Assert.Equal(0L, holdStarted);
        }

        [Fact]
        public void BlockedPullApproachUsesLongerCooldownAndAllowsPartialLosStep()
        {
            const ulong blockedGuid = 0xDEAD0099UL;
            SquadTankBridge.BlacklistPullTarget(blockedGuid, 10_000L, SquadTankBridge.PullBlockedApproachBlacklistMs);
            Assert.True(SquadTankBridge.IsTemporarilyPullBlacklisted(blockedGuid, 28_000L));
            Assert.False(SquadTankBridge.IsTemporarilyPullBlacklisted(blockedGuid, 35_000L));

            var from = new WoWPoint(119.18f, 82.39f, 105.53f);
            var pullPoint = new WoWPoint(112.77f, 64.65f, 108.47f);
            var strategistBehindPack = new WoWPoint(109.54f, 45.55f, 109.00f);

            Assert.False(SquadTankBridge.IsTankChasePathSafe(from, new[] { pullPoint }, new[] { strategistBehindPack }));
            WoWPoint partialLosStep = SquadDungeonService.ResolveSafePartialAdvanceStep(
                from,
                new[] { from, pullPoint },
                pullPoint,
                candidate => SquadTankBridge.IsTankChasePathSafe(from, new[] { candidate }, new[] { strategistBehindPack }),
                minProgressYards: 1.5f,
                sampleIntervalYards: 1.0f);

            Assert.NotEqual(WoWPoint.Zero, partialLosStep);
            Assert.True(from.Distance(partialLosStep) >= 1.5f);
            Assert.True(partialLosStep.Distance2D(strategistBehindPack) >= SquadTankBridge.TankChaseClearance);
        }

        [Fact]
        public void IsTankChasePathSafe_ClipsRampToHostileHeightBand()
        {
            var rampStart = new WoWPoint(100f, 100f, 0f);
            var rampEnd = new WoWPoint(112f, 100f, 12f);
            var upperHostile = new WoWPoint(100f, 101f, 12f);

            Assert.False(SquadTankBridge.IsTankChasePathSafe(rampStart, new[] { rampEnd }, new[] { upperHostile }));

            var flatEnd = new WoWPoint(112f, 100f, 0f);
            Assert.True(SquadTankBridge.IsTankChasePathSafe(rampStart, new[] { flatEnd }, new[] { upperHostile }));
        }

        [Fact]
        public void HasTrashOnPolylineStep_ChecksEarlierLegsOnHairpinReturn()
        {
            var start = new WoWPoint(0f, 0f, 0f);
            var turnStart = new WoWPoint(20f, 0f, 0f);
            var turnEnd = new WoWPoint(20f, 0.25f, 0f);
            var returnEnd = new WoWPoint(0f, 0.25f, 0f);
            var path = new[] { start, turnStart, turnEnd, returnEnd };
            var stepOnReturnLeg = new WoWPoint(5f, 0.25f, 0f);
            var trashAtTurn = new WoWPoint(20f, 5f, 0f);

            Assert.True(SquadDungeonService.HasTrashOnPolylineStep(
                start, path, stepOnReturnLeg, new[] { trashAtTurn }, clearance: 10f));
        }

        [Fact]
        public void EnemyHealerAdd_PrioritizesDpsAndCloseTankInterruptWithoutPullingDistantClerics()
        {
            Assert.True(SquadTankBridge.IsEnemyHealerUnitName("Alliance Cleric"));
            Assert.True(SquadTankBridge.IsEnemyHealerUnitName("Horde Cleric"));
            Assert.False(SquadTankBridge.IsEnemyHealerUnitName("Alliance Berserker"));
            Assert.True(SquadTankBridge.IsEnemyCastingHealSpell("Flash Heal"));
            Assert.False(SquadTankBridge.IsEnemyCastingHealSpell("Whirlwind"));

            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForDps(false, true, true, false));
            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForDps(false, true, false, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForDps(true, true, true, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForDps(false, false, true, true));

            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, false, true, 26f, true));
            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 15f, true));
            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 22f, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 24f, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, true, 32f, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(true, true, true, true, 5f, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 24f, true, isCurrentFocus: false));
            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 24f, true, isCurrentFocus: true));
            Assert.True(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 35f, true, isCurrentFocus: true));
            Assert.False(SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(false, true, true, false, 37f, true, isCurrentFocus: true));
            Assert.False(SquadTankBridge.IsEnemyHealerConnectedToSquad(false, false, false, false, false));
            Assert.False(SquadTankBridge.IsEnemyHealerConnectedToSquad(false, true, false, false, true));
            Assert.True(SquadTankBridge.IsEnemyHealerConnectedToSquad(true, false, false, false, false));
            Assert.True(SquadTankBridge.IsEnemyHealerConnectedToSquad(false, false, true, false, false));
            Assert.True(SquadTankBridge.IsEnemyHealerConnectedToSquad(false, false, false, true, false));
            Assert.True(SquadTankBridge.IsEnemyHealerConnectedToSquad(false, false, false, false, true));
            Assert.True(SquadTankBridge.IsEnemyHealerConnectedToSquad(true, true, false, false, false));
            Assert.True(SquadTankBridge.ShouldIncludeEngagedEnemyHealer(true, true, true, 40f));
            Assert.False(SquadTankBridge.ShouldIncludeEngagedEnemyHealer(true, true, false, 40f));
            Assert.False(SquadTankBridge.ShouldIncludeEngagedEnemyHealer(false, true, true, 40f));
            Assert.False(SquadTankBridge.ShouldIncludeEngagedEnemyHealer(true, false, true, 40f));
            Assert.False(SquadTankBridge.ShouldIncludeEngagedEnemyHealer(true, true, true, 65f));
        }

        [Fact]
        public void CombatFocus_EnemyHealerPreemptsBossAndHoldsAgainstBossUntilTrapOverrides()
        {
            long t = 20_000L;
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 200UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: true,
                focusChangedUtcMs: t,
                nowUtcMs: t + 128_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: true,
                currentIsEnemyHealer: false));

            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 200UL,
                candidateFocusGuid: 100UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: true,
                currentIsBoss: false,
                focusChangedUtcMs: t,
                nowUtcMs: t + 5_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: false,
                currentIsEnemyHealer: true));

            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 200UL,
                candidateFocusGuid: 201UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: t,
                nowUtcMs: t + 30_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: true,
                currentIsEnemyHealer: true));

            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 200UL,
                candidateFocusGuid: 201UL,
                currentFocusActiveInCombat: false,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: t,
                nowUtcMs: t + 30_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: true,
                currentIsEnemyHealer: true));

            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 200UL,
                candidateFocusGuid: 300UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: true,
                currentIsBoss: false,
                focusChangedUtcMs: t,
                nowUtcMs: t + 5_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: false,
                currentIsEnemyHealer: false));

            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 400UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: true,
                focusChangedUtcMs: t,
                nowUtcMs: t + 10_000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false,
                candidateIsEnemyHealer: false,
                currentIsEnemyHealer: false));
        }

        [Fact]
        public void ShouldSuppressUnsafeTankStopForRejoinOrMelee_AllowsSafeRetreatToHealerOrCloseMelee()
        {
            var idle = new[] { new WoWPoint(450f, 175f, -35f) };
            var tankFar = new WoWPoint(460f, 175f, -35f);
            var healer = new WoWPoint(425f, 178f, -35f);
            var towardHealer = new WoWPoint(440f, 178f, -35f);
            var towardIdle = new WoWPoint(455f, 175f, -35f);
            Assert.False(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                tankFar, towardHealer, true, false, WoWPoint.Zero, 5f, true, healer, idle, 25f));
            Assert.True(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                tankFar, towardHealer, true, false, WoWPoint.Zero, 5f, true, healer, new[] { new WoWPoint(475f, 175f, -35f) }, 25f));
            Assert.False(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                tankFar, towardIdle, true, false, WoWPoint.Zero, 5f, true, healer, new[] { new WoWPoint(456f, 175f, -35f) }, 25f));
            Assert.True(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                new WoWPoint(420f, 178f, -35f),
                new WoWPoint(424f, 178f, -35f),
                true,
                true,
                new WoWPoint(426f, 178f, -35f),
                5f,
                true,
                new WoWPoint(418f, 178f, -35f),
                new[] { new WoWPoint(460f, 178f, -35f) },
                18f));
            var midIdle = new[] { new WoWPoint(130f, 100f, 10f) };
            Assert.False(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                new WoWPoint(100f, 100f, 10f),
                new WoWPoint(160f, 100f, 10f),
                true,
                false,
                WoWPoint.Zero,
                5f,
                true,
                new WoWPoint(160f, 100f, 10f),
                midIdle,
                25f));
            Assert.True(SquadTankBridge.ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                new WoWPoint(100f, 100f, 10f),
                new WoWPoint(160f, 100f, 10f),
                true,
                false,
                WoWPoint.Zero,
                5f,
                true,
                new WoWPoint(160f, 100f, 10f),
                midIdle,
                25f,
                new[] { new WoWPoint(130f, 160f, 10f), new WoWPoint(160f, 100f, 10f) }));
        }

        [Fact]
        public void VerticalDrop_RejectsSteepChasmWhileAllowingGentleRamps()
        {
            var start = new WoWPoint(632f, -71f, -12.6f);
            Assert.False(SquadTankBridge.HasUnsafeVerticalDrop(start, new[] { new WoWPoint(635f, -50f, -16.6f), new WoWPoint(635f, -20f, -22.0f) }));
            Assert.True(SquadTankBridge.HasUnsafeVerticalDrop(start, new[] { new WoWPoint(630f, -74f, -21.0f) }));
            Assert.True(SquadTankBridge.HasUnsafeVerticalDrop(start, new[] { new WoWPoint(632f, -75f, -13.0f), new WoWPoint(625f, -89f, -58.0f) }));
            Assert.False(SquadTankBridge.HasUnsafeVerticalDrop(start, Array.Empty<WoWPoint>()));
        }

        [Fact]
        public void PreservedDungeonRoute_ResolvesForwardAndReverseWaypointsAndRejectsDisconnectedEndpoints()
        {
            var route = new List<SquadBreadcrumb>
            {
                new SquadBreadcrumb { MapId = 576U, X = 145f, Y = -10f, Z = -16f },
                new SquadBreadcrumb { MapId = 576U, X = 350f, Y = 50f, Z = -16f },
                new SquadBreadcrumb { MapId = 576U, X = 505f, Y = 88f, Z = -16f },
                new SquadBreadcrumb { MapId = 576U, X = 633f, Y = -2f, Z = -6f },
                new SquadBreadcrumb { MapId = 576U, X = 632f, Y = -72f, Z = -13f }
            };

            WoWPoint? forward = SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                route, new WoWPoint(145f, -10f, -16f), new WoWPoint(632f, -72f, -13f), 576U);
            Assert.NotNull(forward);
            Assert.Equal(350f, forward!.Value.X, 1);

            WoWPoint? reverse = SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                route, new WoWPoint(632f, -72f, -13f), new WoWPoint(145f, -10f, -16f), 576U);
            Assert.NotNull(reverse);
            Assert.Equal(633f, reverse!.Value.X, 1);

            Assert.Null(SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                route, new WoWPoint(145f, -10f, -16f), new WoWPoint(999f, 999f, -13f), 576U));
            Assert.Null(SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                route, new WoWPoint(145f, -10f, -16f), new WoWPoint(632f, -72f, -13f), 608U));
        }

        [Fact]
        public void DungeonEntranceRegroup_TransitionsOutToInToIdleOnlyWhenOutOfCombatAndLfg()
        {
            var blockedWalkIn = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.Idle, 0L, 0L, 50_000L, true, SquadDungeonEntryMode.WalkInPortalFarm,
                false, false, false, false, true, "stuck", false, false, true);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, blockedWalkIn.NextPhase);

            var blockedCombat = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.Idle, 0L, 0L, 50_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, true, false, false, true, "stuck", false, false, true);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, blockedCombat.NextPhase);

            var startOut = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.Idle, 0L, 0L, 50_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, false, false, false, true, "backtrack-blocked-20s", false, false, true);
            Assert.Equal(SquadDungeonRegroupPhase.TeleportingOut, startOut.NextPhase);

            var switchIn = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingOut, 50_000L, 0L, 55_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, false, false, false, false, "backtrack-blocked-20s", true, false, false);
            Assert.Equal(SquadDungeonRegroupPhase.TeleportingIn, switchIn.NextPhase);
            Assert.True(switchIn.ClearRoutes);

            var holdOutIncomplete = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingOut, 50_000L, 0L, 55_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, false, false, true, false, "backtrack-blocked-20s", true, false, false);
            Assert.Equal(SquadDungeonRegroupPhase.TeleportingOut, holdOutIncomplete.NextPhase);

            var holdInIncomplete = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingIn, 55_000L, 0L, 60_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, false, false, true, false, "backtrack-blocked-20s", false, true, true);
            Assert.Equal(SquadDungeonRegroupPhase.TeleportingIn, holdInIncomplete.NextPhase);

            var done = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingIn, 55_000L, 0L, 60_000L, true, SquadDungeonEntryMode.LfgRandomHeroic,
                false, false, false, false, false, "backtrack-blocked-20s", false, true, true);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, done.NextPhase);
            Assert.True(done.SetCooldown);

            var timedOut = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingOut, 50_000L, 0L, 50_000L + SquadCoordinatorService.DungeonRegroupPhaseTimeoutMs,
                true, SquadDungeonEntryMode.LfgRandomHeroic, false, false, false, false, false, "stuck", false, false, true);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, timedOut.NextPhase);
            Assert.True(timedOut.SetCooldown);

            var interruptedByCombat = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingOut, 50_000L, 0L, 52_000L,
                true, SquadDungeonEntryMode.LfgRandomHeroic, false, true, false, false, false, "stuck", false, false, true);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, interruptedByCombat.NextPhase);
            Assert.True(interruptedByCombat.SetCooldown);

            var interruptedByDeath = SquadCoordinatorService.EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase.TeleportingIn, 55_000L, 0L, 57_000L,
                true, SquadDungeonEntryMode.LfgRandomHeroic, false, false, true, false, false, "stuck", false, false, false);
            Assert.Equal(SquadDungeonRegroupPhase.Idle, interruptedByDeath.NextPhase);
            Assert.True(interruptedByDeath.SetCooldown);

            Assert.False(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                "lfgparty", false, false, global::Bots.DungeonBuddy.Enums.CompleteReason.None, false, SquadDungeonRegroupPhase.TeleportingOut));
            Assert.True(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                "lfgparty", false, false, global::Bots.DungeonBuddy.Enums.CompleteReason.None, false, SquadDungeonRegroupPhase.TeleportingIn));
        }

        [Fact]
        public void PriestHealPriority_ShieldsAndRenewsEarlierAboveTwoTankAttackersAndPrefersGreaterHealOverNonCriticalFlash()
        {
            Func<string, bool> always = _ => true;
            Func<string, bool> none = _ => false;

            var crit = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 30.0, true, true, false, 1, 1, false, a => a == "Guardian Spirit", always, always, 80.0, 4);
            Assert.Equal("Flash Heal", crit.SpellName);

            var gs = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 30.0, true, true, false, 1, 1, false, none, always, always, 80.0, 4);
            Assert.Equal("Guardian Spirit", gs.SpellName);

            var pwsHighLoad = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 90.0, true, true, false, 1, 1, false, none, always, always, 80.0, 3);
            Assert.Equal("Power Word: Shield", pwsHighLoad.SpellName);

            var ghOverFlash = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 48.0, true, true, false, 1, 1, true, _ => true, always, always, 80.0, 1);
            Assert.Equal("Greater Heal", ghOverFlash.SpellName);

            var renewHighLoad = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 96.0, true, true, false, 1, 1, true, a => a == "Prayer of Mending", always, always, 80.0, 3);
            Assert.Equal("Renew", renewHighLoad.SpellName);

            var noRenewLowLoad = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 96.0, true, true, false, 1, 1, true, a => a == "Prayer of Mending", always, always, 80.0, 2);
            Assert.Null(noRenewLowLoad.SpellName);
        }

        [Fact]
        public void SkipBoss_RequestConsumesAtomicallyAndBlocksLastOrFinalBoss()
        {
            SquadContext.RequestSkipBoss(26731U);
            Assert.True(SquadContext.TryConsumeSkipBossRequest(out uint consumed));
            Assert.Equal(26731U, consumed);
            Assert.False(SquadContext.TryConsumeSkipBossRequest(out uint second));
            Assert.Equal(0U, second);

            SquadContext.RequestSkipBoss(26763U);
            SquadContext.Reset();
            Assert.False(SquadContext.TryConsumeSkipBossRequest(out uint afterReset));
            Assert.Equal(0U, afterReset);

            var multiple = new uint[] { 26731U, 26763U, 26723U };
            Assert.Equal(26731U, SquadDungeonService.ResolveBossEntryToSkip(26731U, 26731U, multiple, 26723U));
            Assert.Equal(0U, SquadDungeonService.ResolveBossEntryToSkip(26723U, 26723U, multiple, 26723U));
            Assert.Equal(0U, SquadDungeonService.ResolveBossEntryToSkip(26723U, 26723U, new uint[] { 26723U }, 26723U));
            Assert.Equal(0U, SquadDungeonService.ResolveBossEntryToSkip(26763U, 26763U, new uint[] { 26763U }, 0U));
            Assert.Equal(0U, SquadDungeonService.ResolveBossEntryToSkip(99999U, 26731U, multiple, 26723U));
        }

        [Fact]
        public void NonClericHealCaster_DoesNotChurnActiveFocusWithinGraceWindow()
        {
            long t = 50_000L;
            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                100UL, 200UL, true, false, false, false, false, t, t + 2_000L, false, false, false, false,
                candidateIsEnemyHealer: true, currentIsEnemyHealer: false, candidateIsNamedEnemyHealer: false));
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                100UL, 200UL, true, false, false, false, false, t, t + 5_500L, false, false, false, false,
                candidateIsEnemyHealer: true, currentIsEnemyHealer: false, candidateIsNamedEnemyHealer: false));
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                100UL, 200UL, true, false, false, false, false, t, t + 1_000L, false, false, false, false,
                candidateIsEnemyHealer: true, currentIsEnemyHealer: false, candidateIsNamedEnemyHealer: true));
        }

        [Fact]
        public void KeristraszaFlankStandoff_AvoidsFrontalConeAndRespectsSafety()
        {
            var boss = new WoWPoint(285f, -5f, -16.5f);
            var tank = new WoWPoint(281f, -5f, -16.5f);
            Assert.Equal(0f, SquadFormationService.ComputeAngleFromTankAxisDegrees(new WoWPoint(261f, -5f, -16.5f), boss, tank), 1);
            Assert.Equal(90f, SquadFormationService.ComputeAngleFromTankAxisDegrees(new WoWPoint(285f, 15f, -16.5f), boss, tank), 1);

            WoWPoint slot0 = SquadFormationService.ComputeSideFlankStandoffPosition(boss, tank, 0f, 18f, 0, 3);
            WoWPoint slot1 = SquadFormationService.ComputeSideFlankStandoffPosition(boss, tank, 0f, 18f, 1, 3);
            Assert.True(SquadFormationService.ComputeAngleFromTankAxisDegrees(slot0, boss, tank) > 45f);
            Assert.True(SquadFormationService.ComputeAngleFromTankAxisDegrees(slot1, boss, tank) > 45f);
            Assert.True(slot0.Distance(boss) >= 15.5f && slot0.Distance(boss) <= 24.5f);
            Assert.True(slot0.Distance(slot1) > 10f);

            WoWPoint blocked = SquadFormationService.ComputeSideFlankStandoffPosition(boss, tank, 0f, 18f, 0, 3, isPointSafe: _ => false);
            Assert.Equal(WoWPoint.Zero, blocked);

            WoWPoint tankOnBoss = SquadFormationService.ComputeSideFlankStandoffPosition(boss, boss, 0f, 18f, 0, 3);
            Assert.NotEqual(WoWPoint.Zero, tankOnBoss);
            Assert.True(tankOnBoss.Distance(boss) >= 15.5f && tankOnBoss.Distance(boss) <= 24.5f);

            WoWPoint rerouted = SquadFormationService.ComputeSideFlankStandoffPosition(
                boss, tank, 0f, 18f, 0, 3, isRouteSafe: pt => pt.Distance(slot0) > 1f);
            Assert.NotEqual(WoWPoint.Zero, rerouted);
            Assert.True(rerouted.Distance(slot0) > 1f);
            Assert.True(SquadFormationService.ComputeAngleFromTankAxisDegrees(rerouted, boss, tank) > 45f);

            Assert.True(PartyGrindBot.IsFrontalBreathBoss(true, SquadTankBridge.NexusMapId, PartyGrindBot.KeristraszaEntry));
            Assert.False(PartyGrindBot.IsFrontalBreathBoss(true, SquadTankBridge.NexusMapId, 26731U));
            Assert.False(PartyGrindBot.IsFrontalBreathBoss(false, SquadTankBridge.NexusMapId, PartyGrindBot.KeristraszaEntry));
        }

        [Fact]
        public void PriestHealPriority_Round5_KeepsRenewAboveGreaterHealUsesSerendipityAndStrengthensTankPws()
        {
            Func<string, bool> always = _ => true;

            var renewBeforeGh = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 60.0, true, true, false, 1, 1, true, a => a == "Prayer of Mending", always, always, 80.0, 1, 0);
            Assert.Equal("Renew", renewBeforeGh.SpellName);

            var pwsAt82 = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 82.0, true, true, false, 1, 1, false, _ => false, always, always, 80.0, 1, 0);
            Assert.Equal("Power Word: Shield", pwsAt82.SpellName);

            var gsAt39 = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 39.0, true, true, false, 1, 1, true, a => a == "Renew" || a == "Prayer of Mending", always, always, 80.0, 1, 0);
            Assert.Equal("Guardian Spirit", gsAt39.SpellName);

            var critFlash = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 32.0, true, true, false, 1, 1, true, a => a == "Guardian Spirit" || a == "Prayer of Mending", always, always, 80.0, 1, 0);
            Assert.Equal("Flash Heal", critFlash.SpellName);

            var serendipityPoh = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 72.0, true, true, false, 2, 2, true, a => a == "Renew" || a == "Prayer of Mending", always, always, 80.0, 1, 2);
            Assert.Equal("Prayer of Healing", serendipityPoh.SpellName);

            var serendipityGh = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 83.0, true, true, false, 1, 1, true, a => a == "Renew" || a == "Prayer of Mending", always, always, 80.0, 1, 2);
            Assert.Equal("Greater Heal", serendipityGh.SpellName);

            var noSerendipityAt83 = SquadHealBridge.EvaluateClassHealSpell(
                WoWClass.Priest, 83.0, true, true, false, 1, 1, true, a => a == "Renew" || a == "Prayer of Mending", always, always, 80.0, 1, 0);
            Assert.Null(noSerendipityAt83.SpellName);
        }

        [Fact]
        public void KeristraszaTangentialOrbitStep_ForcesMovementForFlankAndTankWithoutEnteringCone()
        {
            var boss = new WoWPoint(285f, -5f, -16.5f);
            var tank = new WoWPoint(281f, -5f, -16.5f);
            float refFacing = MathF.Atan2(tank.Y - boss.Y, tank.X - boss.X);
            var onFlank = new WoWPoint(285f, 13f, -16.5f);

            WoWPoint cwStep = SquadFormationService.ComputeTangentialOrbitStep(
                onFlank, boss, refFacing, 18f, 7.5f, preferClockwise: true, isTank: false);
            Assert.NotEqual(WoWPoint.Zero, cwStep);
            Assert.True(cwStep.Distance(onFlank) >= 5.0f);
            float cwAngle = SquadFormationService.ComputeAngleFromTankAxisDegrees(cwStep, boss, tank);
            Assert.True(cwAngle >= 54.0f && cwAngle <= 126.0f);

            WoWPoint ccwStep = SquadFormationService.ComputeTangentialOrbitStep(
                onFlank, boss, refFacing, 18f, 7.5f, preferClockwise: false, isTank: false);
            Assert.NotEqual(WoWPoint.Zero, ccwStep);
            Assert.True(ccwStep.Distance(onFlank) >= 5.0f);
            Assert.True(ccwStep.Distance(cwStep) >= 10.0f);

            WoWPoint blockedFallback = SquadFormationService.ComputeTangentialOrbitStep(
                onFlank, boss, refFacing, 18f, 7.5f, preferClockwise: true, isTank: false,
                isRouteSafe: pt => pt.Distance(cwStep) > 1.0f);
            Assert.NotEqual(WoWPoint.Zero, blockedFallback);
            Assert.True(blockedFallback.Distance(onFlank) >= 4.0f);
            Assert.True(blockedFallback.Distance(cwStep) > 1.0f);

            WoWPoint allBlocked = SquadFormationService.ComputeTangentialOrbitStep(
                onFlank, boss, refFacing, 18f, 7.5f, preferClockwise: true, isTank: false,
                isRouteSafe: _ => false);
            Assert.Equal(WoWPoint.Zero, allBlocked);

            WoWPoint tankStep1 = SquadFormationService.ComputeTangentialOrbitStep(
                tank, boss, refFacing, 4.5f, 5.5f, preferClockwise: false, isTank: true);
            Assert.NotEqual(WoWPoint.Zero, tankStep1);
            Assert.True(tankStep1.Distance(tank) >= 2.5f);
            float tankAngle1 = SquadFormationService.ComputeAngleFromTankAxisDegrees(tankStep1, boss, tank);
            Assert.True(tankAngle1 <= 30.0f);

            WoWPoint tankStep2 = SquadFormationService.ComputeTangentialOrbitStep(
                tankStep1, boss, refFacing, 4.5f, 5.5f, preferClockwise: false, isTank: true);
            Assert.NotEqual(WoWPoint.Zero, tankStep2);
            Assert.True(tankStep2.Distance(tankStep1) >= 4.0f);
            float tankAngle2 = SquadFormationService.ComputeAngleFromTankAxisDegrees(tankStep2, boss, tank);
            Assert.True(tankAngle2 <= 30.0f);

            var farOut = new WoWPoint(boss.X - 31.0f, boss.Y + 8.8f, boss.Z);
            WoWPoint farStep = SquadFormationService.ComputeTangentialOrbitStep(
                farOut, boss, refFacing, 23f, 7.5f, preferClockwise: false, isTank: false);
            Assert.NotEqual(WoWPoint.Zero, farStep);
            Assert.True(farStep.Distance(farOut) >= 4.0f && farStep.Distance(farOut) <= 12.1f);

            var coneGuardStart = new WoWPoint(boss.X + 18.354f, boss.Y + 26.213f, boss.Z);
            WoWPoint coneGuarded = SquadFormationService.ComputeTangentialOrbitStep(
                coneGuardStart, boss, 0f, 23f, 7.5f, preferClockwise: false, isTank: false,
                isRouteSafe: pt => pt.Y - boss.Y < 16f);
            Assert.Equal(WoWPoint.Zero, coneGuarded);
        }

        [Fact]
        public void ShouldAttemptColdDodge_RespectsImmobilizeAndJumpGraceWindow()
        {
            Assert.False(SquadFormationService.ShouldAttemptColdDodge(5, isImmobilized: true, jumpGraceElapsedMs: 5000L, jumpGraceActive: true));
            Assert.False(SquadFormationService.ShouldAttemptColdDodge(3, isImmobilized: true, jumpGraceElapsedMs: 0L, jumpGraceActive: false));
            Assert.False(SquadFormationService.ShouldAttemptColdDodge(2, isImmobilized: false, jumpGraceElapsedMs: 2000L, jumpGraceActive: true));
            Assert.False(SquadFormationService.ShouldAttemptColdDodge(3, isImmobilized: false, jumpGraceElapsedMs: 600L, jumpGraceActive: true));
            Assert.True(SquadFormationService.ShouldAttemptColdDodge(3, isImmobilized: false, jumpGraceElapsedMs: 1000L, jumpGraceActive: true));
            Assert.True(SquadFormationService.ShouldAttemptColdDodge(4, isImmobilized: false, jumpGraceElapsedMs: 0L, jumpGraceActive: true));
            Assert.True(SquadFormationService.ShouldAttemptColdDodge(4, isImmobilized: false, jumpGraceElapsedMs: 0L, jumpGraceActive: false));
            Assert.False(SquadDungeonService.ShouldRunTargetEncounterFallback(ranEncounterHandlersScript: true));
            Assert.True(SquadDungeonService.ShouldRunTargetEncounterFallback(ranEncounterHandlersScript: false));
        }
    }
}
