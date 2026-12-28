using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.Logic.Pathing;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class RitualAndCombatFixTests
    {
        [Fact]
        public void ShouldPreferRitualOfRefreshment_RequiresSettingsLevelSpellPowderAndOtherNeeders()
        {
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: false, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true, otherNeedingMemberCount: 3));
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 69, hasRitualSpell: true, hasArcanePowder: true, otherNeedingMemberCount: 3));
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: false, hasArcanePowder: true, otherNeedingMemberCount: 3));
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: false, otherNeedingMemberCount: 3));
            Assert.False(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true, otherNeedingMemberCount: 0));
            Assert.True(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 70, hasRitualSpell: true, hasArcanePowder: true, otherNeedingMemberCount: 1));
            Assert.True(SquadProvisioningService.ShouldPreferRitualOfRefreshment(
                useRitualTablesWhenAvailable: true, mageLevel: 80, hasRitualSpell: true, hasArcanePowder: true, otherNeedingMemberCount: 4));
        }

        [Fact]
        public void ShouldTakeFromRefreshmentTable_Targets41To60Biscuits()
        {
            Assert.Equal(41, SquadProvisioningService.RitualTableTargetMinCount);
            Assert.True(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 0, drinkCount: 0, usesMana: true, freeBagSlots: 5));
            Assert.True(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 20, drinkCount: 20, usesMana: true, freeBagSlots: 5));
            Assert.True(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 40, drinkCount: 40, usesMana: true, freeBagSlots: 5));
            Assert.False(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 41, drinkCount: 41, usesMana: true, freeBagSlots: 5));
            Assert.False(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 60, drinkCount: 60, usesMana: false, freeBagSlots: 5));
            Assert.True(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 50, drinkCount: 20, usesMana: true, freeBagSlots: 5));
            Assert.False(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 50, drinkCount: 20, usesMana: false, freeBagSlots: 5));
            Assert.False(SquadProvisioningService.ShouldTakeFromRefreshmentTable(foodCount: 0, drinkCount: 0, usesMana: true, freeBagSlots: 1));
        }

        [Fact]
        public void IsRefreshmentTableObjectEntry_RecognizesRank1AndRank2Tables()
        {
            Assert.True(SquadProvisioningService.IsRefreshmentTableObjectEntry(186812U));
            Assert.True(SquadProvisioningService.IsRefreshmentTableObjectEntry(193061U));
            Assert.False(SquadProvisioningService.IsRefreshmentTableObjectEntry(181621U));
            Assert.False(SquadProvisioningService.IsRefreshmentTableObjectEntry(0U));

            Assert.True(SquadProvisioningService.CanMemberUseRefreshmentTable(186812U, 70));
            Assert.False(SquadProvisioningService.CanMemberUseRefreshmentTable(186812U, 64));
            Assert.True(SquadProvisioningService.CanMemberUseRefreshmentTable(193061U, 80));
            Assert.False(SquadProvisioningService.CanMemberUseRefreshmentTable(193061U, 79));
            Assert.False(SquadProvisioningService.CanMemberUseRefreshmentTable(193061U, 70));
            Assert.False(SquadProvisioningService.CanMemberUseRefreshmentTable(181621U, 80));
        }

        [Fact]
        public void ResolveTankCombatMoveGuard_UsesMeleeClearanceAndSkipsEngagedTarget()
        {
            Assert.Equal(SquadTankBridge.TankChaseClearance, SquadTankBridge.GetTankMoveClearance("combat"));
            Assert.Equal(SquadTankBridge.TankCombatMeleeClearance, SquadTankBridge.GetTankMoveClearance("combat-melee"));
            Assert.Equal(18f, SquadTankBridge.TankCombatMeleeClearance);

            var engaged = SquadTankBridge.ResolveTankCombatMoveGuard(
                destination: new WoWPoint(10f, 0f, 0f),
                currentTargetGuid: 1001UL,
                currentTargetLocation: new WoWPoint(12f, 0f, 0f),
                currentTargetMeleeReach: 5f,
                currentTargetIsValidEngaged: true,
                focusGuid: 1002UL,
                inCombat: true);
            Assert.Equal("combat-melee", engaged.Source);
            Assert.Equal(1001UL, engaged.ExcludedGuid);
            Assert.Equal(1002UL, engaged.SecondaryExcludedGuid);

            var idlePull = SquadTankBridge.ResolveTankCombatMoveGuard(
                destination: new WoWPoint(30f, 0f, 0f),
                currentTargetGuid: 1001UL,
                currentTargetLocation: new WoWPoint(12f, 0f, 0f),
                currentTargetMeleeReach: 5f,
                currentTargetIsValidEngaged: false,
                focusGuid: 1002UL,
                inCombat: false);
            Assert.Equal("combat", idlePull.Source);
            Assert.Equal(0UL, idlePull.ExcludedGuid);
            Assert.Equal(0UL, idlePull.SecondaryExcludedGuid);
        }
    }
}
