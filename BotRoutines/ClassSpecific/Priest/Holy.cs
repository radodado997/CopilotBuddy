using System;
using System.Linq;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using Action = TreeSharp.Action;

namespace Singular.ClassSpecific.Priest
{
    public class Holy
    {
        private static WoWUnit GetShadowfiendTarget()
        {
            return Unit.NearbyUnfriendlyUnits
                .Where(u => u.Combat &&
                            u.Attackable &&
                            !u.IsFriendly &&
                            !u.HasAura("Rift Shield") &&
                            !u.IsCrowdControlled &&
                            u.InLineOfSpellSight &&
                            u.DistanceSqr <= 30 * 30 &&
                            (u.IsTargetingMyPartyMember || u.IsTargetingMyRaidMember || u.IsTargetingMeOrPet) &&
                            CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowTemporarySummon("Shadowfiend", u, u.Location))
                .OrderByDescending(u => u.CurrentHealth)
                .FirstOrDefault();
        }

        private static bool HasSafeGroupHealthForManaRecovery()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            if (me.ManaPercent <= 15)
                return true;

            return me.HealthPercent > 55 &&
                   !Unit.NearbyFriendlyPlayers.Any(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent < 55);
        }

        private static bool CanUseShadowfiendNow()
        {
            if (!SpellManager.HasSpell("Shadowfiend"))
                return false;

            var me = StyxWoW.Me;
            if (me == null || me.ManaPercent > SingularSettings.Instance.Priest.ShadowfiendMana)
                return false;

            if (!HasSafeGroupHealthForManaRecovery())
                return false;

            WoWUnit sfTarget = GetShadowfiendTarget();
            return sfTarget != null && SpellManager.CanCast("Shadowfiend", sfTarget);
        }

        private static WoWPlayer GetDispelTarget(DispelCapabilities dispelType)
        {
            return Unit.NearbyFriendlyPlayers
                .Where(p => p.IsInMyPartyOrRaid &&
                            p.IsAlive &&
                            !p.Dead &&
                            !p.IsGhost &&
                            p.DistanceSqr <= 30 * 30 &&
                            p.InLineOfSpellSight &&
                            (dispelType != DispelCapabilities.Disease || !p.HasAura("Abolish Disease")) &&
                            (Dispelling.GetDispellableTypesOnUnit(p) & dispelType) != 0)
                .OrderByDescending(p => Group.Tanks.Contains(p))
                .ThenBy(p => p.HealthPercent)
                .FirstOrDefault();
        }

