using System;
using System.Linq;
using Styx;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.Patchables;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    public static class SquadCcSafety
    {
        internal static bool IsProtectedAoeHit(bool partyGrindActive, bool currentPullActive,
            bool offensiveAoe, float aoeRadius, float distanceToCc, float ccBoundingRadius,
            bool crowdControlled, bool ccIsInCurrentPull)
        {
            return partyGrindActive && currentPullActive && offensiveAoe && aoeRadius > 0f &&
                distanceToCc <= aoeRadius + Math.Max(0f, ccBoundingRadius) &&
                crowdControlled && ccIsInCurrentPull;
        }

        internal static bool IsCenteredAoeBlocked(bool partyGrindActive, bool currentPullActive,
            bool offensiveAoe, float aoeRadius, bool centerOverlapsPull, float distanceToCc,
            float ccBoundingRadius, bool crowdControlled, bool ccIsInCurrentPull)
        {
            return IsProtectedAoeHit(partyGrindActive, currentPullActive, offensiveAoe, aoeRadius,
                distanceToCc, ccBoundingRadius, crowdControlled,
                ccIsInCurrentPull || (centerOverlapsPull && distanceToCc <= aoeRadius + Math.Max(0f, ccBoundingRadius)));
        }

        public static bool ShouldBlockSpellCast(int spellId, ulong targetGuid)
        {
            if (!SquadContext.IsActive || spellId <= 0)
                return false;

            var me = StyxWoW.Me;
            if (me == null || !IsPullActive(me))
                return false;

            var spell = WoWSpell.FromId(spellId);
            if (spell == null)
                return false;

            if (!TryGetOffensiveAoeRadius(spell, out float radius))
                return false;

            var target = targetGuid != 0
                ? ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid)
                : (!spell.IsSelfOnlySpell ? me.CurrentTarget : null);
            bool selfCentered = target == null || target.IsMe || spell.IsSelfOnlySpell;
            if (!selfCentered && (target == null || !target.IsValid || target.Dead || !IsActivePullUnit(target)))
                return false;

            WoWPoint center = selfCentered ? me.Location : target!.Location;
            bool centerOverlapsPull = (target != null && IsActivePullUnit(target)) ||
                ObjectManager.CachedUnits.Any(unit =>
                    IsActivePullUnit(unit) &&
                    unit.Location.Distance(center) <= radius + Math.Max(0f, unit.BoundingRadius));
            if (!centerOverlapsPull)
                return false;

            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (!IsHostileCcTarget(unit))
                    continue;

                float distanceToCenter = unit.Location.Distance(center);
                if (IsCenteredAoeBlocked(true, true, true, radius, centerOverlapsPull,
                    distanceToCenter, unit.BoundingRadius, true, IsActivePullUnit(unit)))
                {
                    Logging.WriteDebug("[PartyGrind] Suppressed offensive AoE spell {0} ({1}) near active CC target {2}.",
                        spell.Name, spell.Id, unit.Name);
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldBlockGroundSpellCast(string spellName, WoWPoint location)
        {
            var me = StyxWoW.Me;
            if (!SquadContext.IsActive || me == null || location == WoWPoint.Zero || !IsPullActive(me))
                return false;

            var spell = SpellManager.GetSpellByName(spellName);
            if (spell == null || !TryGetOffensiveAoeRadius(spell, out float radius))
                return false;

            bool groundCastOverlapsCurrentPull = ObjectManager.CachedUnits.Any(unit =>
                IsActivePullUnit(unit) &&
                unit.Location.Distance(location) <= radius + Math.Max(0f, unit.BoundingRadius));
            if (!groundCastOverlapsCurrentPull)
                return false;

            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (!IsHostileCcTarget(unit))
                    continue;

                float distance = unit.Location.Distance(location);
                if (IsProtectedAoeHit(true, true, true, radius, distance, unit.BoundingRadius, true,
                    distance <= radius + Math.Max(0f, unit.BoundingRadius)))
                {
                    Logging.WriteDebug("[PartyGrind] Suppressed ground AoE spell {0} near active CC target {1}.",
                        spell.Name, unit.Name);
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldBlockPetAreaAction(string action)
        {
            var me = StyxWoW.Me;
            var target = me?.CurrentTarget;
            if (!SquadContext.IsActive || me == null || target == null || !target.IsValid || target.Dead ||
                !IsPullActive(me))
                return false;

            bool targetIsInPull = IsActivePullUnit(target);
            if (!targetIsInPull)
                return false;

            float radius = string.Equals(action, "Freeze", StringComparison.OrdinalIgnoreCase) ? 8f : 5f;
            return ObjectManager.CachedUnits.Any(unit => IsHostileCcTarget(unit) &&
                unit.Location.Distance(target.Location) <= radius + Math.Max(0f, unit.BoundingRadius));
        }

        private static bool IsActivePullUnit(WoWUnit? unit) =>
            unit != null && unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter && unit.ControllingPlayer == null &&
            (unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
             unit.Guid == SquadContext.ActivePullCommitGuid);

        private static bool IsHostileCcTarget(WoWUnit? unit) =>
            unit != null && unit.IsValid && !unit.Dead &&
            (unit.IsCrowdControlled ||
             SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(unit.Guid) ||
             SquadCombatCrowdControl.IsTargetReservedForCombatCc(unit.Guid)) &&
            unit.Attackable &&
            !unit.IsFriendly && !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            unit.ControllingPlayer == null;

        private static bool IsPullActive(LocalPlayer me)
        {
            if (SquadContext.ActivePullCommitGuid != 0 ||
                (me.Combat &&
                 SquadPrePullCrowdControl.GetLocalControlledTargetGuid() == 0 &&
                 SquadCombatCrowdControl.GetLocalControlledTargetGuid() == 0))
                return true;

            return SquadContext.GetLeaderStateSnapshot()?.Members?.Any(member =>
                member.IsConnected && !member.IsDead && !member.IsGhost &&
                SquadPrePullCrowdControl.CountsAsActiveCombat(member.IsInCombat, member.PrePullCcTargetGuid)) == true;
        }

        private static bool TryGetOffensiveAoeRadius(WoWSpell spell, out float radius)
        {
            bool isOffensiveAoe = false;
            radius = 0f;
            foreach (var effect in spell.SpellEffects)
            {
                if (effect == null || !IsOffensiveEffect(effect))
                    continue;

                if (AccumulateEffectRadius(effect, ref radius))
                    isOffensiveAoe = true;

                if (effect.EffectType is WoWSpellEffectType.TriggerMissile or WoWSpellEffectType.TriggerSpell or
                    WoWSpellEffectType.TriggerSpell2 or WoWSpellEffectType.TriggerSpellWithValue &&
                    effect.TriggerSpell != 0)
                {
                    var triggeredSpell = WoWSpell.FromId((int)effect.TriggerSpell);
                    if (triggeredSpell != null)
                    {
                        foreach (var triggeredEffect in triggeredSpell.SpellEffects)
                        {
                            if (triggeredEffect != null && IsDirectOffensiveEffect(triggeredEffect) &&
                                AccumulateEffectRadius(triggeredEffect, ref radius))
                                isOffensiveAoe = true;
                        }
                    }
                }
            }

            return isOffensiveAoe && radius > 0f;
        }

        private static bool AccumulateEffectRadius(SpellEffect effect, ref float radius)
        {
            bool found = false;
            if (effect.RadiusIndex != 0)
            {
                float effectRadius = GetRadius(effect.RadiusIndex);
                if (effectRadius > 0f)
                {
                    found = true;
                    radius = Math.Max(radius, effectRadius);
                }
            }

            if (effect.ChainTarget > 1)
            {
                found = true;
                radius = Math.Max(radius, 10f);
            }

            return found;
        }

        private static bool IsOffensiveEffect(SpellEffect effect)
        {
            if (effect.AuraType == WoWApplyAuraType.PeriodicDamage ||
                effect.AuraType == WoWApplyAuraType.PeriodicDamagePercent)
                return true;

            switch (effect.EffectType)
            {
                case WoWSpellEffectType.SchoolDamage:
                case WoWSpellEffectType.EnvironmentalDamage:
                case WoWSpellEffectType.PowerDrain:
                case WoWSpellEffectType.HealthLeech:
                case WoWSpellEffectType.WeaponDamageNoschool:
                case WoWSpellEffectType.WeaponPercentDamage:
                case WoWSpellEffectType.WeaponDamage:
                case WoWSpellEffectType.PowerBurn:
                case WoWSpellEffectType.Attack:
                case WoWSpellEffectType.WmoDamage:
                    return true;
                case WoWSpellEffectType.TriggerMissile:
                case WoWSpellEffectType.TriggerSpell:
                case WoWSpellEffectType.TriggerSpell2:
                case WoWSpellEffectType.TriggerSpellWithValue:
                    var triggeredSpell = effect.TriggerSpell == 0
                        ? null
                        : WoWSpell.FromId((int)effect.TriggerSpell);
                    return triggeredSpell != null && triggeredSpell.SpellEffects.Any(triggeredEffect =>
                        triggeredEffect != null && IsDirectOffensiveEffect(triggeredEffect));
                default:
                    return false;
            }
        }

        private static bool IsDirectOffensiveEffect(SpellEffect effect)
        {
            if (effect.AuraType == WoWApplyAuraType.PeriodicDamage ||
                effect.AuraType == WoWApplyAuraType.PeriodicDamagePercent)
                return true;

            switch (effect.EffectType)
            {
                case WoWSpellEffectType.SchoolDamage:
                case WoWSpellEffectType.EnvironmentalDamage:
                case WoWSpellEffectType.PowerDrain:
                case WoWSpellEffectType.HealthLeech:
                case WoWSpellEffectType.WeaponDamageNoschool:
                case WoWSpellEffectType.WeaponPercentDamage:
                case WoWSpellEffectType.WeaponDamage:
                case WoWSpellEffectType.PowerBurn:
                case WoWSpellEffectType.Attack:
                case WoWSpellEffectType.WmoDamage:
                    return true;
                default:
                    return false;
            }
        }

        private static float GetRadius(uint radiusIndex)
        {
            try
            {
                var row = StyxWoW.Db[ClientDb.SpellRadius]?.GetRow(radiusIndex);
                return row?.GetField<float>(1U) ?? 0f;
            }
            catch
            {
                return 0f;
            }
        }
    }
}
