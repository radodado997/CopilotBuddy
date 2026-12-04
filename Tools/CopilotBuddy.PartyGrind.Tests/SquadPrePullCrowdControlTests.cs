using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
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
        [InlineData(false, 0UL, false)]
        [InlineData(true, 0UL, true)]
        [InlineData(true, 123UL, false)]
        public void ControlledPullSetupCombatDoesNotStartTheMainPull(bool isInCombat, ulong ccTargetGuid, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.CountsAsActiveCombat(isInCombat, ccTargetGuid));
        }

        [Theory]
        [InlineData(1000L, 3499L, false)]
        [InlineData(1000L, 3500L, true)]
        [InlineData(1000L, 900L, false)]
        [InlineData(0L, 10000L, false)]
        public void PrePullMarkerBarrierHasBoundedFallback(long started, long now, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.HasPrePullBarrierExpired(started, now));
        }
    }
}
