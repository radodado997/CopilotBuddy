using System.Linq;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Combat;
using Styx.WoWInternals.WoWObjects;

using TreeSharp;

namespace Singular.ClassSpecific.Paladin
{
    public class Protection
    {
        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Heal)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinHeal()
        {
            return new PrioritySelector(
                new Throttle(2, Spell.Cast("Lay on Hands", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.LayOnHandsHealth &&
                                  !Common.HasForbearanceLockout(StyxWoW.Me))),
                Spell.Heal("Holy Light", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.HolyLightHealth),
                Spell.Heal("Flash of Light", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.FlashOfLightHealth));
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Rest)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinRest()
        {
            return new PrioritySelector(
                new Decorator(ret => !StyxWoW.Me.HasAura("Drink") && !StyxWoW.Me.HasAura("Food"),
                    CreateProtectionPaladinHeal()),
                Rest.CreateDefaultRestBehaviour(),
                Spell.Resurrect("Redemption"));
        }


        private static WoWPlayer GetSalvationTarget()
        {
            if (!StyxWoW.Me.IsInInstance || !StyxWoW.Me.IsInParty)
                return null;

            return StyxWoW.Me.PartyMembers
                .FirstOrDefault(p => p != null &&
                                     p.IsValid &&
                                     p.IsAlive &&
                                     !p.IsMe &&
                                     !Group.Tanks.Contains(p) &&
                                     p.DistanceSqr <= 30 * 30 &&
                                     p.InLineOfSpellSight &&
                                     !p.HasAura("Hand of Salvation") &&
                                     !p.HasAura("Hand of Protection") &&
                                     !p.HasAura("Hand of Sacrifice") &&
                                     Unit.NearbyUnfriendlyUnits.Any(u => u.Combat && u.CurrentTargetGuid == p.Guid));
        }

        private static WoWPlayer GetHandOfSacrificeTarget()
        {
            if (!StyxWoW.Me.IsInInstance || !StyxWoW.Me.IsInParty || StyxWoW.Me.HealthPercent < 75)
                return null;

            return Group.Healers
                .FirstOrDefault(h => h != null &&
                                     h.IsValid &&
                                     h.IsAlive &&
                                     !h.IsMe &&
                                     h.HealthPercent <= 70 &&
                                     h.DistanceSqr <= 30 * 30 &&
                                     h.InLineOfSpellSight &&
                                     !h.HasAura("Hand of Sacrifice") &&
                                     !h.HasAura("Hand of Protection") &&
                                     Unit.NearbyUnfriendlyUnits.Any(u => u.Combat && u.CurrentTargetGuid == h.Guid));
        }

        private static WoWPlayer GetHandOfProtectionTarget()
        {
            if (!StyxWoW.Me.IsInInstance || !StyxWoW.Me.IsInParty)
                return null;

            return StyxWoW.Me.PartyMembers
                .FirstOrDefault(p => p != null &&
                                     p.IsValid &&
                                     p.IsAlive &&
                                     !p.IsMe &&
                                     !Group.Tanks.Contains(p) &&
                                     p.HealthPercent <= 35 &&
                                     p.DistanceSqr <= 30 * 30 &&
                                     p.InLineOfSpellSight &&
                                     !p.HasAura("Hand of Protection") &&
                                     !Common.HasForbearanceLockout(p) &&
                                     Unit.NearbyUnfriendlyUnits.Any(u => u.Combat && u.CurrentTargetGuid == p.Guid));
        }

        private static bool ShouldCastDivineSacrifice()
        {
            if (!SpellManager.HasSpell("Divine Sacrifice") ||
                !StyxWoW.Me.IsInInstance ||
                !StyxWoW.Me.IsInParty ||
                StyxWoW.Me.HealthPercent < 70 ||
                StyxWoW.Me.HasAura("Divine Sacrifice"))
                return false;

            return Unit.NearbyFriendlyPlayers.Count(p =>
                       p.IsInMyPartyOrRaid && !p.IsMe && p.IsAlive && p.DistanceSqr <= 30 * 30 && p.HealthPercent < 60) >= 2 ||
                   Group.Healers.Any(h =>
                       h != null && h.IsValid && !h.IsMe && h.IsAlive && h.DistanceSqr <= 30 * 30 && h.HealthPercent < 55);
        }

