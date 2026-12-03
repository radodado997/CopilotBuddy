using CopilotBuddy.Bots.PartyGrind.Logic;
using CopilotBuddy.Bots.PartyGrind;
using Styx.WoWInternals;
using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class DungeonPetGuardTests
    {
        [Theory]
        [InlineData(true, true, true, 12f, true, true)]
        [InlineData(false, true, true, 10f, true, false)]
        [InlineData(true, false, true, 10f, true, false)]
        [InlineData(true, true, false, 10f, true, false)]
        [InlineData(true, true, true, 12.1f, true, false)]
        [InlineData(true, true, true, 10f, false, false)]
        public void PetRequiresEngagedTargetAtTankAndSafePath(bool valid, bool engaged, bool tankKnown, float distance, bool safePath, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsSafeTarget(valid, engaged, tankKnown, distance, safePath));
        }

        [Theory]
        [InlineData(true, 0L, 10000L, true)]
        [InlineData(false, 0L, 10000L, false)]
        [InlineData(false, 5000L, 10000L, true)]
        [InlineData(false, 4999L, 10000L, false)]
        [InlineData(false, 10001L, 10000L, false)]
        public void PetRequiresFreshLeaderState(bool coordinator, long lastSync, long now, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsLeaderStateFresh(coordinator, lastSync, now));
        }

        [Theory]
        [InlineData(true, false, true, true, true, true)]
        [InlineData(false, false, true, true, true, false)]
        [InlineData(true, true, true, true, true, false)]
        [InlineData(true, false, false, true, true, false)]
        [InlineData(true, false, true, false, true, false)]
        [InlineData(true, false, true, true, false, false)]
        public void MissingPetCanPrepareOnlyDuringIdleDungeonPull(bool dungeon, bool hasPet, bool petClass, bool ready, bool idle, bool expected)
        {
            Assert.Equal(expected, PartyGrindBot.CanPrepareMissingPetDuringPull(dungeon, hasPet, petClass, ready, idle));
        }

        [Theory]
        [InlineData("1", true)]
        [InlineData("0", false)]
        [InlineData("unknown", null)]
        [InlineData(null, null)]
        public void PassiveStatusRequiresNumericLuaResult(string? raw, bool? expected)
        {
            Assert.Equal(expected, SquadPetGuard.DecodePassiveState(raw));
        }

        [Fact]
        public void PetBarActionsUseTokensInsteadOfTreatingAutocastFlagAsSpellId()
        {
            var attack = WoWPetSpell.FromPetBar("PET_ACTION_ATTACK", 0, 2);
            Assert.Equal(WoWPetSpell.PetSpellType.Action, attack.SpellType);
            Assert.Equal(WoWPetSpell.PetAction.Attack, attack.Action);
            Assert.Equal(2, attack.ActionBarIndex);
            var passive = WoWPetSpell.FromPetBar("PET_MODE_PASSIVE", 0, 7);
            Assert.Equal(WoWPetSpell.PetSpellType.Stance, passive.SpellType);
            Assert.Equal(WoWPetSpell.PetStance.Passive, passive.Stance);
            Assert.Equal(WoWPetSpell.PetSpellType.Unknown, WoWPetSpell.FromPetBar("", 0, 0).SpellType);
            Assert.Equal(WoWPetSpell.PetSpellType.Unknown, WoWPetSpell.FromPetBar("unrecognized", 42, 0).SpellType);
        }

        [Theory]
        [InlineData(10UL, 10UL, 10UL, true)]
        [InlineData(0UL, 0UL, 0UL, false)]
        [InlineData(10UL, 11UL, 10UL, false)]
        [InlineData(10UL, 10UL, 11UL, false)]
        [InlineData(10UL, 10UL, 0UL, false)]
        public void PetAttackRequiresMatchingRequestedMemoryAndLuaTargets(ulong requested, ulong current, ulong lua, bool expected)
        {
            Assert.Equal(expected, WoWPetControl.IsVerifiedPetTarget(requested, current, lua));
        }

        [Theory]
        [InlineData(true, true, true, 12f, 30f, false, true)]
        [InlineData(false, true, true, 5f, 2f, false, false)]
        [InlineData(true, false, true, 5f, 2f, false, false)]
        [InlineData(true, true, false, 5f, 2f, false, false)]
        [InlineData(true, true, true, 12.1f, 2f, false, false)]
        [InlineData(true, true, true, 5f, 30.1f, false, false)]
        [InlineData(true, true, true, 5f, 2f, true, false)]
        public void TemporarySummonsRequireEngagedTargetNearTankAndNoIdleHostiles(
            bool valid, bool engaged, bool tankKnown, float tankDistance, float spawnDistance, bool idleNearby, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsSafeTemporarySummon(valid, engaged, tankKnown, tankDistance, spawnDistance, idleNearby));
        }

        [Theory]
        [InlineData(1000L, 0U, 1000L)]
        [InlineData(1000L, 2500U, 3500L)]
        [InlineData(1000L, 20000U, 9500L)]
        public void PullHoldStartsAtExpectedCastEnd(long start, uint castTime, long expected)
        {
            Assert.Equal(expected, SquadTankBridge.ExpectedPullCastEnd(start, castTime));
        }
    }
}
