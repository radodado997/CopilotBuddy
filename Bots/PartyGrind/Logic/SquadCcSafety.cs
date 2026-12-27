using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.Patchables;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    public static class SquadCcSafety
    {
        internal const uint HallsOfLightningMapId = 602U;
        internal const uint SlagEntry = 28585U;

        private static readonly Dictionary<(int SpellId, ulong CcGuid), long> LastSuppressedAoeLogTimes = new();

        internal static bool IsExcludedFromCrowdControl(uint mapId, uint entry) =>
            mapId == HallsOfLightningMapId && entry == SlagEntry;

        public static bool IsExcludedFromCrowdControlUnit(WoWUnit? unit)
        {
            if (unit == null)
                return false;
            var me = StyxWoW.Me;
            return me != null && IsExcludedFromCrowdControl(me.MapId, unit.Entry);
        }

        private static bool ShouldLogSuppressedAoe(int spellId, ulong ccGuid)
        {
            long now = Environment.TickCount64;
            var key = (spellId, ccGuid);
            if (LastSuppressedAoeLogTimes.TryGetValue(key, out long last) && now - last < 2000L)
                return false;
            if (LastSuppressedAoeLogTimes.Count > 256)
                LastSuppressedAoeLogTimes.Clear();
            LastSuppressedAoeLogTimes[key] = now;
            return true;
        }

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
            if (spellId <= 0)
                return false;

            var me = StyxWoW.Me;
            if (me == null)
                return false;
            if (targetGuid != 0UL &&
                SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid)))
                return true;
            if (!SquadContext.IsActive || !IsPullActive(me))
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
                    if (ShouldLogSuppressedAoe(spell.Id, unit.Guid))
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
                    if (ShouldLogSuppressedAoe(spell.Id, unit.Guid))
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
            var target = me?.Pet?.CurrentTarget ?? me?.CurrentTarget;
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
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter && unit.ControllingPlayer == null &&
            (unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
             unit.Guid == SquadContext.ActivePullCommitGuid);

        internal static bool IsAoeBreakableCrowdControlState(
            bool isPolymorphed,
            bool isIncapacitated,
            bool isSapped,
            bool isShackled,
            bool isAsleep,
            bool isCharmed,
            bool isHorrified,
            bool isFleeing,
            bool isTurned,
            bool isHexed,
            bool isFreezingTrap = false) =>
            isPolymorphed ||
            isIncapacitated ||
            isSapped ||
            isShackled ||
            isAsleep ||
            isCharmed ||
            isHorrified ||
            isFleeing ||
            isTurned ||
            isHexed ||
            isFreezingTrap;

        public static bool HasDamageBreakableCrowdControl(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid)
                return false;

            return IsAoeBreakableCrowdControlState(
                unit.HasAuraWithMechanic(WoWSpellMechanic.Polymorphed),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Incapacitated),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Sapped),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Shackled),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Asleep),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Charmed),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Horrified),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Fleeing),
                unit.HasAuraWithMechanic(WoWSpellMechanic.Turned),
                unit.HasAura("Hex"),
                unit.HasAura("Freezing Trap") ||
                unit.HasAura("Freezing Trap Effect") ||
                unit.HasAura("Freezing Arrow") ||
                unit.HasAura("Freezing Arrow Effect"));
        }

        public static bool IsCrowdControlDisqualifyingTarget(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid || SquadTankBridge.IsExcludedNexusFrayerUnit(unit))
                return false;

            return HasDamageBreakableCrowdControl(unit) ||
                   unit.HasAuraWithMechanic(WoWSpellMechanic.Banished) ||
                   unit.HasAura("Banish") ||
                   unit.HasAura("Cyclone") ||
                   SquadTankBridge.IsUnitTemporarilyUnattackable(unit);
        }

        private static bool IsHostileCcTarget(WoWUnit? unit) =>
            unit != null && unit.IsValid && !unit.Dead &&
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            (HasDamageBreakableCrowdControl(unit) ||
             SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(unit.Guid, aoeBreakableOnly: true) ||
             SquadCombatCrowdControl.IsTargetReservedForCombatCc(unit.Guid, aoeBreakableOnly: true)) &&
            unit.Attackable &&
            !unit.IsFriendly && !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            unit.ControllingPlayer == null;

        internal static bool IsPullActiveState(
            ulong activePullCommitGuid,
            bool meInCombat,
            ulong localPrePullCcTargetGuid,
            SquadLeaderState? leader)
        {
            if (activePullCommitGuid != 0 || (meInCombat && localPrePullCcTargetGuid == 0))
                return true;

            return leader?.Members?.Any(member =>
                member.IsConnected && !member.IsDead && !member.IsGhost &&
                SquadPrePullCrowdControl.CountsAsActiveCombat(member.IsInCombat, member.PrePullCcTargetGuid)) == true;
        }

        private static bool IsPullActive(LocalPlayer me) =>
            IsPullActiveState(
                SquadContext.ActivePullCommitGuid,
                me.Combat,
                SquadPrePullCrowdControl.GetLocalControlledTargetGuid(),
                SquadContext.GetLeaderStateSnapshot());

        internal static bool CanEffectTriggerChildSpell(WoWSpellEffectType effectType, WoWApplyAuraType auraType)
        {
            if (auraType is WoWApplyAuraType.PeriodicTriggerSpell or WoWApplyAuraType.PeriodicTriggerSpellWithValue)
                return true;

            return effectType is WoWSpellEffectType.TriggerMissile
                or WoWSpellEffectType.TriggerSpell
                or WoWSpellEffectType.TriggerSpell2
                or WoWSpellEffectType.TriggerSpellWithValue
                or WoWSpellEffectType.PersistentAreaAura
                or WoWSpellEffectType.ApplyAreaAuraEnemy;
        }

        internal static bool IsDirectOffensiveSpellEffect(WoWSpellEffectType effectType, WoWApplyAuraType auraType)
        {
            if (auraType is WoWApplyAuraType.PeriodicDamage or WoWApplyAuraType.PeriodicDamagePercent)
                return true;

            return effectType is WoWSpellEffectType.SchoolDamage
                or WoWSpellEffectType.EnvironmentalDamage
                or WoWSpellEffectType.PowerDrain
                or WoWSpellEffectType.HealthLeech
                or WoWSpellEffectType.WeaponDamageNoschool
                or WoWSpellEffectType.WeaponPercentDamage
                or WoWSpellEffectType.WeaponDamage
                or WoWSpellEffectType.PowerBurn
                or WoWSpellEffectType.Attack
                or WoWSpellEffectType.WmoDamage;
        }

        private static bool TryGetOffensiveAoeRadius(WoWSpell spell, out float radius)
        {
            return TryGetOffensiveAoeRadius(
                spell.Id,
                spell.SpellEffects,
                id => WoWSpell.FromId(id)?.SpellEffects,
                GetRadius,
                out radius);
        }

        internal static bool TryGetOffensiveAoeRadius(
            int spellId,
            IReadOnlyList<SpellEffect?>? effects,
            Func<int, IReadOnlyList<SpellEffect?>?> resolveTriggeredEffects,
            Func<uint, float> resolveRadius,
            out float radius)
        {
            radius = 0f;
            InspectSpellEffectsForOffensiveAoe(
                spellId,
                effects,
                resolveTriggeredEffects,
                resolveRadius,
                0,
                new HashSet<int>(),
                ref radius,
                out bool hasOffensiveEffect);
            return hasOffensiveEffect && radius > 0f;
        }

        private static void InspectSpellEffectsForOffensiveAoe(
            int spellId,
            IReadOnlyList<SpellEffect?>? effects,
            Func<int, IReadOnlyList<SpellEffect?>?> resolveTriggeredEffects,
            Func<uint, float> resolveRadius,
            int depth,
            HashSet<int> visitedSpellIds,
            ref float radius,
            out bool hasOffensiveEffect)
        {
            hasOffensiveEffect = false;
            if (effects == null || depth > 2 || (spellId > 0 && !visitedSpellIds.Add(spellId)))
                return;

            try
            {
                foreach (var effect in effects)
                {
                    if (effect == null)
                        continue;

                    bool directOffensive = IsDirectOffensiveSpellEffect(effect.EffectType, effect.AuraType);
                    bool triggeredOffensive = false;
                    if (depth < 2 &&
                        effect.TriggerSpell != 0 &&
                        CanEffectTriggerChildSpell(effect.EffectType, effect.AuraType))
                    {
                        var triggeredEffects = resolveTriggeredEffects((int)effect.TriggerSpell);
                        if (triggeredEffects != null)
                        {
                            InspectSpellEffectsForOffensiveAoe(
                                (int)effect.TriggerSpell,
                                triggeredEffects,
                                resolveTriggeredEffects,
                                resolveRadius,
                                depth + 1,
                                visitedSpellIds,
                                ref radius,
                                out triggeredOffensive);
                        }
                    }

                    if (!directOffensive && !triggeredOffensive)
                        continue;

                    hasOffensiveEffect = true;
                    AccumulateEffectRadius(effect, resolveRadius, ref radius);
                }
            }
            finally
            {
                if (spellId > 0)
                    visitedSpellIds.Remove(spellId);
            }
        }

        private static void AccumulateEffectRadius(SpellEffect effect, Func<uint, float> resolveRadius, ref float radius)
        {
            if (effect.RadiusIndex != 0)
            {
                float effectRadius = resolveRadius(effect.RadiusIndex);
                if (effectRadius > 0f)
                    radius = Math.Max(radius, effectRadius);
            }

            if (effect.ChainTarget > 1)
                radius = Math.Max(radius, 10f);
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
