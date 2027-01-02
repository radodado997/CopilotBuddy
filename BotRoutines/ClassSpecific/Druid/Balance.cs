using System;
using System.Collections.Generic;
using System.Linq;

using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

using TreeSharp;

namespace Singular.ClassSpecific.Druid
{
    public class Balance
    {
        # region Properties & Fields

        private static DateTime _lastLunarEclipse = DateTime.MinValue;
        private static bool _fishSolarEclipse;

        private static int StarfallRange { get { return TalentManager.HasGlyph("Focus") ? 20 : 40; } }

        private static string BoomkinDpsSpell
        {
            get
            {
                bool targetNatureImmune = StyxWoW.Me.CurrentTarget != null &&
                    StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Nature) &&
                    SpellManager.HasSpell("Starfire");

                if (StyxWoW.Me.HasAura("Eclipse (Solar)"))
                {
                    _fishSolarEclipse = false;
                    return targetNatureImmune ? "Starfire" : "Wrath";
                }

                if (StyxWoW.Me.HasAura("Eclipse (Lunar)"))
                {
                    _lastLunarEclipse = DateTime.UtcNow;
                    _fishSolarEclipse = true;
                    return "Starfire";
                }

                if (targetNatureImmune)
                    return "Starfire";

                if (_fishSolarEclipse)
                {
                    if ((DateTime.UtcNow - _lastLunarEclipse).TotalSeconds > 30)
                        _fishSolarEclipse = false;
                    else if (SpellManager.HasSpell("Starfire"))
                        return "Starfire";
                }

                return "Wrath";
            }
        }

        private static IEnumerable<WoWUnit> GetEngagedUnits()
        {
            return Unit.GetEngagedInstanceUnits();
        }

        private static bool IsStarfallSafe()
        {
            if (StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsBoss())
                return true;

            return !Unit.NearbyUnfriendlyUnits.Any(u =>
                !u.Combat &&
                !u.IsCrowdControlled() &&
                u.Distance <= StarfallRange);
        }

        private static WoWPlayer GetPartyCurseTarget()
        {
            return Unit.NearbyFriendlyPlayers
                .Where(p => (p.IsMe || p.IsInMyPartyOrRaid) && p.IsAlive && !p.Dead && !p.IsGhost &&
                            p.DistanceSqr <= 40 * 40 && p.InLineOfSpellSight &&
                            (Dispelling.GetDispellableTypesOnUnit(p) & DispelCapabilities.Curse) != 0)
                .OrderByDescending(p => Group.Tanks.Contains(p) || Group.Healers.Contains(p))
                .ThenBy(p => p.HealthPercent)
                .FirstOrDefault();
        }

        private static WoWPlayer GetPartyPoisonTarget()
        {
            return Unit.NearbyFriendlyPlayers
                .Where(p => (p.IsMe || p.IsInMyPartyOrRaid) && p.IsAlive && !p.Dead && !p.IsGhost &&
                            p.DistanceSqr <= 40 * 40 && p.InLineOfSpellSight &&
                            !p.HasAura("Abolish Poison") &&
                            (Dispelling.GetDispellableTypesOnUnit(p) & DispelCapabilities.Poison) != 0)
                .OrderByDescending(p => Group.Tanks.Contains(p) || Group.Healers.Contains(p))
                .ThenBy(p => p.HealthPercent)
                .FirstOrDefault();
        }

        private static WoWPlayer GetHealerInnervateTarget()
        {
            int manaThreshold = Math.Max(25, SingularSettings.Instance.Druid.InnervateMana);
            return Group.Healers
                .Where(h =>
                    !h.IsMe &&
                    h.IsAlive &&
                    !h.Dead &&
                    !h.IsGhost &&
                    h.PowerType == WoWPowerType.Mana &&
                    h.DistanceSqr <= 30 * 30 &&
                    h.InLineOfSpellSight &&
                    h.ManaPercent <= manaThreshold &&
                    !h.HasAura("Innervate"))
                .OrderBy(h => h.ManaPercent)
                .FirstOrDefault();
        }

