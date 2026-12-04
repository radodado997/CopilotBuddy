using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class PostCombatCastTests
    {
        [Theory]
        [InlineData(WoWClass.Priest, "Resurrection", false, true)]
        [InlineData(WoWClass.Priest, "resurrection", false, true)]
        [InlineData(WoWClass.Paladin, "Redemption", false, true)]
        [InlineData(WoWClass.Druid, "Revive", false, true)]
        [InlineData(WoWClass.Shaman, "Ancestral Spirit", false, true)]
        [InlineData(WoWClass.Warlock, "Ritual of Souls", true, false)]
        [InlineData(WoWClass.Mage, "Conjure Water", false, false)]
        [InlineData(WoWClass.Priest, "Flash Heal", false, false)]
        [InlineData(WoWClass.Priest, "Resurrection", true, false)]
        [InlineData(WoWClass.Priest, null, false, false)]
        [InlineData(WoWClass.Priest, "", false, false)]
        [InlineData(WoWClass.Priest, "Redemption", false, false)]
        [InlineData(WoWClass.Warlock, "Resurrection", false, false)]
        public void OnlyTheCorrectNonChanneledResurrectionIsAttributedToRes(
            WoWClass playerClass, string? spellName, bool channeling, bool expected)
        {
            Assert.Equal(expected, SquadHealBridge.IsPostCombatResurrectionCast(playerClass, spellName, channeling));
        }

        [Theory]
        [InlineData(1000L, 1000L, true)]
        [InlineData(1000L, 2999L, true)]
        [InlineData(1000L, 3000L, false)]
        [InlineData(1000L, 50000L, false)]
        [InlineData(1000L, 999L, false)]
        public void PendingResIsAcknowledgedOnlyWithinDispatchWindow(
            long dispatched, long observed, bool expected)
        {
            Assert.Equal(expected, SquadHealBridge.IsPendingResCastTimely(dispatched, observed));
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, true, false, true)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, true, true)]
        [InlineData(true, true, false, false)]
        [InlineData(true, false, true, false)]
        public void CastGuardProtectsOutOfCombatCastsWithoutBlockingCombat(
            bool combat, bool casting, bool channeling, bool expected)
        {
            Assert.Equal(expected, PartyGrindBot.ShouldWaitForOutOfCombatCast(combat, casting, channeling));
        }
    }
}
