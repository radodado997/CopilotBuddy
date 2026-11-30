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
        [Class(WoWClass.Priest)]
        [Spec(TalentSpec.HolyPriest)]
        [Behavior(BehaviorType.Rest)]
        [Context(WoWContext.All)]
        public static Composite CreateHolyHealRest()
        {
            return new PrioritySelector(
                Spell.WaitForCast(),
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
                        Spell.WaitForCast(),
                        new Decorator(
                            ret => moveInRange,
                            Movement.CreateMoveToLosBehavior(ret => (WoWUnit)ret)),
                        // use fade to drop aggro.
                        Spell.Cast("Fade", ret => (StyxWoW.Me.IsInParty || StyxWoW.Me.IsInRaid) && StyxWoW.Me.CurrentMap.IsInstance && Targeting.GetAggroOnMeWithin(StyxWoW.Me.Location, 30) > 0),
    
                        // WotLK Level 60: Shadowfiend requires level 66; save it for a real mana shortage.
                        Spell.Cast("Shadowfiend", ret => SpellManager.HasSpell("Shadowfiend") &&
                                                          StyxWoW.Me.ManaPercent <= 45 && StyxWoW.Me.GotTarget),

                        Spell.BuffSelf("Desperate Prayer", ret => StyxWoW.Me.HealthPercent <= 50),
                        // WotLK Level 60: Hymn of Hope and Divine Hymn are level 80.
                        Spell.BuffSelf("Hymn of Hope", ret => SpellManager.HasSpell("Hymn of Hope") &&
                                                               StyxWoW.Me.ManaPercent <= SingularSettings.Instance.Priest.HymnofHopeMana &&
                                                               (!SpellManager.HasSpell("Shadowfiend") || SpellManager.Spells["Shadowfiend"].Cooldown)),
                        Spell.BuffSelf("Divine Hymn", ret => SpellManager.HasSpell("Divine Hymn") &&
                                                             Unit.NearbyFriendlyPlayers.Count(p => p.HealthPercent <= SingularSettings.Instance.Priest.DivineHymnHealth) >= SingularSettings.Instance.Priest.DivineHymnCount),

                        // Mana management at 60: Inner Focus makes the next heal free.
                        new Decorator(
                            ret => SpellManager.HasSpell("Inner Focus") && !StyxWoW.Me.HasAura("Inner Focus") &&
                                   StyxWoW.Me.ManaPercent <= 35 && ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyGreaterHeal,
                            Spell.BuffSelf("Inner Focus")),

                        Spell.Buff(
                            "Power Word: Shield",
                            ret => (WoWUnit)ret,
                            ret => !((WoWUnit)ret).HasAura("Weakened Soul") && ((WoWUnit)ret).Combat &&
                                   ((ret is WoWPlayer && Group.Tanks.Contains((WoWPlayer)ret) && ((WoWUnit)ret).HealthPercent < 80) ||
                                    ((WoWUnit)ret).HealthPercent < 45)),
                        // WotLK Level 60: Prayer of Mending requires level 68.
                        Spell.Cast(
                            "Prayer of Mending",
                            ret => (WoWUnit)ret,
                            ret => SpellManager.HasSpell("Prayer of Mending") &&
                                   ret is WoWPlayer && ((WoWUnit)ret).Combat && Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Prayer of Mending", 3) && 
                                   Group.Tanks.Where(t => t != (WoWPlayer)ret).All(p => !p.HasMyAura("Prayer of Mending"))),
                        Spell.Heal(
                            "Renew",
                            ret => (WoWUnit)ret,
                            ret => ret is WoWPlayer && ((WoWUnit)ret).Combat && ((WoWUnit)ret).HealthPercent < 92 &&
                                   Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Renew")),
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret => StyxWoW.Me.HasAura("Serendipity", 2) && Unit.NearbyFriendlyPlayers.Count(p => p.HealthPercent <= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityHealth) >= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityCount),
                        Spell.Heal("Circle of Healing",
                            ret => (WoWUnit)ret,
                            ret => Unit.NearbyFriendlyPlayers.Count(p => p.HealthPercent <= SingularSettings.Instance.Priest.CircleOfHealingHealth) >= SingularSettings.Instance.Priest.CircleOfHealingCount),
                        // Guardian Spirit at 25% so the heal still lands — emergency protection before any group heal.
                        Spell.Buff("Guardian Spirit",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent <= 25),
                        // Group response: Prayer of Healing on three hurt members when mana allows.
                        // Prayer of Healing only reaches the target's group within 30 yds, so count exactly those.
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret => !StyxWoW.Me.HasAura("Serendipity", 2) &&
                                   StyxWoW.Me.ManaPercent > 40 &&
                                   Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid &&
                                                                         p.HealthPercent <= 75 &&
                                                                         p.Location.Distance(((WoWUnit)ret).Location) <= 30) >= 3),

                        Spell.Cast("Lightwell"), // WotLK: Lightwell is not ground-targeted, it's placed at caster's feet
                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => StyxWoW.Me.HasAura("Surge of Light") && ((WoWUnit)ret).HealthPercent <= 90),
                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyFlashHeal),
                        Spell.Heal(
                            "Greater Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyGreaterHeal),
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
                            ret => !Spell.CanCastOnUnit("Greater Heal", (WoWUnit)ret) &&
                                   !Spell.CanCastOnUnit("Heal", (WoWUnit)ret) &&
                                   ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyHeal),
                        Spell.Heal(
                            "Renew",
                            ret => (WoWUnit)ret,
                            ret => !((WoWUnit)ret).HasMyAura("Renew") &&
                                   ((WoWUnit)ret).HealthPercent < (((WoWUnit)ret).Combat || StyxWoW.Me.Combat ? 88 : 78)),
                        new Decorator(
                            ret => StyxWoW.Me.Combat && StyxWoW.Me.GotTarget && Unit.NearbyFriendlyPlayers.Count(u => u.IsInMyPartyOrRaid) == 0,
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
                        )));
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
