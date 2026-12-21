using System;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.WoWInternals.WoWObjects;

namespace Styx.WoWInternals
{
    public class WoWPetControl
    {
        private static ulong _lastDungeonAttackPet;
        private static ulong _lastDungeonAttackTarget;
        private static long _lastDungeonAttackMs;
        public static bool CanCastAction(WoWPetSpell petAction)
        {
            return petAction != null
                && (petAction.SpellType != WoWPetSpell.PetSpellType.Spell || !(petAction.Spell == null))
                && !StyxWoW.Me.Mounted
                && (petAction.SpellType != WoWPetSpell.PetSpellType.Spell || !petAction.Spell.Cooldown);
        }

        public static void CastAction(WoWPetSpell action, WoWUnit wowUnit = null)
        {
            if (action == null)
                throw new ArgumentNullException("action");
            if (wowUnit != null && !wowUnit.IsValid)
                throw new ArgumentException("The unit passed in is invalid", "wowUnit");

            string actionName = GetActionName(action);
            if (wowUnit == null)
            {
                Logging.WriteDiagnostic("Instructing pet to '{0}'.", actionName);
                Lua.DoString("CastPetAction({0})", action.ActionBarIndex + 1);
            }
            else
            {
                Logging.WriteDiagnostic("Instructing pet to '{0}' on '{1}'.", actionName, wowUnit.Name);
                // WoW 3.3.5a: set focus to current target then cast on focus
                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    Lua.DoString("FocusUnit('target')");
                    Lua.DoString("CastPetAction({0}, 'focus')", action.ActionBarIndex + 1);
                    Lua.DoString("ClearFocus()");
                }
            }
        }

        public static WoWPetSpell FindActionByName(string actionName)
        {
            return StyxWoW.Me.PetSpells.FirstOrDefault(s => GetActionName(s).Equals(actionName, StringComparison.OrdinalIgnoreCase));
        }

        public static string GetActionName(WoWPetSpell action)
        {
            if (action == null)
                throw new ArgumentNullException("action");
            switch (action.SpellType)
            {
                case WoWPetSpell.PetSpellType.Spell:
                    return action.Spell.Name;
                case WoWPetSpell.PetSpellType.Action:
                    return action.Action.ToString();
                case WoWPetSpell.PetSpellType.Stance:
                    return action.Stance.ToString();
                default:
                    return "Unknown";
            }
        }

        public static bool IsActionActive(WoWPetSpell petAction)
        {
            return petAction != null && Lua.GetReturnVal<bool>(string.Format("return GetPetActionInfo({0})", petAction.ActionBarIndex + 1), 4U);
        }

        public static bool IsControlOrWithdrawalAction(string action) =>
            string.Equals(action, "Follow", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Passive", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Wait", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Stay", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Move To", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Dismiss", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "Dismiss Pet", StringComparison.OrdinalIgnoreCase);

        public static bool CanPetBeDismissed
        {
            get { return StyxWoW.Me.GotAlivePet && Lua.GetReturnVal<bool>("return PetCanBeDismissed()", 0U); }
        }

        public static bool DismissPet()
        {
            if (!CanPetBeDismissed)
                return false;

            if (StyxWoW.Me.Class == WoWClass.Hunter)
            {
                if (StyxWoW.Me.IsMoving)
                    WoWMovement.MoveStop();
                SpellManager.Cast("Dismiss Pet");
            }
            else
            {
                Lua.DoString("PetDismiss(); DestroyTotem(1); DestroyTotem(2); DestroyTotem(3); DestroyTotem(4);");
            }
            return true;
        }

        public static void Attack(WoWUnit wowUnit)
        {
            if (wowUnit == null || !wowUnit.IsValid)
                return;
            if (CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.Active)
            {
                if (!StyxWoW.Me.GotAlivePet || !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.CanAttack(wowUnit))
                    return;
                var pet = StyxWoW.Me.Pet;
                if (pet == null || pet.CurrentTargetGuid == wowUnit.Guid)
                    return;
                long now = Environment.TickCount64;
                if (_lastDungeonAttackPet == pet.Guid && _lastDungeonAttackTarget == wowUnit.Guid &&
                    now >= _lastDungeonAttackMs && now - _lastDungeonAttackMs < 750)
                    return;
                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    ulong currentTarget;
                    using (StyxWoW.Memory.TemporaryCacheState(false))
                        currentTarget = StyxWoW.Me.CurrentTargetGuid;
                    if (currentTarget != wowUnit.Guid)
                    {
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AttackBlocked(wowUnit, "owner-target-mismatch");
                        return;
                    }
                    ulong luaTarget = Lua.GetReturnVal<ulong>("return UnitGUID('target') or '0x0'", 0);
                    if (!IsVerifiedPetTarget(wowUnit.Guid, currentTarget, luaTarget))
                    {
                        if (currentTarget == wowUnit.Guid)
                            Styx.Helpers.Logging.WriteDebug("[Dungeon Pet Decision] lua-target-mismatch expected=0X{0:X16} lua=0X{1:X16} mem=0X{2:X16}",
                                wowUnit.Guid, luaTarget, currentTarget);
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AttackBlocked(wowUnit,
                            currentTarget != wowUnit.Guid ? "owner-target-mismatch" : "lua-target-mismatch");
                        return;
                    }
                    CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AttackRequested(wowUnit);
                    Lua.DoString($"if string.upper(UnitGUID('target') or '') == '0X{wowUnit.Guid:X16}' then PetAttack('target') end");
                    _lastDungeonAttackPet = pet.Guid;
                    _lastDungeonAttackTarget = wowUnit.Guid;
                    _lastDungeonAttackMs = now;
                }
                return;
            }
            if (!StyxWoW.Me.GotAlivePet)
                return;
            if (StyxWoW.Me.Pet != null && StyxWoW.Me.Pet.CurrentTarget == wowUnit)
                return;

            var attackAction = StyxWoW.Me.PetSpells.FirstOrDefault(
                s => s.SpellType == WoWPetSpell.PetSpellType.Action && s.Action == WoWPetSpell.PetAction.Attack);
            if (attackAction != null)
                CastAction(attackAction, wowUnit);
        }

        internal static bool IsVerifiedPetTarget(ulong requested, ulong currentTarget, ulong luaTarget) =>
            requested != 0 && requested == currentTarget && requested == luaTarget;

        public static void Follow()
        {
            if (!StyxWoW.Me.GotAlivePet)
                return;

            var followAction = StyxWoW.Me.PetSpells.FirstOrDefault(
                s => s.SpellType == WoWPetSpell.PetSpellType.Action && s.Action == WoWPetSpell.PetAction.Follow);
            if (followAction == null)
                return;

            if ((!IsActionActive(followAction) || (StyxWoW.Me.Pet != null && StyxWoW.Me.Pet.GotTarget)) && CanCastAction(followAction))
                CastAction(followAction);
        }

        public static void SetStance(WoWPetSpell.PetStance stance)
        {
            if (!StyxWoW.Me.GotAlivePet)
                return;

            var stanceAction = StyxWoW.Me.PetSpells.FirstOrDefault(
                s => s.SpellType == WoWPetSpell.PetSpellType.Stance && s.Stance == stance);
            if (stanceAction != null && !IsActionActive(stanceAction) && CanCastAction(stanceAction))
                CastAction(stanceAction);
        }
    }
}