        private static bool ShouldUseSealOfCommand()
        {
            int requiredTargets = StyxWoW.Me.HasAura("Seal of Command") ? 2 : 3;
            return SpellManager.HasSpell("Seal of Command") &&
                   StyxWoW.Me.ManaPercent >= 35 &&
                   (StyxWoW.Me.CurrentTarget == null || !StyxWoW.Me.CurrentTarget.IsBoss()) &&
                   Unit.NearbyUnfriendlyUnits.Count(u => u.Combat && u.Distance <= 8) >= requiredTargets;
        }

        private static Composite CreateProtSealBehavior()
        {
            return new Throttle(5, new PrioritySelector(
                Spell.BuffSelf("Seal of Wisdom",
                    ret => SpellManager.HasSpell("Seal of Wisdom") && StyxWoW.Me.ManaPercent < 20),
                Spell.BuffSelf("Seal of Command",
                    ret => ShouldUseSealOfCommand()),
                Spell.BuffSelf("Seal of Vengeance",
                    ret => !ShouldUseSealOfCommand() &&
                           SpellManager.HasSpell("Seal of Vengeance") &&
                           !SpellManager.HasSpell("Seal of Corruption") &&
                           (StyxWoW.Me.ManaPercent >= 40 || !StyxWoW.Me.HasAnyAura("Seal of Wisdom", "Seal of Vengeance", "Seal of Righteousness", "Seal of Command"))),
                Spell.BuffSelf("Seal of Corruption",
                    ret => !ShouldUseSealOfCommand() &&
                           SpellManager.HasSpell("Seal of Corruption") &&
                           (StyxWoW.Me.ManaPercent >= 40 || !StyxWoW.Me.HasAnyAura("Seal of Wisdom", "Seal of Corruption", "Seal of Righteousness", "Seal of Command"))),
                Spell.BuffSelf("Seal of Righteousness",
                    ret => !ShouldUseSealOfCommand() &&
                           SpellManager.HasSpell("Seal of Righteousness") &&
                           !SpellManager.HasSpell("Seal of Vengeance") &&
                           !SpellManager.HasSpell("Seal of Corruption") &&
                           (StyxWoW.Me.ManaPercent >= 40 || !StyxWoW.Me.HasAnyAura("Seal of Wisdom", "Seal of Righteousness", "Seal of Command")))
                ));
        }

