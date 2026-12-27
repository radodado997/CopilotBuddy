using System.Collections.Generic;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadCcSafetyTests
    {
        private static SpellEffect MakeEffect(
            WoWSpellEffectType effectType,
            WoWApplyAuraType auraType = default,
            uint radiusIndex = 0U,
            uint triggerSpell = 0U) =>
            new SpellEffect(effectType, auraType, 0f, 0, 0U, 0U, 0U, radiusIndex, 0U, 0f, 0U, 0U, 0, 0,
                triggerSpell, 0f, default(SpellClassMask));

        [Theory]
        [InlineData(true, true, true, 8f, 7f, 0.5f, true, true, true)]
        [InlineData(false, true, true, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, false, true, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, true, false, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, true, true, 8f, 9f, 0.5f, true, true, false)]
        [InlineData(true, true, true, 8f, 8.5f, 0.5f, true, true, true)]
        [InlineData(true, true, true, 8f, 3f, 0.5f, false, true, false)]
        [InlineData(true, true, true, 8f, 3f, 0.5f, true, false, false)]
        [InlineData(true, true, true, 0f, 0f, 0.5f, true, true, false)]
        public void OnlyBlocksOffensiveAoeThatOverlapsActiveCcInCurrentPull(
            bool partyGrindActive, bool currentPullActive, bool offensiveAoe,
            float aoeRadius, float distanceToCc, float ccBoundingRadius,
            bool crowdControlled, bool ccIsInCurrentPull, bool expected)
        {
            Assert.Equal(expected, SquadCcSafety.IsProtectedAoeHit(partyGrindActive, currentPullActive,
                offensiveAoe, aoeRadius, distanceToCc, ccBoundingRadius, crowdControlled, ccIsInCurrentPull));
        }

        [Theory]
        [InlineData(true, true, true, 8f, true, 7f, 0.5f, true, false, true)]
        [InlineData(true, true, true, 8f, false, 7f, 0.5f, true, false, false)]
        [InlineData(true, true, true, 8f, true, 9f, 0.5f, true, false, false)]
        [InlineData(true, true, true, 8f, false, 7f, 0.5f, true, true, true)]
        public void BlocksSelfCenteredOrZeroTargetAoeWhenCenterOverlapsPullAndCc(
            bool partyGrindActive, bool currentPullActive, bool offensiveAoe, float aoeRadius,
            bool centerOverlapsPull, float distanceToCc, float ccBoundingRadius,
            bool crowdControlled, bool ccIsInCurrentPull, bool expected)
        {
            Assert.Equal(expected, SquadCcSafety.IsCenteredAoeBlocked(partyGrindActive, currentPullActive,
                offensiveAoe, aoeRadius, centerOverlapsPull, distanceToCc, ccBoundingRadius,
                crowdControlled, ccIsInCurrentPull));
        }

        [Fact]
        public void DetectsOffensiveAoeRadiusAcrossChanneledAndPersistentTriggeredSpells()
        {
            var radii = new Dictionary<uint, float> { [1U] = 10f, [2U] = 8f };
            var childSpells = new Dictionary<int, IReadOnlyList<SpellEffect?>?>
            {
                [42231] = new[] { MakeEffect(WoWSpellEffectType.SchoolDamage, radiusIndex: 1U) },
                [42223] = new[] { MakeEffect(WoWSpellEffectType.SchoolDamage, radiusIndex: 0U) },
                [44203] = new[] { MakeEffect(WoWSpellEffectType.Heal, radiusIndex: 1U) },
                [90002] = new[] { MakeEffect(WoWSpellEffectType.TriggerSpell, triggerSpell: 90001U) },
            };
            IReadOnlyList<SpellEffect?>? ResolveChild(int id) => childSpells.TryGetValue(id, out var list) ? list : null;
            float ResolveRadius(uint idx) => radii.TryGetValue(idx, out float r) ? r : 0f;

            var hurricaneEffects = new[]
            {
                MakeEffect(WoWSpellEffectType.ApplyAura, WoWApplyAuraType.PeriodicTriggerSpell, triggerSpell: 42231U)
            };
            Assert.True(SquadCcSafety.TryGetOffensiveAoeRadius(48467, hurricaneEffects, ResolveChild, ResolveRadius, out float hurricaneRadius));
            Assert.Equal(10f, hurricaneRadius);

            var rainOfFireEffects = new[]
            {
                MakeEffect(WoWSpellEffectType.PersistentAreaAura, WoWApplyAuraType.PeriodicTriggerSpell, radiusIndex: 2U, triggerSpell: 42223U)
            };
            Assert.True(SquadCcSafety.TryGetOffensiveAoeRadius(47820, rainOfFireEffects, ResolveChild, ResolveRadius, out float rofRadius));
            Assert.Equal(8f, rofRadius);

            var flareEffects = new[]
            {
                MakeEffect(WoWSpellEffectType.PersistentAreaAura, radiusIndex: 1U, triggerSpell: 0U)
            };
            Assert.False(SquadCcSafety.TryGetOffensiveAoeRadius(1543, flareEffects, ResolveChild, ResolveRadius, out _));

            var tranquilityEffects = new[]
            {
                MakeEffect(WoWSpellEffectType.ApplyAura, WoWApplyAuraType.PeriodicTriggerSpell, triggerSpell: 44203U)
            };
            Assert.False(SquadCcSafety.TryGetOffensiveAoeRadius(48447, tranquilityEffects, ResolveChild, ResolveRadius, out _));

            var cyclicNonOffensiveEffects = new[]
            {
                MakeEffect(WoWSpellEffectType.TriggerSpell, triggerSpell: 90002U)
            };
            Assert.False(SquadCcSafety.TryGetOffensiveAoeRadius(90001, cyclicNonOffensiveEffects, ResolveChild, ResolveRadius, out _));
        }

        [Fact]
        public void PullActiveRemainsTrueDuringLocalCombatEvenWhileCombatCcReservationIsHeld()
        {
            Assert.True(SquadCcSafety.IsPullActiveState(
                activePullCommitGuid: 0UL,
                meInCombat: true,
                localPrePullCcTargetGuid: 0UL,
                leader: null));

            Assert.False(SquadCcSafety.IsPullActiveState(
                activePullCommitGuid: 0UL,
                meInCombat: true,
                localPrePullCcTargetGuid: 555UL,
                leader: null));
        }

        [Fact]
        public void BreakableCcExcludesBanishFrozenStunnedAndSeedPodWhileProtectingSoftCc()
        {
            Assert.False(SquadCcSafety.IsAoeBreakableCrowdControlState(
                isPolymorphed: false,
                isIncapacitated: false,
                isSapped: false,
                isShackled: false,
                isAsleep: false,
                isCharmed: false,
                isHorrified: false,
                isFleeing: false,
                isTurned: false,
                isHexed: false));

            Assert.True(SquadCcSafety.IsAoeBreakableCrowdControlState(
                isPolymorphed: true,
                isIncapacitated: false,
                isSapped: false,
                isShackled: false,
                isAsleep: false,
                isCharmed: false,
                isHorrified: false,
                isFleeing: false,
                isTurned: false,
                isHexed: false));

            Assert.True(SquadCcSafety.IsAoeBreakableCrowdControlState(
                isPolymorphed: false,
                isIncapacitated: false,
                isSapped: false,
                isShackled: false,
                isAsleep: false,
                isCharmed: false,
                isHorrified: false,
                isFleeing: false,
                isTurned: false,
                isHexed: true));

            Assert.True(SquadCcSafety.IsAoeBreakableCrowdControlState(
                isPolymorphed: false,
                isIncapacitated: false,
                isSapped: false,
                isShackled: false,
                isAsleep: false,
                isCharmed: false,
                isHorrified: false,
                isFleeing: false,
                isTurned: false,
                isHexed: false,
                isFreezingTrap: true));

            Assert.False(SquadCombatCrowdControl.DoesDamageBreakCrowdControl("Banish"));
            Assert.True(SquadCombatCrowdControl.DoesDamageBreakCrowdControl("Polymorph"));
        }

        [Fact]
        public void IsExcludedFromCrowdControl_ExcludesHallsOfLightningSlagOnly()
        {
            Assert.True(SquadCcSafety.IsExcludedFromCrowdControl(SquadCcSafety.HallsOfLightningMapId, SquadCcSafety.SlagEntry));
            Assert.False(SquadCcSafety.IsExcludedFromCrowdControl(599U, SquadCcSafety.SlagEntry));
            Assert.False(SquadCcSafety.IsExcludedFromCrowdControl(SquadCcSafety.HallsOfLightningMapId, 28587U));
        }
    }
}
