using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadPrePullCrowdControlTests
    {
        [Theory]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Humanoid, true)]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Beast, true)]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Undead, false)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Beast, true)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Dragon, true)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Humanoid, false)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Demon, true)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Elemental, true)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Beast, false)]
        [InlineData(WoWClass.Paladin, "Repentance", WoWCreatureType.Humanoid, true)]
        [InlineData(WoWClass.Paladin, "Repentance", WoWCreatureType.Demon, false)]
        [InlineData(WoWClass.Priest, "Shackle Undead", WoWCreatureType.Undead, true)]
        [InlineData(WoWClass.Priest, "Shackle Undead", WoWCreatureType.Humanoid, false)]
        [InlineData(WoWClass.Warrior, "Polymorph", WoWCreatureType.Humanoid, false)]
        public void OnlyUsesStableClassAndCreatureTypeCrowdControl(
            WoWClass actorClass, string spellName, WoWCreatureType creatureType, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsCompatibleTarget(actorClass, spellName, creatureType));
        }

        [Theory]
        [InlineData(0f, 0f, 0f, 20f, 0f, 0f, true)]
        [InlineData(0f, 0f, 0f, 10f, 0f, 7f, false)]
        [InlineData(0f, 0f, 0f, 24f, 0f, 5f, true)]
        [InlineData(0f, 0f, 0f, 26f, 0f, 0f, false)]
        public void CcCandidatesMustBeNearbyAndOnTheSameLevel(
            float memberX, float memberY, float memberZ, float unitX, float unitY, float unitZ, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsSameLevelAndNear(
                new WoWPoint(memberX, memberY, memberZ), new WoWPoint(unitX, unitY, unitZ)));
        }

        [Fact]
        public void CcApproachSelectsOnlyTheCurrentPullPackAndStopsAtSpellStandoff()
        {
            Assert.True(SquadPrePullCrowdControl.IsCcTargetInPullPack(
                new WoWPoint(9f, 0f, 0f), new WoWPoint(0f, 0f, 0f)));
            Assert.False(SquadPrePullCrowdControl.IsCcTargetInPullPack(
                new WoWPoint(11f, 0f, 0f), new WoWPoint(0f, 0f, 0f)));
            Assert.True(SquadPrePullCrowdControl.IsCcTargetApproachable(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(60f, 0f, 0f)));
            Assert.False(SquadPrePullCrowdControl.IsCcTargetApproachable(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(61f, 0f, 0f)));

            WoWPoint step = SquadPrePullCrowdControl.GetCcApproachPoint(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(40f, 0f, 0f), "Polymorph");
            Assert.Equal(28f, step.Distance(new WoWPoint(40f, 0f, 0f)), 2);
            Assert.True(step.X > 0f && step.X < 40f);
        }

        [Fact]
        public void SpellRangeAllowsTargetsOutsideTheFormerTwentyFiveYardCutoff()
        {
            var caster = new WoWPoint(0f, 0f, 0f);
            var target = new WoWPoint(26f, 0f, 0f);

            Assert.False(SquadPrePullCrowdControl.IsSameLevelAndNear(caster, target));
            Assert.True(SquadPrePullCrowdControl.IsSameLevelAndNear(caster, target,
                SquadPrePullCrowdControl.GetCcAssignmentRange("Polymorph")));
        }

        [Theory]
        [InlineData("Polymorph", 30f)]
        [InlineData("Hibernate", 30f)]
        [InlineData("Banish", 30f)]
        [InlineData("Shackle Undead", 30f)]
        [InlineData("Repentance", 20f)]
        [InlineData("Fear", 0f)]
        [InlineData("Entangling Roots", 0f)]
        public void CcAssignmentUsesStableSpellRange(string spellName, float expectedRange)
        {
            Assert.Equal(expectedRange, SquadPrePullCrowdControl.GetCcAssignmentRange(spellName));
            Assert.Equal(expectedRange > 0f,
                SquadPrePullCrowdControl.IsSameLevelAndNear(
                    new WoWPoint(0f, 0f, 0f), new WoWPoint(expectedRange > 0f ? expectedRange : 1f, 0f, 0f),
                    SquadPrePullCrowdControl.GetCcAssignmentRange(spellName)));
        }

        [Theory]
        [InlineData(SquadRole.TankLeader, false)]
        [InlineData(SquadRole.DpsMelee, true)]
        [InlineData(SquadRole.DpsRanged, true)]
        [InlineData(SquadRole.Healer, true)]
        [InlineData(SquadRole.HybridOffHeal, true)]
        public void TankDoesNotTakeAnAssignmentAwayFromTheOtherCcCasters(SquadRole role, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.CanActAsPrePullCcCaster(role));
        }

        [Theory]
        [InlineData(false, 0UL, false)]
        [InlineData(true, 0UL, true)]
        [InlineData(true, 123UL, false)]
        public void ControlledPullSetupCombatDoesNotStartTheMainPull(bool isInCombat, ulong ccTargetGuid, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.CountsAsActiveCombat(isInCombat, ccTargetGuid));
        }

        [Theory]
        [InlineData(false, false, false, false, false)]
        [InlineData(true, false, false, false, true)]
        [InlineData(true, false, false, true, false)]
        [InlineData(true, true, false, true, true)]
        [InlineData(true, true, true, true, false)]
        public void ActiveCcIsNotReleasedByBarrierTimeout(
            bool hasAssignments, bool anyControlled, bool allControlled, bool barrierExpired, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.ShouldHoldForPrePullAssignments(
                hasAssignments, anyControlled, allControlled, barrierExpired));
        }

        [Theory]
        [InlineData(1000L, 10999L, false)]
        [InlineData(1000L, 11000L, true)]
        [InlineData(1000L, 900L, false)]
        [InlineData(0L, 10000L, false)]
        public void PrePullMarkerBarrierHasBoundedFallback(long started, long now, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.HasPrePullBarrierExpired(started, now));
        }
    }
}