        private static WoWPlayer GetInnervateTarget()
        {
            WoWPlayer healer = GetHealerInnervateTarget();
            if (healer != null)
                return healer;

            if (StyxWoW.Me.ManaPercent <= 25 &&
                !StyxWoW.Me.HasAura("Innervate") &&
                !Group.Healers.Any(h => !h.IsMe && h.IsAlive && !h.Dead && !h.IsGhost && h.PowerType == WoWPowerType.Mana && h.ManaPercent < 50))
            {
                return StyxWoW.Me;
            }

            return null;
        }

        private static bool IsEclipseActive()
        {
            return StyxWoW.Me.HasAura("Eclipse (Solar)") || StyxWoW.Me.HasAura("Eclipse (Lunar)");
        }

        static WoWUnit BestAoeTarget
        {
            get { return Clusters.GetBestUnitForCluster(GetEngagedUnits(), ClusterType.Radius, 8f); }
        }

        #endregion

        #region Normal Rotation

        [Class(WoWClass.Druid)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Spec(TalentSpec.BalanceDruid)]
        [Context(WoWContext.Normal)]
        public static Composite CreateBalanceDruidNormalCombat()
        {
            Common.WantedDruidForm = ShapeshiftForm.Moonkin;
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(
                //Heals, will not heal if in a party or if disabled via setting
                Common.CreateNonRestoHeals(),


                //Innervate
                Spell.Buff("Innervate",
                    ret => GetHealerInnervateTarget(),
                    ret => StyxWoW.Me.Combat),

                Spell.BuffSelf("Moonkin Form"),
                // Matches Singular 4.3.4: CC or low HP — threshold is configurable (default 40%)
                Spell.BuffSelf("Barkskin",
                    ret => StyxWoW.Me.IsCrowdControlled() ||
                           StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Druid.BalanceBarkskinHealth),

                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),

                // Ensure we do /petattack if we have treants up.
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                new Decorator(
                    ret => GetEngagedUnits().Count() >= 3,
                    new PrioritySelector(
                        // WotLK QC: Removed Eclipse (Solar)/(Lunar) gates — in WotLK Eclipse only buffs Wrath damage or Starfire crit,
                        // it does NOT buff Nature/Arcane schools like in Cata. Use cooldowns on CD.
                        Spell.CastOnGround("Force of Nature", 
                            ret => StyxWoW.Me.CurrentTarget != null ? StyxWoW.Me.CurrentTarget.Location : WoWPoint.Zero),
                        Spell.Cast("Starfall", 
                            ret => StyxWoW.Me, 
                            ret => SingularSettings.Instance.Druid.UseStarfall && IsStarfallSafe() &&
                                   GetEngagedUnits().Any(u => u != null && u.Distance <= StarfallRange && !u.IsImmune(WoWSpellSchool.Arcane))),
                
                        Spell.Cast("Moonfire", 
                            ret => GetEngagedUnits().FirstOrDefault(u => !u.HasMyAura("Moonfire") && !u.IsImmune(WoWSpellSchool.Arcane) && u.InLineOfSpellSight)),
                        Spell.Cast("Insect Swarm", 
                            ret => GetEngagedUnits().FirstOrDefault(u => !u.HasMyAura("Insect Swarm") && u.InLineOfSpellSight))
                        )),

                // Refresh MF/SF
                Spell.Cast("Moonfire", 
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Arcane) &&
                           ((StyxWoW.Me.CurrentTarget.HealthPercent > 20 && StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Moonfire", true).TotalSeconds < 2) ||
                            StyxWoW.Me.IsMoving)),

                // Make sure we keep IS up. Clip the last tick. (~2s)
                Spell.Cast("Insect Swarm",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.HealthPercent > 20 &&
                           StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Insect Swarm", true).TotalSeconds < 2),

                // Cast Typhoon if we have it
                Spell.Cast("Typhoon", ret => SingularSettings.Instance.Druid.UseTyphoon && SpellManager.HasSpell("Typhoon")),

                // And then just spam Wrath/Starfire
                Spell.Cast("Wrath", ret => BoomkinDpsSpell == "Wrath"),
                Spell.Cast("Starfire", ret => BoomkinDpsSpell == "Starfire"))),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion

        #region Battleground Rotation