        private static Composite CreateProtJudgementBehavior()
        {
            return new PrioritySelector(
                Spell.Cast("Judgement of Light",
                    ret => SpellManager.HasSpell("Judgement of Light") &&
                           ((StyxWoW.Me.HealthPercent < 55 && Common.HasHealingProblems()) ||
                            !SpellManager.HasSpell("Judgement of Wisdom"))),
                Spell.Cast("Judgement of Wisdom",
                    ret => SpellManager.HasSpell("Judgement of Wisdom"))
                );
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinCombat()
        {
            return new PrioritySelector(
                ctx => Styx.PartyGrind.SquadContext.IsActive &&
                       StyxWoW.Me.CurrentTarget != null &&
                       StyxWoW.Me.CurrentTarget.IsValid &&
                       StyxWoW.Me.CurrentTarget.IsAlive &&
                       StyxWoW.Me.CurrentTarget.Attackable
                    ? StyxWoW.Me.CurrentTarget
                    : (TankManager.Instance.FirstUnit ?? StyxWoW.Me.CurrentTarget),
                Safers.EnsureTarget(),
                Spell.WaitForCastOrChannel(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                new Decorator(
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.Distance <= Spell.GetMeleeRange(StyxWoW.Me.CurrentTarget) + 1f &&
                           StyxWoW.Me.IsSafelyFacing(StyxWoW.Me.CurrentTarget, 140f),
                    Helpers.Common.CreateAutoAttack(true)),
                new Decorator(
                    ret => !SingularSettings.Instance.DisableAllMovement &&
                           global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled &&
                           StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.IsValid &&
                           StyxWoW.Me.CurrentTarget.IsAlive &&
                           StyxWoW.Me.CurrentTarget.Attackable &&
                           StyxWoW.Me.CurrentTarget.Distance > Spell.GetMeleeApproachRange(StyxWoW.Me.CurrentTarget),
                    new Action(ret =>
                    {
                        Styx.Logic.Pathing.Navigator.MoveTo(StyxWoW.Me.CurrentTarget.Location);
                        return RunStatus.Failure;
                    })),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(
                        Helpers.Common.CreateInterruptSpellCast(ret => (WoWUnit)ret),
                        // WotLK 969 rotation: keep Holy Shield up for block chance + holy damage on block
                        // WotLK Level 60: Righteous Fury must always be up for threat, solo included.
                        Spell.BuffSelf("Righteous Fury"),
                        Spell.BuffSelf("Holy Shield"),
                        Spell.BuffSelf("Sacred Shield", ret => SpellManager.HasSpell("Sacred Shield")),

                        CreateProtSealBehavior(),

                        // Defensive
                        Spell.BuffSelf("Hand of Freedom",
                            ret => StyxWoW.Me.HasAuraWithMechanic(WoWSpellMechanic.Dazed,
                                                                  WoWSpellMechanic.Disoriented,
                                                                  WoWSpellMechanic.Frozen,
                                                                  WoWSpellMechanic.Incapacitated,
                                                                  WoWSpellMechanic.Rooted,
                                                                  WoWSpellMechanic.Slowed,
                                                                  WoWSpellMechanic.Snared)),

                        Spell.BuffSelf("Divine Shield",
                            ret => StyxWoW.Me.CurrentMap.IsBattleground && StyxWoW.Me.HealthPercent <= 20 &&
                                   !Common.HasDefensiveCooldownLockout(StyxWoW.Me)),

                        Spell.Cast("Hand of Reckoning",
                            ret => TankManager.Instance.NeedToTaunt.FirstOrDefault(),
                            ret => SingularSettings.Instance.EnableTaunting && StyxWoW.Me.IsInInstance && !Styx.PartyGrind.SquadContext.IsActive),
                        new Throttle(2, Spell.Cast("Hand of Salvation",
                            ret => GetSalvationTarget(),
                            ret => StyxWoW.Me.IsInInstance && StyxWoW.Me.Combat)),
                        new Throttle(2, Spell.Cast("Hand of Protection",
                            ret => GetHandOfProtectionTarget(),
                            ret => SpellManager.HasSpell("Hand of Protection") && StyxWoW.Me.IsInInstance && StyxWoW.Me.Combat)),
                        new Throttle(2, Spell.Cast("Hand of Sacrifice",
                            ret => GetHandOfSacrificeTarget(),
                            ret => SpellManager.HasSpell("Hand of Sacrifice") && StyxWoW.Me.IsInInstance && StyxWoW.Me.Combat)),
                        new Throttle(2, Spell.BuffSelf("Divine Sacrifice",
                            ret => ShouldCastDivineSacrifice())),

                        Common.CreatePaladinCombatSelfHeal(),
                        Common.CreatePaladinCleanseBehavior(),

                        //Multi target
                        new Decorator(
                            ret => Unit.UnfriendlyUnitsNearTarget(8f).Count() >= 2,
                            new PrioritySelector(
                                Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.ManaPercent < 75 && StyxWoW.Me.HealthPercent > 70),
                                Spell.Cast("Hammer of the Righteous"),
                                Spell.Cast("Consecration", ret => StyxWoW.Me.ManaPercent >= 15 && Unit.NearbyUnfriendlyUnits.Count(u => u.Distance <= 8) >= SingularSettings.Instance.Paladin.ProtConsecrationCount),
                                Spell.Cast("Avenger's Shield", ret => !SingularSettings.Instance.Paladin.AvengersPullOnly &&
                                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.CanUseTankShieldOnTarget(StyxWoW.Me.CurrentTarget)),
                                Spell.Cast("Holy Wrath", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.IsUndeadOrDemon() && u.Distance <= 10)),
                                CreateProtJudgementBehavior(),
                                Spell.Cast("Shield of Righteousness", ret => SpellManager.HasSpell("Shield of Righteousness")),
                                Spell.Cast("Hammer of Wrath", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent <= 20),
                                Spell.Cast("Exorcism",
                                    ret => StyxWoW.Me.CurrentTarget != null &&
                                           (StyxWoW.Me.HasAura("The Art of War") ||
                                            (StyxWoW.Me.CurrentTarget.Distance > Spell.GetMeleeRange(StyxWoW.Me.CurrentTarget) &&
                                             !StyxWoW.Me.IsMoving &&
                                             StyxWoW.Me.ManaPercent > 50))),
                                Spell.Cast("Hammer of Justice", ctx => SingularSettings.Instance.Paladin.StunMobsWhileSolo && !StyxWoW.Me.IsInParty)
                                )),
                        //Single target
                        Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.ManaPercent < 75 && StyxWoW.Me.HealthPercent > 70),
                        Spell.Cast("Shield of Righteousness", ret => SpellManager.HasSpell("Shield of Righteousness")),
                        Spell.Cast("Hammer of the Righteous"),
                        CreateProtJudgementBehavior(),
                        Spell.Cast("Hammer of Wrath", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent <= 20),
                        Spell.Cast("Consecration",
                            ret => StyxWoW.Me.CurrentTarget != null &&
                                   StyxWoW.Me.CurrentTarget.Distance <= 8 &&
                                   StyxWoW.Me.ManaPercent > 30 &&
                                   (StyxWoW.Me.CurrentTarget.IsBoss() ||
                                    Unit.NearbyUnfriendlyUnits.Count(u => u.Distance <= 8) >= SingularSettings.Instance.Paladin.ProtConsecrationCount)),
                        Spell.Cast("Avenger's Shield", ret => !SingularSettings.Instance.Paladin.AvengersPullOnly &&
                                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.CanUseTankShieldOnTarget(StyxWoW.Me.CurrentTarget)),
                        Spell.Cast("Holy Wrath", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.IsUndeadOrDemon() && u.Distance <= 10)),
                        Spell.Cast("Exorcism",
                            ret => StyxWoW.Me.CurrentTarget != null &&
                                   (StyxWoW.Me.HasAura("The Art of War") ||
                                    (StyxWoW.Me.CurrentTarget.Distance > Spell.GetMeleeRange(StyxWoW.Me.CurrentTarget) &&
                                     !StyxWoW.Me.IsMoving &&
                                     StyxWoW.Me.ManaPercent > 50))),
                        Spell.Cast("Hammer of Justice", ret => SingularSettings.Instance.Paladin.StunMobsWhileSolo && !StyxWoW.Me.IsInParty)
                        )),
                Movement.CreateMoveToMeleeBehavior(true));
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Pull)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinPull()
        {
            return
                new PrioritySelector(
                    Safers.EnsureTarget(),
                    Spell.WaitForCastOrChannel(),
                    Movement.CreateMoveToLosBehavior(),
                    Movement.CreateFaceTargetBehavior(),
                    Helpers.Common.CreateAutoAttack(true),
                    new Decorator(
                        ret => !Spell.IsGlobalCooldown(),
                        new PrioritySelector(
                            Spell.Cast("Avenger's Shield"),
                            Spell.Cast("Hand of Reckoning", ret => !SpellManager.HasSpell("Avenger's Shield")),
                            Spell.Cast("Judgement of Wisdom", ret => SpellManager.HasSpell("Judgement of Wisdom")),
                            Spell.Cast("Judgement of Light", ret => !SpellManager.HasSpell("Judgement of Wisdom") && SpellManager.HasSpell("Judgement of Light")))),
                    // Use dynamic melee range so we always close into actual weapon swing distance.
                    Movement.CreateMoveToMeleeBehavior(true)
                    );
        }

        private static long _lastTankDefDiagMs;

        private static void LogTankDefensiveDiagnostic()
        {
            var me = StyxWoW.Me;
            if (me == null || !me.Combat || me.HealthPercent > 45.0)
                return;

            long now = System.Environment.TickCount64;
            if (now - _lastTankDefDiagMs < 3000L)
                return;

            _lastTankDefDiagMs = now;
            bool forbearance = Common.HasForbearanceLockout(me);
            bool defLockout = Common.HasDefensiveCooldownLockout(me);
            bool awLockout = me.HasAura(61987);
            bool hasLoh = SpellManager.HasSpell("Lay on Hands");
            WoWSpell lohSpell = hasLoh ? SpellManager.GetSpellByName("Lay on Hands") : null;
            bool lohCan = hasLoh && SpellManager.CanCast("Lay on Hands", me, false, false);
            bool hasDp = SpellManager.HasSpell("Divine Protection");
            WoWSpell dpSpell = hasDp ? SpellManager.GetSpellByName("Divine Protection") : null;
            bool dpCan = hasDp && SpellManager.CanCast("Divine Protection", me, false, false);
            Styx.Helpers.Logging.WriteDebug(
                "[Prot Def Diag] hp={0:F0} forbearance={1} defLockout={2} awLockout={3} lohHas={4} lohCfg={5} lohCan={6} lohReady={7} lohCdMs={8:F0} dpHas={9} dpCfg={10} dpCan={11} dpReady={12} dpCdMs={13:F0}",
                me.HealthPercent,
                forbearance,
                defLockout,
                awLockout,
                hasLoh,
                SingularSettings.Instance.Paladin.LayOnHandsHealth,
                lohCan,
                lohCan && !forbearance,
                lohSpell?.CooldownTimeLeft.TotalMilliseconds ?? -1.0,
                hasDp,
                SingularSettings.Instance.Paladin.DivineProtectionHealthProt,
                dpCan,
                dpCan && !defLockout,
                dpSpell?.CooldownTimeLeft.TotalMilliseconds ?? -1.0);
        }

        private static bool ShouldDeferDivineProtectionForLayOnHands(WoWUnit me) =>
            me != null &&
            me.HealthPercent <= SingularSettings.Instance.Paladin.LayOnHandsHealth &&
            !Common.HasForbearanceLockout(me) &&
            SpellManager.HasSpell("Lay on Hands") &&
            SpellManager.CanCast("Lay on Hands", me, false, false);

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.CombatBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinCombatBuffs()
        {
            return
                new PrioritySelector(
                    new Action(ret =>
                    {
                        LogTankDefensiveDiagnostic();
                        return RunStatus.Failure;
                    }),
                    Spell.Cast(
                        "Hand of Reckoning",
                        ret => TankManager.Instance.NeedToTaunt.FirstOrDefault(),
                        ret => SingularSettings.Instance.EnableTaunting && !Styx.PartyGrind.SquadContext.IsActive && TankManager.Instance.NeedToTaunt.Count != 0),
                    // WotLK Level 60: Avenging Wrath is a level 70 trainer ability — guarded, used again from 70.
                    Spell.BuffSelf("Avenging Wrath",
                        ret => SpellManager.HasSpell("Avenging Wrath") &&
                               !(StyxWoW.Me.IsInInstance && Styx.PartyGrind.SquadContext.IsDungeonModeActive) &&
                               !Common.HasDefensiveCooldownLockout(StyxWoW.Me) &&
                               StyxWoW.Me.HealthPercent >= 75 &&
                               StyxWoW.Me.CurrentTarget != null &&
                               StyxWoW.Me.CurrentTarget.IsBoss() &&
                               (!StyxWoW.Me.IsInParty ||
                                Group.Healers.Any(p => p != null && p.IsValid && p.IsAlive && !p.IsMe && p.HealthPercent >= 50))),
                    // WotLK: Ardent Defender is a passive talent, not an active cooldown (became active in Cata)
                    new Throttle(2, Spell.BuffSelf(
                        "Divine Protection",
                        ret => StyxWoW.Me.HealthPercent <= System.Math.Min(SingularSettings.Instance.Paladin.DivineProtectionHealthProt, 50) &&
                               !Common.HasDefensiveCooldownLockout(StyxWoW.Me) &&
                               !ShouldDeferDivineProtectionForLayOnHands(StyxWoW.Me)))
                    );
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.PullBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinPullBuffs()
        {
            return
                new PrioritySelector(
                    // WotLK Level 60: Divine Plea needs level 71 — guarded.
                    Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.HealthPercent > 70)
                    );
        }
    }
}
