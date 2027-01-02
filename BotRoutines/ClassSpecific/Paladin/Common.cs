using System.Collections.Generic;
using System.Linq;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;

using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Combat;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;


namespace Singular.ClassSpecific.Paladin
{
    public enum PaladinSeal
    {
        Auto,
        Command,
        Corruption,
        Justice,
        Light,
        Righteousness,
        Vengeance,
        Wisdom
    }
    public enum PaladinAura
    {
        Auto,
        Devotion,
        Retribution,
        // WotLK QC: In WotLK, resistance auras are separate: Shadow/Fire/Frost Resistance Aura
        // "Resistance Aura" (merged) was added in Cata 4.0.1. Keeping enum value for settings compat,
        // but Spell.BuffSelf("Resistance Aura") will silently fail — use specific auras in rotation if needed
        Resistance,
        Concentration,
        Crusader
    }

    enum PaladinBlessings
    {
        Auto, Kings, Might, Wisdom, Sanctuary // WotLK: Wisdom separate (merged into Might in Cata), Sanctuary is Prot talent
    }

    public class Common
    {
        [Class(WoWClass.Paladin)]
        [Behavior(BehaviorType.PreCombatBuffs)]
        [Spec(TalentSpec.RetributionPaladin)]
        [Spec(TalentSpec.HolyPaladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Spec(TalentSpec.Lowbie)]
        [Context(WoWContext.All)]
        public static Composite CreatePaladinPreCombatBuffs()
        {
            return
                new PrioritySelector(
                // This won't run, but it's here for changes in the future. We NEVER run this method if we're mounted.
                    // WotLK Level 60: Crusader Aura requires level 62 — guarded so it is skipped on a 60.
                    Spell.BuffSelf("Crusader Aura", ret => SpellManager.HasSpell("Crusader Aura") && StyxWoW.Me.Mounted),
                new Decorator(
                    ret => !Styx.PartyGrind.SquadContext.IsActive || !(Styx.PartyGrind.SquadContext.ActiveSettings?.EnableCrossPartyBuffs ?? true),
                    CreatePaladinBlessBehavior()),
                new Decorator(
                    ret => TalentManager.CurrentSpec == TalentSpec.HolyPaladin,
                    new PrioritySelector(
                        Spell.BuffSelf("Concentration Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Auto && (!Styx.PartyGrind.SquadContext.IsActive || !(Styx.PartyGrind.SquadContext.ActiveSettings?.EnableCrossPartyBuffs ?? true))),
                            // WotLK uses Seal of Wisdom for mana regen (renamed to Seal of Insight in Cata 4.0.1)
                            Spell.BuffSelf("Seal of Wisdom"),
                            Spell.BuffSelf("Seal of Righteousness", ret => !SpellManager.HasSpell("Seal of Wisdom"))
                            )),
                    new Decorator(
                        ret => TalentManager.CurrentSpec != TalentSpec.HolyPaladin,
                        new PrioritySelector(
                            Spell.BuffSelf("Righteous Fury", ret => TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin),
                            Spell.BuffSelf("Sacred Shield", ret => TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin && SpellManager.HasSpell("Sacred Shield")),
                            new Decorator(
                                ret => !Styx.PartyGrind.SquadContext.IsActive || !(Styx.PartyGrind.SquadContext.ActiveSettings?.EnableCrossPartyBuffs ?? true) ||
                                       CopilotBuddy.Bots.PartyGrind.Logic.SquadPartyBuffService.IsNonHolyPaladinAuraOwner(StyxWoW.Me, Styx.PartyGrind.SquadContext.GetLeaderStateSnapshot()),
                                new PrioritySelector(
                                    Spell.BuffSelf(
                                        "Devotion Aura",
                                        ret =>
                                        SingularSettings.Instance.Paladin.Aura == PaladinAura.Auto &&
                                        (StyxWoW.Me.IsInParty && TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin ||
                                         TalentManager.CurrentSpec == TalentSpec.Lowbie && !SpellManager.HasSpell("Retribution Aura"))),
                                    Spell.BuffSelf(
                                        "Retribution Aura",
                                        ret =>
                                        SingularSettings.Instance.Paladin.Aura == PaladinAura.Auto &&
                                        ((!StyxWoW.Me.IsInParty && TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin) ||
                                         TalentManager.CurrentSpec == TalentSpec.Lowbie)),
                                    Spell.BuffSelf(
                                        "Retribution Aura",
                                        ret =>
                                        SingularSettings.Instance.Paladin.Aura == PaladinAura.Auto &&
                                        TalentManager.CurrentSpec == TalentSpec.RetributionPaladin))),
                            // Select seal added by xyFaded
                            new Decorator(
                                ret => SingularSettings.Instance.Paladin.Seal != PaladinSeal.Auto,
                                new Throttle(5, new PrioritySelector(
                                    Spell.BuffSelf("Seal of Command", ret => SpellManager.HasSpell("Seal of Command") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Command),
                                    Spell.BuffSelf("Seal of Corruption", ret => SpellManager.HasSpell("Seal of Corruption") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Corruption),
                                    Spell.BuffSelf("Seal of Justice", ret => SpellManager.HasSpell("Seal of Justice") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Justice),
                                    Spell.BuffSelf("Seal of Light", ret => SpellManager.HasSpell("Seal of Light") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Light),
                                    Spell.BuffSelf("Seal of Righteousness", ret => SpellManager.HasSpell("Seal of Righteousness") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Righteousness),
                                    Spell.BuffSelf("Seal of Vengeance", ret => SpellManager.HasSpell("Seal of Vengeance") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Vengeance),
                                    Spell.BuffSelf("Seal of Wisdom", ret => SpellManager.HasSpell("Seal of Wisdom") && SingularSettings.Instance.Paladin.Seal == PaladinSeal.Wisdom)
                                ))
                            ),
                            new Decorator(
                                ret => SingularSettings.Instance.Paladin.Seal == PaladinSeal.Auto,
                                new Throttle(5, new PrioritySelector(
                                    Spell.BuffSelf("Seal of Vengeance", ret => !SpellManager.HasSpell("Seal of Corruption")),
                                    Spell.BuffSelf("Seal of Corruption"),
                                    Spell.BuffSelf("Seal of Righteousness", ret => !SpellManager.HasSpell("Seal of Vengeance") && !SpellManager.HasSpell("Seal of Corruption"))
                                ))
                            ),
                    new Decorator(
                        ret => SingularSettings.Instance.Paladin.Aura != PaladinAura.Auto,
                        new PrioritySelector(
                            Spell.BuffSelf("Devotion Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Devotion),
                            Spell.BuffSelf("Concentration Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Concentration),
                            // WotLK QC: "Resistance Aura" does not exist in WotLK (Cata merged Shadow/Fire/Frost Resistance Aura)
                            // Using Shadow Resistance Aura as default since it's the most commonly useful
                            Spell.BuffSelf("Shadow Resistance Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Resistance),
                            Spell.BuffSelf("Retribution Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Retribution),
                            Spell.BuffSelf("Crusader Aura", ret => SingularSettings.Instance.Paladin.Aura == PaladinAura.Crusader)
                            ))
                    
                    )));
        }

        private static bool HasAnyBlessing(WoWPlayer p, string type)
        {
            return p.HasAura("Blessing of " + type) || p.HasAura("Greater Blessing of " + type);
        }

        private static List<WoWPlayer> GetBlessTargets()
        {
            var players = new List<WoWPlayer>();
            if (StyxWoW.Me.IsInRaid)
                players.AddRange(StyxWoW.Me.RaidMembers);
            else if (StyxWoW.Me.IsInParty)
                players.AddRange(StyxWoW.Me.PartyMembers);
            players.Add(StyxWoW.Me);
            return players;
        }

        private static bool WantSanctuary()
        {
            return SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Sanctuary ||
                   (SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Auto &&
                    TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin);
        }

        private static bool WantKings()
        {
            if (SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Might ||
                SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Wisdom ||
                SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Sanctuary)
                return false;
            if (SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Auto &&
                TalentManager.CurrentSpec == TalentSpec.ProtectionPaladin &&
                SpellManager.HasSpell("Blessing of Sanctuary"))
                return false;
            return true;
        }

        private static WoWPlayer FindBlessTarget(System.Func<WoWPlayer, bool> needsBlessing)
        {
            return GetBlessTargets().FirstOrDefault(p => p.DistanceSqr < 30 * 30 && p.IsAlive && p.InLineOfSpellSight && needsBlessing(p));
        }

        private static bool CanBlessMight()
        {
            return SingularSettings.Instance.Paladin.Blessings != PaladinBlessings.Wisdom &&
                   SingularSettings.Instance.Paladin.Blessings != PaladinBlessings.Sanctuary &&
                   !(WantSanctuary() && SpellManager.HasSpell("Blessing of Sanctuary"));
        }

        private static bool NeedsMight(WoWPlayer p)
        {
            return !HasAnyBlessing(p, "Might") && !p.HasAura("Battle Shout") &&
                   (SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Might ||
                    (SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Auto &&
                     !SpellManager.HasSpell("Blessing of Kings") &&
                     !SpellManager.HasSpell("Blessing of Sanctuary")) ||
                    (HasAnyBlessing(p, "Kings") && !p.HasMyAura("Blessing of Kings") && !p.HasMyAura("Greater Blessing of Kings")));
        }

        private static Composite CreatePaladinBlessBehavior()
        {
            return
                new PrioritySelector(
                    // Sanctuary — Greater then regular fallback
                    new Throttle(2, Spell.Cast("Greater Blessing of Sanctuary",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Sanctuary")),
                        ret => SingularSettings.Instance.Paladin.UseGreaterBlessings && WantSanctuary())),
                    new Throttle(2, Spell.Cast("Blessing of Sanctuary",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Sanctuary")),
                        ret => WantSanctuary())),
                    // Wisdom — Greater then regular fallback
                    new Throttle(2, Spell.Cast("Greater Blessing of Wisdom",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Wisdom") && !p.HasAura("Mana Spring")),
                        ret => SingularSettings.Instance.Paladin.UseGreaterBlessings &&
                               SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Wisdom)),
                    new Throttle(2, Spell.Cast("Blessing of Wisdom",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Wisdom") && !p.HasAura("Mana Spring")),
                        ret => SingularSettings.Instance.Paladin.Blessings == PaladinBlessings.Wisdom)),
                    // Kings — Greater then regular fallback
                    new Throttle(2, Spell.Cast("Greater Blessing of Kings",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Kings")),
                        ret => SingularSettings.Instance.Paladin.UseGreaterBlessings && WantKings())),
                    new Throttle(2, Spell.Cast("Blessing of Kings",
                        ret => FindBlessTarget(p => !HasAnyBlessing(p, "Kings")),
                        ret => WantKings())),
                    // Might — Greater then regular fallback
                    new Throttle(2, Spell.Cast("Greater Blessing of Might",
                        ret => FindBlessTarget(NeedsMight),
                        ret => SingularSettings.Instance.Paladin.UseGreaterBlessings && CanBlessMight())),
                    new Throttle(2, Spell.Cast("Blessing of Might",
                        ret => FindBlessTarget(NeedsMight),
                        ret => CanBlessMight()))
                    );
        }

        internal static bool HasHealingProblems()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            if (Styx.PartyGrind.SquadContext.IsActive)
            {
                var leader = Styx.PartyGrind.SquadContext.GetLeaderStateSnapshot();
                if (leader?.Members != null)
                {
                    var healer = leader.Members.FirstOrDefault(m => m.Role == Styx.PartyGrind.SquadRole.Healer);
                    if (healer == null)
                        return true;

                    if (healer.IsDead || healer.IsGhost || !healer.IsConnected)
                        return true;

                    if (healer.PowerType == WoWPowerType.Mana && (healer.PowerPercent < 20f || healer.NeedsRest))
                        return true;

                    if (healer.DistanceToLeader > 35f)
                        return true;

                    var healerPlayer = ObjectManager.GetObjectByGuid<WoWPlayer>(healer.Guid);
                    if (healerPlayer == null || !healerPlayer.InLineOfSpellSight || healerPlayer.Distance > 35f)
                        return true;

                    return false;
                }
                return true;
            }

            if (!me.IsInParty)
                return true;

            var healerMember = me.PartyMemberInfos.FirstOrDefault(p => p.HasRole(WoWPartyMember.GroupRole.Healer));
            if (healerMember == null || !healerMember.IsOnline)
                return true;

            var partyHealer = healerMember.ToPlayer();
            if (partyHealer == null || !partyHealer.IsAlive || partyHealer.ManaPercent < 20f || partyHealer.Distance > 35f || !partyHealer.InLineOfSpellSight)
                return true;

            return false;
        }

        internal static bool HasForbearanceLockout(WoWUnit unit)
        {
            if (unit == null)
                return true;

            return unit.HasAura(25771) ||
                   unit.HasAura("Forbearance");
        }

        internal static bool HasDefensiveCooldownLockout(WoWUnit unit)
        {
            if (unit == null)
                return true;

            return HasForbearanceLockout(unit) ||
                   unit.HasAura(61987);
        }

        internal static Composite CreatePaladinCombatSelfHeal()
        {
            return new PrioritySelector(
                new Throttle(2, Spell.Cast("Lay on Hands", ret => StyxWoW.Me,
                    ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.LayOnHandsHealth &&
                           !HasForbearanceLockout(StyxWoW.Me))),
                Spell.Cast("Flash of Light", ret => StyxWoW.Me,
                    ret => StyxWoW.Me.HasAura("The Art of War") &&
                           StyxWoW.Me.HealthPercent <= 80f),
                new Decorator(
                    ret => HasHealingProblems(),
                    new PrioritySelector(
                        Spell.Heal("Holy Light", ret => StyxWoW.Me,
                            ret => !SpellManager.HasSpell("Flash of Light") &&
                                   StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.HolyLightHealth),
                        Spell.Heal("Flash of Light", ret => StyxWoW.Me,
                            ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.FlashOfLightHealth)
                    )
                )
            );
        }

        internal static WoWPlayer? GetCleanseTarget(DispelCapabilities supportedCapabilities)
        {
            if (supportedCapabilities == DispelCapabilities.None)
                return null;

            return GetBlessTargets()
                .Where(p => p != null &&
                            p.IsValid &&
                            p.IsAlive &&
                            !p.Dead &&
                            !p.IsGhost &&
                            p.DistanceSqr <= 40 * 40 &&
                            p.InLineOfSpellSight &&
                            (Dispelling.GetDispellableTypesOnUnit(p) & supportedCapabilities) != 0)
                .OrderByDescending(p => Group.Healers.Contains(p) || p.IsMe || Group.Tanks.Contains(p))
                .ThenBy(p => p.HealthPercent)
                .FirstOrDefault();
        }

        internal static bool CanTankCleanseNow(double healthPercent, bool hasArcaneBuffet) =>
            healthPercent >= 65.0 || (hasArcaneBuffet && healthPercent >= 45.0);

        internal static Composite CreatePaladinCleanseBehavior()
        {
            return new PrioritySelector(
                new Throttle(2, Spell.Cast(
                    "Cleanse",
                    ret =>
                    {
                        var me = StyxWoW.Me;
                        if (me != null && Group.MeIsTank && me.HealthPercent < 65.0)
                        {
                            bool selfArcaneBuffet = (Dispelling.GetDispellableTypesOnUnit(me) & DispelCapabilities.Magic) != 0 &&
                                                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.HasArcaneBuffetAura(me, me.MapId);
                            return selfArcaneBuffet && CanTankCleanseNow(me.HealthPercent, true) ? me : null;
                        }
                        return GetCleanseTarget(DispelCapabilities.Magic | DispelCapabilities.Poison | DispelCapabilities.Disease);
                    },
                    ret => SpellManager.HasSpell("Cleanse") &&
                           StyxWoW.Me.ManaPercent >= 25 &&
                           (!Group.MeIsTank ||
                            StyxWoW.Me.HealthPercent >= 65 ||
                            (CanTankCleanseNow(StyxWoW.Me.HealthPercent, true) &&
                             CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.HasArcaneBuffetAura(StyxWoW.Me, StyxWoW.Me.MapId))))),
                new Throttle(2, Spell.Cast(
                    "Purify",
                    ret => GetCleanseTarget(DispelCapabilities.Disease | DispelCapabilities.Poison),
                    ret => !SpellManager.HasSpell("Cleanse") &&
                           SpellManager.HasSpell("Purify") &&
                           StyxWoW.Me.ManaPercent >= 25 &&
                           (!Group.MeIsTank || StyxWoW.Me.HealthPercent >= 65)))
            );
        }
    }
}