        [Class(WoWClass.Druid)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Spec(TalentSpec.BalanceDruid)]
        [Context(WoWContext.Battlegrounds)]
        public static Composite CreateBalanceDruidPvPCombat()
        {
            Common.WantedDruidForm = ShapeshiftForm.Moonkin;
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(

                //Inervate
                Spell.Buff("Innervate",
                    ret => GetInnervateTarget(),
                    ret => StyxWoW.Me.Combat),

                Spell.BuffSelf("Moonkin Form"),
                Spell.BuffSelf("Barkskin", 
                    ret => StyxWoW.Me.IsCrowdControlled() || StyxWoW.Me.HealthPercent < 40),
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),

                // Ensure we do /petattack if we have treants up.
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                // Spread MF/IS
                Spell.CastOnGround("Force of Nature",
                    ret => StyxWoW.Me.CurrentTarget.Location),
                Spell.Cast("Starfall",
                    ret => StyxWoW.Me,
                    ret => SingularSettings.Instance.Druid.UseStarfall),
                Spell.Buff("Faerie Fire", 
                    ret => StyxWoW.Me.CurrentTarget.Class == WoWClass.Rogue ||
                           StyxWoW.Me.CurrentTarget.Class == WoWClass.Druid),
                // Refresh MF
                Spell.Cast("Moonfire",
                    ret => StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Moonfire", true).TotalSeconds < 3 ||
                            StyxWoW.Me.IsMoving),
                // Make sure we keep IS up. Clip the last tick. (~3s)
                Spell.Cast("Insect Swarm", ret => StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Insect Swarm", true).TotalSeconds < 3),
                // And then just spam Wrath/Starfire
                Spell.Cast("Wrath", ret => BoomkinDpsSpell == "Wrath"),
                Spell.Cast("Starfire", ret => BoomkinDpsSpell == "Starfire"))),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion

        #region Instance Rotation

        [Class(WoWClass.Druid)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Spec(TalentSpec.BalanceDruid)]
        [Context(WoWContext.Instances)]
        public static Composite CreateBalanceDruidInstanceCombat()
        {
            Common.WantedDruidForm = ShapeshiftForm.Moonkin;
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(

                new Throttle(2, Spell.Cast("Remove Curse", ret => GetPartyCurseTarget(),
                    ret => Styx.PartyGrind.SquadContext.IsDungeonModeActive && SpellManager.HasSpell("Remove Curse"))),
                new Throttle(3, Spell.Cast("Abolish Poison", ret => GetPartyPoisonTarget(),
                    ret => Styx.PartyGrind.SquadContext.IsDungeonModeActive && SpellManager.HasSpell("Abolish Poison") && StyxWoW.Me.ManaPercent >= 35)),
                new Throttle(3, Spell.Cast("Cure Poison", ret => GetPartyPoisonTarget(),
                    ret => Styx.PartyGrind.SquadContext.IsDungeonModeActive && !SpellManager.HasSpell("Abolish Poison") && SpellManager.HasSpell("Cure Poison") && StyxWoW.Me.ManaPercent >= 35)),

                //Inervate
                Spell.Buff("Innervate",
                    ret => GetInnervateTarget(),
                    ret => StyxWoW.Me.Combat),

                Spell.BuffSelf("Moonkin Form"),
                Spell.BuffSelf("Barkskin",
                    ret => StyxWoW.Me.IsCrowdControlled() ||
                           StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Druid.BalanceBarkskinHealth),

                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),

                // Ensure we do /petattack if we have treants up.
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                // WotLK QC: Removed Eclipse gates — WotLK Eclipse doesn't buff Starfall/Treant damage schools
                Spell.Cast("Starfall", 
                    ret => StyxWoW.Me, 
                    ret => SingularSettings.Instance.Druid.UseStarfall &&
                           StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.IsBoss()),
                Spell.CastOnGround("Force of Nature", 
                    ret => StyxWoW.Me.CurrentTarget != null ? StyxWoW.Me.CurrentTarget.Location : WoWPoint.Zero, 
                    ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsBoss()),
                Spell.Buff("Faerie Fire",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           SpellManager.HasSpell("Faerie Fire") &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || (StyxWoW.Me.CurrentTarget.Elite && StyxWoW.Me.CurrentTarget.HealthPercent > 60)) &&
                           !StyxWoW.Me.CurrentTarget.HasAura("Faerie Fire") &&
                           !StyxWoW.Me.CurrentTarget.HasAura("Faerie Fire (Feral)")),

