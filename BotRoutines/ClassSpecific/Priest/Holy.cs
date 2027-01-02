using System;
using System.Collections.Generic;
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

        public static bool HasSafeGroupHealthForManaRecovery(
            bool channeled,
            double selfManaPercent,
            double selfHealthPercent,
            double lowestTankHealthPercent,
            double lowestPartyHealthPercent)
        {
            if (channeled && lowestTankHealthPercent < 0.0)
                return false;

            if (!channeled && selfManaPercent <= 15.0)
                return true;

            if (lowestTankHealthPercent >= 0.0 && lowestTankHealthPercent < (channeled ? 65.0 : 45.0))
                return false;

            return selfHealthPercent > (channeled ? 60.0 : 50.0) &&
                   lowestPartyHealthPercent >= (channeled ? 55.0 : 45.0);
        }

        private static bool HasSafeGroupHealthForManaRecovery(bool channeled)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            var livingTanks = Group.Tanks
                .Where(t => t != null && t.IsValid && t.IsAlive)
                .Select(t => t.HealthPercent)
                .ToList();
            double lowestTankHp = livingTanks.Count > 0 ? livingTanks.Min() : -1.0;
            double lowestPartyHp = Unit.NearbyFriendlyPlayers
                .Where(p => p.IsInMyPartyOrRaid && p.IsAlive)
                .Select(p => p.HealthPercent)
                .DefaultIfEmpty(100.0)
                .Min();
            return HasSafeGroupHealthForManaRecovery(channeled, me.ManaPercent, me.HealthPercent, lowestTankHp, lowestPartyHp);
        }

        private static void LogManaRecoveryDecision(string spell)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return;
            var tank = Group.Tanks.FirstOrDefault(t => t != null && t.IsValid && t.IsAlive);
            Logging.WriteDebug(
                "[Priest Mana] spell={0} selfHp={1:F0} selfMana={2:F0} tankHp={3:F0} tankDist={4:F1}",
                spell,
                me.HealthPercent,
                me.ManaPercent,
                tank?.HealthPercent ?? -1.0,
                tank?.Distance ?? -1.0);
        }

        private const int SurgeOfLightProcSpellId = 33151;

        private static readonly Dictionary<string, long> _healDiagRetry = new Dictionary<string, long>();

        private static WoWAura FindFirstAuraByName(WoWUnit unit, string auraName)
        {
            if (unit == null || !unit.IsValid || string.IsNullOrEmpty(auraName))
                return null;

            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura != null && string.Equals(aura.Name, auraName, StringComparison.OrdinalIgnoreCase))
                    return aura;
            }
            return null;
        }

        private static bool HasActiveSurgeOfLightProc(WoWUnit unit, out WoWAura matched)
        {
            matched = null;
            if (unit == null || !unit.IsValid)
                return false;

            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura != null &&
                    aura.SpellId == SurgeOfLightProcSpellId &&
                    aura.IsActive &&
                    !aura.IsPassive)
                {
                    matched = aura;
                    return true;
                }
            }
            return false;
        }

        private static int GetAuraStackCount(WoWUnit unit, string auraName)
        {
            if (unit == null || !unit.IsValid || string.IsNullOrEmpty(auraName))
                return 0;

            return (int)unit.GetAllAuras()
                .Where(a => a != null && string.Equals(a.Name, auraName, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.StackCount)
                .DefaultIfEmpty(0u)
                .Max();
        }

        private static void LogPriestHealDiagnostic(string key, string message)
        {
            long now = Environment.TickCount64;
            if (_healDiagRetry.TryGetValue(key, out long allowedAt) && now < allowedAt)
                return;

            _healDiagRetry[key] = now + 15000L;
            Logging.WriteDebug("[Priest Heal Diag] {0}", message);
        }

        private static void LogTankHealDecisionDiagnostic(WoWUnit target)
        {
            if (target == null || !target.IsValid || !(target is WoWPlayer player) || !Group.Tanks.Contains(player))
                return;

            var me = StyxWoW.Me;
            bool solMatched = HasActiveSurgeOfLightProc(me, out WoWAura solProc);
            WoWAura solAny = solProc ?? FindFirstAuraByName(me, "Surge of Light");
            bool hasWs = target.HasAura("Weakened Soul");
            bool hasMyRenew = target.HasMyAura("Renew");
            bool hasMyPom = target.HasMyAura("Prayer of Mending");
            bool pwsCan = SpellManager.HasSpell("Power Word: Shield") && SpellManager.CanCast("Power Word: Shield", target, true, false);
            bool pomCan = SpellManager.HasSpell("Prayer of Mending") && SpellManager.CanCast("Prayer of Mending", target, true, false);
            bool renewCan = SpellManager.HasSpell("Renew") && SpellManager.CanCast("Renew", target, true, false);
            bool ghCan = SpellManager.HasSpell("Greater Heal") && SpellManager.CanCast("Greater Heal", target, true, false);
            int serendipity = GetAuraStackCount(me, "Serendipity");
            string solMs = solAny == null ? "-1" : (solAny.TimeLeftMs == uint.MaxValue ? "perm" : solAny.TimeLeftMs.ToString());
            LogPriestHealDiagnostic(
                target.Guid + "|tank-prio",
                string.Format(
                    "tank={0} hp={1:F0} combat={2} isTank=True hasWs={3} hasMyRenew={4} hasMyPom={5} pwsCan={6} pomCan={7} renewCan={8} ghCan={9} mana={10:F0} ser={11} solMatch={12} solId={13} solFlags={14} solDur={15} solMs={16} solPass={17} solNoDur={18}",
                    target.Name,
                    target.HealthPercent,
                    target.Combat,
                    hasWs,
                    hasMyRenew,
                    hasMyPom,
                    pwsCan,
                    pomCan,
                    renewCan,
                    ghCan,
                    me != null ? me.ManaPercent : 0.0,
                    serendipity,
                    solMatched,
                    solAny?.SpellId ?? -1,
                    solAny != null ? (int)solAny.Flags : -1,
                    solAny != null ? (long)solAny.Duration : -1L,
                    solMs,
                    solAny?.IsPassive ?? false,
                    solAny?.HasNoDuration ?? false));
        }

        private static void LogGreaterHealSkipIfNeeded(WoWUnit target, int serendipityStacks)
        {
            if (target == null || !target.IsValid)
                return;

            bool hasSpell = SpellManager.HasSpell("Greater Heal");
            bool canCast = hasSpell && SpellManager.CanCast("Greater Heal", target, true, false);
            if (!canCast)
            {
                WoWSpell spellInfo = hasSpell ? SpellManager.GetSpellByName("Greater Heal") : null;
                LogPriestHealDiagnostic(
                    target.Guid + "|gh-skip",
                    string.Format(
                        "spell=Greater Heal target={0} hp={1:F0} hasSpell={2} canCast={3} cost={4} mana={5} serendipity={6} ghSetting={7} fhSetting={8} gcd={9}",
                        target.Name,
                        target.HealthPercent,
                        hasSpell,
                        canCast,
                        spellInfo?.PowerCost ?? -1,
                        StyxWoW.Me?.CurrentMana ?? 0,
                        serendipityStacks,
                        SingularSettings.Instance.Priest.HolyGreaterHeal,
                        SingularSettings.Instance.Priest.HolyFlashHeal,
                        SpellManager.GlobalCooldown));
            }
        }

        private static int CountEnemiesTargetingTank(WoWUnit unit)
        {
            if (unit == null || !unit.IsValid || !(unit is WoWPlayer player) || !Group.Tanks.Contains(player))
                return 0;

            return Unit.NearbyUnfriendlyUnits.Count(u =>
                u != null && u.IsValid && !u.Dead && u.Combat && u.CurrentTargetGuid == unit.Guid);
        }

        private static bool CanUseShadowfiendNow()
        {
            if (!SpellManager.HasSpell("Shadowfiend"))
                return false;

            var me = StyxWoW.Me;
            if (me == null || me.ManaPercent > SingularSettings.Instance.Priest.ShadowfiendMana)
                return false;

            if (!HasSafeGroupHealthForManaRecovery(channeled: false))
                return false;

            WoWUnit sfTarget = GetShadowfiendTarget();
            return sfTarget != null && SpellManager.CanCast("Shadowfiend", sfTarget);
        }

        private static WoWPlayer GetCriticalRootDispelTarget()
        {
            var me = StyxWoW.Me;
            if (me == null || me.ManaPercent <= 25.0)
                return null;

            uint mapId = me.MapId;
            double lowestTankHp = Group.Tanks
                .Where(t => t != null && t.IsValid && t.IsAlive)
                .Select(t => t.HealthPercent)
                .DefaultIfEmpty(100.0)
                .Min();

            return Unit.NearbyFriendlyPlayers
                .Where(p => p.IsInMyPartyOrRaid &&
                            p.IsAlive &&
                            !p.Dead &&
                            !p.IsGhost &&
                            p.DistanceSqr <= 30 * 30 &&
                            p.InLineOfSpellSight &&
                            ((p.HasAura(CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.KeristraszaCrystallizeSpellId) ||
                              p.HasAura(CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.KeristraszaCrystalChainsSpellId) ||
                              p.HasAura("Crystallize") ||
                              p.HasAura("Crystal Chains")) &&
                             (Group.Tanks.Contains(p) ||
                              lowestTankHp >= 45.0 ||
                              (lowestTankHp >= 35.0 &&
                               CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.GetIntenseColdStacks(p, out _, out _) >= 3)) ||
                             ((Dispelling.GetDispellableTypesOnUnit(p) & DispelCapabilities.Magic) != 0 &&
                              CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.HasArcaneBuffetAura(p, mapId) &&
                              (Group.Tanks.Contains(p) || lowestTankHp >= 45.0))))
                .OrderByDescending(p => Group.Tanks.Contains(p) ? 2 : (p.IsMe || Group.Healers.Contains(p) ? 1 : 0))
                .ThenBy(p => p.HealthPercent)
                .FirstOrDefault();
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
                                   StyxWoW.Me.HealthPercent <= 60 &&
                                   ((WoWUnit)ret).HealthPercent <= 80 &&
                                   ((WoWUnit)ret).HealthPercent >= 35),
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
                        new Decorator(
                            ret => SpellManager.HasSpell("Hymn of Hope") &&
                                   StyxWoW.Me.ManaPercent <= SingularSettings.Instance.Priest.HymnofHopeMana &&
                                   HasSafeGroupHealthForManaRecovery(channeled: true) &&
                                   !CanUseShadowfiendNow(),
                            new Sequence(
                                new Action(ret => { LogManaRecoveryDecision("Hymn of Hope"); return RunStatus.Success; }),
                                Spell.BuffSelf("Hymn of Hope"))),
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
                            ret => ((WoWUnit)ret).HealthPercent < 35),
                        new Action(ret =>
                        {
                            LogTankHealDecisionDiagnostic((WoWUnit)ret);
                            return RunStatus.Failure;
                        }),
                        Spell.Buff(
                            "Power Word: Shield",
                            ret => (WoWUnit)ret,
                            ret => !((WoWUnit)ret).HasAura("Weakened Soul") && ((WoWUnit)ret).Combat &&
                                   ((ret is WoWPlayer && Group.Tanks.Contains((WoWPlayer)ret) &&
                                     ((WoWUnit)ret).HealthPercent < (CountEnemiesTargetingTank((WoWUnit)ret) > 2 ? 95 : 85)) ||
                                    ((WoWUnit)ret).HealthPercent < 45)),
                        Spell.Cast(
                            "Prayer of Mending",
                            ret => (WoWUnit)ret,
                            ret => SpellManager.HasSpell("Prayer of Mending") &&
                                   ret is WoWPlayer && ((WoWUnit)ret).Combat && Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Prayer of Mending") &&
                                   Group.Tanks.Where(t => t != (WoWPlayer)ret).All(p => !p.HasMyAura("Prayer of Mending"))),
                        new Throttle(2, Spell.Cast(
                            "Dispel Magic",
                            ret => GetCriticalRootDispelTarget(),
                            ret => !selfOnly)),
                        Spell.Heal(
                            "Renew",
                            ret => (WoWUnit)ret,
                            ret => ret is WoWPlayer && ((WoWUnit)ret).Combat &&
                                   ((WoWUnit)ret).HealthPercent >= 35 &&
                                   ((WoWUnit)ret).HealthPercent < (CountEnemiesTargetingTank((WoWUnit)ret) > 2 ? 98 : 96) &&
                                   Group.Tanks.Contains((WoWPlayer)ret) && !((WoWUnit)ret).HasMyAura("Renew")),
                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => HasActiveSurgeOfLightProc(StyxWoW.Me, out _) && ((WoWUnit)ret).HealthPercent <= 90),
                        Spell.Heal("Circle of Healing",
                            ret => (WoWUnit)ret,
                            ret => Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= SingularSettings.Instance.Priest.CircleOfHealingHealth && p.Location.DistanceSqr(((WoWUnit)ret).Location) <= 15 * 15) >= SingularSettings.Instance.Priest.CircleOfHealingCount),
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret =>
                            {
                                int serendipity = GetAuraStackCount(StyxWoW.Me, "Serendipity");
                                bool ready = serendipity >= 2 &&
                                             Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid && p.IsAlive && p.HealthPercent <= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityHealth && p.Location.Distance(((WoWUnit)ret).Location) <= 30) >= SingularSettings.Instance.Priest.PrayerOfHealingSerendipityCount;
                                if (ready)
                                    LogPriestHealDiagnostic("poh-serendipity", string.Format("spell=Prayer of Healing serendipity={0} target={1}", serendipity, ((WoWUnit)ret).Name));
                                return ready;
                            }),
                        Spell.Heal("Prayer of Healing",
                            ret => (WoWUnit)ret,
                            ret => GetAuraStackCount(StyxWoW.Me, "Serendipity") < 2 &&
                                   StyxWoW.Me.ManaPercent > 40 &&
                                   Unit.NearbyFriendlyPlayers.Count(p => p.IsInMyPartyOrRaid &&
                                                                         p.IsAlive &&
                                                                         p.HealthPercent <= 75 &&
                                                                         p.Location.Distance(((WoWUnit)ret).Location) <= 30) >= 3),
                        Spell.Heal(
                            "Greater Heal",
                            ret => (WoWUnit)ret,
                            ret =>
                            {
                                WoWUnit target = (WoWUnit)ret;
                                int serendipity = GetAuraStackCount(StyxWoW.Me, "Serendipity");
                                bool wantsGh = target.HealthPercent < SingularSettings.Instance.Priest.HolyGreaterHeal ||
                                               (serendipity >= 2 && target.HealthPercent < 85);
                                if (!wantsGh)
                                    return false;
                                LogGreaterHealSkipIfNeeded(target, serendipity);
                                if (serendipity >= 2)
                                    LogPriestHealDiagnostic("gh-serendipity", string.Format("spell=Greater Heal serendipity={0} target={1} hp={2:F0}", serendipity, target.Name, target.HealthPercent));
                                return true;
                            }),
                        Spell.Heal(
                            "Flash Heal",
                            ret => (WoWUnit)ret,
                            ret => ((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyFlashHeal),

                        Spell.Cast("Lightwell", ret => StyxWoW.Me, ret => !Styx.PartyGrind.SquadContext.IsActive), // WotLK: Lightwell is not ground-targeted, it's placed at caster's feet
                        Spell.Heal(
                            "Heal",
                            ret => (WoWUnit)ret,
                            ret => (StyxWoW.Me.Level < 70 ||
                                    (!SpellManager.HasSpell("Flash Heal") && !SpellManager.HasSpell("Greater Heal"))) &&
                                   !Spell.CanCastOnUnit("Greater Heal", (WoWUnit)ret) &&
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
