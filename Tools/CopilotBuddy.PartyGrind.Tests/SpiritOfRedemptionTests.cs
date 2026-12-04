using System;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SpiritOfRedemptionTests
    {
        [Theory]
        [InlineData(WoWClass.Priest, ShapeshiftForm.SpiritOfRedemption, false, true)]
        [InlineData(WoWClass.Priest, ShapeshiftForm.Normal, true, true)]
        [InlineData(WoWClass.Priest, ShapeshiftForm.Normal, false, false)]
        [InlineData(WoWClass.Priest, ShapeshiftForm.SpiritOfRedemption, true, true)]
        [InlineData(WoWClass.Druid, ShapeshiftForm.SpiritOfRedemption, true, false)]
        [InlineData(WoWClass.Druid, ShapeshiftForm.Normal, true, false)]
        public void Spirit_IsDetectedOnlyForThePriestFormOrAura(
            WoWClass playerClass, ShapeshiftForm form, bool aura, bool expected)
        {
            Assert.Equal(expected, PartyGrindBot.IsSpiritOfRedemption(playerClass, form, aura));
        }

        [Theory]
        [InlineData(false, false, true, false, true, false)]
        [InlineData(true, false, true, false, true, false)]
        [InlineData(false, true, true, false, true, false)]
        [InlineData(false, false, false, false, false, false)]
        [InlineData(true, false, false, false, true, false)]
        [InlineData(false, true, false, false, false, true)]
        [InlineData(true, true, false, false, false, true)]
        [InlineData(true, false, true, true, false, false)]
        [InlineData(false, true, false, true, false, false)]
        public void Spirit_ReportsDeadUntilTheFormEndsWithoutMisreportingAGhost(
            bool dead, bool ghost, bool spirit, bool transitioning, bool expectedDead, bool expectedGhost)
        {
            var state = PartyGrindBot.GetMemberLifeState(dead, ghost, spirit, transitioning);
            Assert.Equal(expectedDead, state.IsDead);
            Assert.Equal(expectedGhost, state.IsGhost);
        }

        [Theory]
        [InlineData(false, false, false, false, 1000L, 0L, true)]
        [InlineData(true, false, false, false, 1000L, 0L, false)]
        [InlineData(false, true, false, false, 1000L, 0L, false)]
        [InlineData(false, false, true, false, 1000L, 0L, false)]
        [InlineData(false, false, false, true, 1000L, 0L, false)]
        [InlineData(false, false, false, false, 1999L, 1000L, false)]
        [InlineData(false, false, false, false, 2000L, 1000L, true)]
        [InlineData(false, false, false, false, 999L, 1000L, false)]
        public void Spirit_DoesNotInterruptCastsOrSpamHealRequests(
            bool casting, bool channeling, bool moving, bool cooldown, long now, long previous, bool expected)
        {
            Assert.Equal(expected, SquadHealBridge.CanAttemptSpiritHeal(
                casting, channeling, moving, cooldown, now, previous));
        }

        [Theory]
        [InlineData(true, 1, false, false, true)]
        [InlineData(true, 100, false, false, true)]
        [InlineData(true, 0, false, false, false)]
        [InlineData(true, -1, false, false, false)]
        [InlineData(false, 100, false, false, false)]
        [InlineData(true, 100, true, false, false)]
        [InlineData(true, 100, false, true, false)]
        public void Spirit_RechecksLifeImmediatelyBeforeDispatch(
            bool valid, int health, bool ghost, bool spirit, bool expected)
        {
            Assert.Equal(expected, SquadHealBridge.CanDispatchSpiritHeal(valid, health, ghost, spirit));
        }

        [Fact]
        public void Spirit_SelectsAnEligibleAllyAndSkipsUncastableTargets()
        {
            var candidates = new[]
            {
                new SquadHealCandidate { Guid = 1, IsSelf = true, HealthPercent = 1, Distance = 0 },
                new SquadHealCandidate { Guid = 2, HealthPercent = 30, Distance = 40, IsTankLeader = true },
                new SquadHealCandidate { Guid = 3, HealthPercent = 20, Distance = 12 },
                new SquadHealCandidate { Guid = 4, HealthPercent = 5, Distance = 40.1 },
                new SquadHealCandidate { Guid = 5, HealthPercent = 95, Distance = 10 },
                new SquadHealCandidate { Guid = 0, HealthPercent = 1, Distance = 0 }
            };

            var first = SquadHealBridge.SelectSpiritHealTarget(candidates, _ => true);
            Assert.NotNull(first);
            Assert.Equal(2UL, first.Guid);

            var fallback = SquadHealBridge.SelectSpiritHealTarget(candidates, c => c.Guid != 2);
            Assert.NotNull(fallback);
            Assert.Equal(3UL, fallback.Guid);
            Assert.Null(SquadHealBridge.SelectSpiritHealTarget(candidates, _ => false));
        }

        [Fact]
        public void Spirit_DoesNotSelectSelfHealthyOrOutOfRangeTargets()
        {
            var candidates = new[]
            {
                new SquadHealCandidate { Guid = 1, IsSelf = true, HealthPercent = 1, Distance = 0 },
                new SquadHealCandidate { Guid = 2, HealthPercent = 95, Distance = 1 },
                new SquadHealCandidate { Guid = 3, HealthPercent = 1, Distance = 40.01 }
            };
            Assert.Null(SquadHealBridge.SelectSpiritHealTarget(candidates, _ => true));
        }

        [Theory]
        [InlineData(49.9, "Flash Heal", "Flash Heal")]
        [InlineData(50.0, "Greater Heal", "Greater Heal")]
        [InlineData(20.0, "Greater Heal", "Greater Heal")]
        [InlineData(50.0, "Flash Heal", "Flash Heal")]
        [InlineData(20.0, "Heal", "Heal")]
        [InlineData(20.0, "Lesser Heal", "Lesser Heal")]
        [InlineData(20.0, "", null)]
        public void Spirit_OnlySelectsAnAvailableDirectHeal(double health, string available, string? expected)
        {
            Assert.Equal(expected, SquadHealBridge.SelectSpiritHealSpell(
                health, spell => string.Equals(spell, available, StringComparison.Ordinal)));
        }
    }
}