                new Decorator(
                    ret => GetEngagedUnits().Count() >= 3,
                    new PrioritySelector(
                        // WotLK QC: Removed Eclipse gates from AoE cooldowns (same root cause as single-target)
                        Spell.CastOnGround("Force of Nature",
                            ret => BestAoeTarget != null ? BestAoeTarget.Location : (StyxWoW.Me.CurrentTarget != null ? StyxWoW.Me.CurrentTarget.Location : WoWPoint.Zero)),
                        Spell.Cast("Starfall",
                            ret => StyxWoW.Me,
                            ret => SingularSettings.Instance.Druid.UseStarfall && IsStarfallSafe()),
                        new Throttle(10, Spell.CastOnGround("Hurricane",
                            ret => BestAoeTarget != null ? BestAoeTarget.Location : WoWPoint.Zero,
                            ret => !StyxWoW.Me.IsMoving &&
                                   StyxWoW.Me.ManaPercent >= 35 &&
                                   StyxWoW.Me.HealthPercent >= 55 &&
                                   !GetEngagedUnits().Any(u =>
                                       u.Distance <= 12f &&
                                       string.Equals(u.CurrentCastingSpell?.Name, "Whirlwind", StringComparison.OrdinalIgnoreCase)) &&
                                   GetEngagedUnits().Count(u => u.HealthPercent > 40 && !u.IsImmune(WoWSpellSchool.Nature)) >= 3 &&
                                   BestAoeTarget != null &&
                                   Clusters.GetClusterCount(BestAoeTarget, GetEngagedUnits(), ClusterType.Radius, 10f) >= 3)),
                        Spell.Cast("Moonfire",
                            ret => GetEngagedUnits().FirstOrDefault(u => u.HealthPercent > 50 && Unit.CanOffTargetDotUnit(u) && !u.HasMyAura("Moonfire") && u.InLineOfSpellSight),
                            ret => !(StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsBoss()) &&
                                   StyxWoW.Me.ManaPercent >= 45 &&
                                   GetEngagedUnits().Count(u => u.HasMyAura("Moonfire")) < 3),
                        Spell.Cast("Insect Swarm",
                            ret => GetEngagedUnits().FirstOrDefault(u => u.HealthPercent > 50 && Unit.CanOffTargetDotUnit(u) && !u.HasMyAura("Insect Swarm") && !u.IsImmune(WoWSpellSchool.Nature) && u.InLineOfSpellSight),
                            ret => !(StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsBoss()) &&
                                   StyxWoW.Me.ManaPercent >= 45 &&
                                   GetEngagedUnits().Count(u => u.HasMyAura("Insect Swarm")) < 3)
                        )),

                // Refresh MF
                new Throttle(1, Spell.Cast("Moonfire",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           ((StyxWoW.Me.IsMoving &&
                             StyxWoW.Me.ManaPercent >= 25 &&
                             (StyxWoW.Me.CurrentTarget.IsBoss() || StyxWoW.Me.CurrentTarget.HealthPercent > 25)) ||
                            (!IsEclipseActive() &&
                             (StyxWoW.Me.CurrentTarget.IsBoss() ||
                              (StyxWoW.Me.ManaPercent >= 30 && StyxWoW.Me.CurrentTarget.HealthPercent > 55)) &&
                             StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Moonfire", true).TotalSeconds < 2)))),

                // Make sure we keep IS up. Clip the last tick. (~2s)
                new Throttle(1, Spell.Cast("Insect Swarm",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           !IsEclipseActive() &&
                           !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Nature) &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() ||
                            (StyxWoW.Me.ManaPercent >= 30 && StyxWoW.Me.CurrentTarget.HealthPercent > 55)) &&
                           StyxWoW.Me.CurrentTarget.GetAuraTimeLeft("Insect Swarm", true).TotalSeconds < 2)),

                // And then just spam Wrath/Starfire
                Spell.Cast("Wrath", ret => BoomkinDpsSpell == "Wrath"),
                Spell.Cast("Starfire", ret => BoomkinDpsSpell == "Starfire"))),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion
    }
}