        [Class(WoWClass.Priest)]
        [Spec(TalentSpec.HolyPriest)]
        [Behavior(BehaviorType.Rest)]
        [Context(WoWContext.All)]
        public static Composite CreateHolyHealRest()
        {
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                // Heal self before resting, unless already eating/drinking.
                new Decorator(
                    ret => !StyxWoW.Me.HasAura("Drink") && !StyxWoW.Me.HasAura("Food") && !StyxWoW.Me.HasAura("Refreshment"),
                    CreateHolyHealOnlyBehavior(true)),
                // Rest up damnit! Do this first, so we make sure we're fully rested.
                Rest.CreateDefaultRestBehaviour(),
                // Can we res people?
                Spell.Resurrect("Resurrection"),
                // Make sure we're healing OOC too (without breaking active food/drink)!
                new Decorator(
                    ret => !StyxWoW.Me.HasAura("Drink") && !StyxWoW.Me.HasAura("Food") && !StyxWoW.Me.HasAura("Refreshment"),
                    CreateHolyHealOnlyBehavior(false, false))
                );
        }

        public static Composite CreateHolyHealOnlyBehavior()
        {
            return CreateHolyHealOnlyBehavior(false, true);
        }

        public static Composite CreateHolyHealOnlyBehavior(bool selfOnly)
        {
            return CreateHolyHealOnlyBehavior(selfOnly, false);
        }

        public static Composite CreateHolyHealOnlyBehavior(bool selfOnly, bool moveInRange)
        {
            HealerManager.NeedHealTargeting = true;
            return new
                PrioritySelector(
                ret => selfOnly ? StyxWoW.Me : HealerManager.Instance.FirstUnit,
                    new Decorator(
                        ret => ret != null && (moveInRange || ((WoWUnit)ret).InLineOfSpellSight && ((WoWUnit)ret).DistanceSqr < 40 * 40),
                        new PrioritySelector(
                        Spell.WaitForCastOrChannel(),
                        new Decorator(
                            ret => moveInRange,
                            Movement.CreateMoveToLosBehavior(ret => (WoWUnit)ret)),
                        // use fade to drop aggro.
                        Spell.BuffSelf("Fade", ret => (StyxWoW.Me.IsInParty || StyxWoW.Me.IsInRaid) && StyxWoW.Me.Combat && StyxWoW.Me.CurrentMap.IsInstance && Targeting.GetAggroOnMeWithin(StyxWoW.Me.Location, 30) > 0),

                        Spell.BuffSelf("Desperate Prayer", ret => StyxWoW.Me.HealthPercent <= 50),
                        new Throttle(3, Spell.Buff("Guardian Spirit",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).IsAlive &&
                                   !((WoWUnit)ret).HasAura("Guardian Spirit") &&
                                   SpellManager.CanCast("Guardian Spirit", (WoWUnit)ret) &&
                                   ((Group.Tanks.Contains((WoWUnit)ret) && ((WoWUnit)ret).HealthPercent <= 45) ||
                                    ((WoWUnit)ret).HealthPercent <= 25))),
                        Spell.Heal(
                            "Binding Heal",
                            ret => (WoWUnit)ret,
                            ret => !selfOnly &&
                                   SpellManager.HasSpell("Binding Heal") &&
                                   !((WoWUnit)ret).IsMe &&
                                   StyxWoW.Me.HealthPercent <= 75 &&
                                   ((WoWUnit)ret).HealthPercent <= 80),
                        Spell.Heal(
                            "Flash Heal",
                            ret => StyxWoW.Me,
                            ret => !selfOnly &&
                                   StyxWoW.Me.HealthPercent <= 55 &&
                                   (((WoWUnit)ret).IsMe || ((WoWUnit)ret).HealthPercent > 40)),

                        Spell.Cast("Shadowfiend",
                            ret => GetShadowfiendTarget(),
                            ret => CanUseShadowfiendNow()),

                        // WotLK Level 60: Hymn of Hope and Divine Hymn are level 80.
                        Spell.BuffSelf("Hymn of Hope", ret => SpellManager.HasSpell("Hymn of Hope") &&
                                                               StyxWoW.Me.ManaPercent <= SingularSettings.Instance.Priest.HymnofHopeMana &&
                                                               HasSafeGroupHealthForManaRecovery() &&
                                                               !CanUseShadowfiendNow()),
                        Spell.BuffSelf("Divine Hymn", ret => SpellManager.HasSpell("Divine Hymn") &&
                                                             Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= SingularSettings.Instance.Priest.DivineHymnHealth) >= SingularSettings.Instance.Priest.DivineHymnCount),

                        new Decorator(
                            ret => SpellManager.HasSpell("Inner Focus") && !StyxWoW.Me.HasAura("Inner Focus") &&
                                   StyxWoW.Me.ManaPercent <= 45 &&
                                   (((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyGreaterHeal ||
                                    Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= 80 && p.DistanceSqr <= 30 * 30) >= 3),
                            Spell.BuffSelf("Inner Focus")),

                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => StyxWoW.Me.HasAura("Surge of Light") && ((WoWUnit)ret).HealthPercent <= 90),
                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyFlashHeal),
                        Spell.Buff(
                            "Power Word: Shield",
                            ret => (WoWUnit)ret,
                            ret => !((WoWUnit)ret).HasAura("Weakened Soul") && ((WoWUnit)ret).Combat &&
                                   ((ret is WoWPlayer && Group.Tanks.Contains((WoWPlayer)ret) && ((WoWUnit)ret).HealthPercent < 80) ||
                                    ((WoWUnit)ret).HealthPercent < 45)),
                        Spell.Cast(
                            "Prayer of Mending",
                            ret => (WoWUnit)ret,
                            ret => SpellManager.HasSpell("Prayer of Mending") &&
                                   ret is WoWPlayer && ((WoWUnit)ret).Combat && Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Prayer of Mending") &&
                                   Group.Tanks.Where(t => t != (WoWPlayer)ret).All(p => !p.HasMyAura("Prayer of Mending"))),
                        Spell.Heal("Circle of Healing",
                            ret => (WoWUnit)ret,
                            ret => Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= SingularSettings.Instance.Priest.CircleOfHealingHealth && p.Location.DistanceSqr(((WoWUnit)ret).Location) <= 15 * 15) >= SingularSettings.Instance.Priest.CircleOfHealingCount),
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret => StyxWoW.Me.HasAura("Serendipity", 2) &&
                                   Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityHealth && p.Location.Distance(((WoWUnit)ret).Location) <= 30) >= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityCount),
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret => !StyxWoW.Me.HasAura("Serendipity", 2) &&
                                   StyxWoW.Me.ManaPercent > 40 &&
                                   Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid &&
                                                                         p.IsAlive &&
                                                                         p.HealthPercent <= 75 &&
                                                                         p.Location.Distance(((WoWUnit)ret).Location) <= 30) >= 3),
                        Spell.Heal(
                            "Renew",
                            ret => (WoWUnit)ret,
                            ret => ret is WoWPlayer && ((WoWUnit)ret).Combat && ((WoWUnit)ret).HealthPercent < 92 &&
                                   Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Renew")),

                        Spell.Cast("Lightwell", ret => !Styx.PartyGrind.SquadContext.IsActive), // WotLK: Lightwell is not ground-targeted, it's placed at caster's feet
                        Spell.Heal(
                            "Greater Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyGreaterHeal ||
                                   (StyxWoW.Me.HasAura("Serendipity", 2) && ((WoWUnit)ret).HealthPercent < 82)),
                        Spell.Heal(
                            "Greater Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyHeal),
                        Spell.Heal(
                            "Heal",
                            ret => (WoWUnit)ret,
                            ret => !Spell.CanCastOnUnit("Greater Heal", (WoWUnit)ret) &&
                                   ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyHeal),
                        Spell.Heal(
                            "Lesser Heal",
                            ret => (WoWUnit)ret,
                            ret => !SpellManager.HasSpell("Heal") &&
                                   !SpellManager.HasSpell("Flash Heal") &&
                                   ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyHeal),
                        Spell.Heal(
                            "Renew",
                            ret => (WoWUnit)ret,
                            ret => !((WoWUnit)ret).HasMyAura("Renew") &&
                                   ((WoWUnit)ret).HealthPercent < (((WoWUnit)ret).Combat || StyxWoW.Me.Combat ? 88 : 78)),
                        new Decorator(
                            ret => !selfOnly &&
                                   StyxWoW.Me.ManaPercent > 25 &&
                                   !HealerManager.Instance.HealList.Any(p => p.HealthPercent < 55),
                            new PrioritySelector(
                                new Throttle(2, Spell.Cast("Dispel Magic", ret => GetDispelTarget(DispelCapabilities.Magic))),
                                new Throttle(2, Spell.Cast("Abolish Disease", ret => GetDispelTarget(DispelCapabilities.Disease), ret => SpellManager.HasSpell("Abolish Disease"))),
                                new Throttle(2, Spell.Cast("Cure Disease", ret => GetDispelTarget(DispelCapabilities.Disease), ret => !SpellManager.HasSpell("Abolish Disease"))))),
                        new Decorator(
                            ret => StyxWoW.Me.Combat && StyxWoW.Me.GotTarget && Unit.NearbyFriendlyPlayers.Count(u => u.IsInMyPartyOrRaid && !u.IsMe) == 0,
                            new PrioritySelector(
                                Movement.CreateMoveToLosBehavior(),
                                Movement.CreateFaceTargetBehavior(),
                                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),
                                Spell.Buff("Shadow Word: Pain", true),
                                Spell.Cast("Holy Fire"),
                                Spell.Cast("Smite"),
                                Movement.CreateMoveToTargetBehavior(true, 32f)
                                )),
                        new Decorator(
                            ret => moveInRange && (((WoWUnit)ret).DistanceSqr > 35 * 35 || StyxWoW.Me.IsMoving),
                            Movement.CreateMoveToTargetBehavior(true, 35f, ret => (WoWUnit)ret))

                        // Divine Hymn
                // Desperate Prayer
                // Prayer of Mending
                // Prayer of Healing
                        )),
                    new Decorator(
                        ret => !selfOnly && ret == null && Styx.PartyGrind.SquadContext.IsDungeonModeActive &&
                               StyxWoW.Me.ManaPercent > 25 &&
                               !HealerManager.Instance.HealList.Any(p => p.HealthPercent < 55),
                        new PrioritySelector(
                            Spell.WaitForCastOrChannel(),
                            new Throttle(2, Spell.Cast("Dispel Magic", ret => GetDispelTarget(DispelCapabilities.Magic))),
                            new Throttle(2, Spell.Cast("Abolish Disease", ret => GetDispelTarget(DispelCapabilities.Disease),
                                ret => SpellManager.HasSpell("Abolish Disease"))),
                            new Throttle(2, Spell.Cast("Cure Disease", ret => GetDispelTarget(DispelCapabilities.Disease),
                                ret => !SpellManager.HasSpell("Abolish Disease"))))),
                    new Decorator(
                        ret => !selfOnly && ret == null && Styx.PartyGrind.SquadContext.IsDungeonModeActive,
                        new PrioritySelector(
                            Spell.WaitForCastOrChannel(),
                            Spell.Cast("Shadowfiend", ret => GetShadowfiendTarget(),
                                ret => SpellManager.HasSpell("Shadowfiend") &&
                                       StyxWoW.Me.ManaPercent <= SingularSettings.Instance.Priest.ShadowfiendMana))));
        }

        [Class(WoWClass.Priest)]
        [Spec(TalentSpec.HolyPriest)]
        [Behavior(BehaviorType.Heal)]
        [Context(WoWContext.All)]
        public static Composite CreateHolyHealComposite()
        {
            return
                new PrioritySelector(
                    CreateHolyHealOnlyBehavior());
        }

        // This behavior is used in combat/heal AND pull. Just so we're always healing our party.
        // Note: This will probably break shit if we're solo, but oh well!
        [Class(WoWClass.Priest)]
        [Spec(TalentSpec.HolyPriest)]
        [Behavior(BehaviorType.Combat)]
        [Behavior(BehaviorType.Pull)]
        [Context(WoWContext.All)]
        public static Composite CreateHolyCombatComposite()
        {
            return new PrioritySelector(

                new Decorator(
                    ret => Unit.NearbyFriendlyPlayers.Count(u => u.IsInMyPartyOrRaid) == 0,
                    new PrioritySelector(
                        Safers.EnsureTarget(),
                        Movement.CreateMoveToLosBehavior(),
                        Movement.CreateFaceTargetBehavior(),
                        Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),
                        Spell.Buff("Shadow Word: Pain", true),
                        Spell.Cast("Holy Fire"),
                        Spell.Cast("Smite"),
                        Movement.CreateMoveToTargetBehavior(true, 32f)
                        ))
                );
        }
    }
}
