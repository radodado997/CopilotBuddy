using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWCache;
using Styx.WoWInternals.WoWObjects;

namespace Singular.Managers
{
    public enum PetType
    {
        // These are CreatureFamily IDs. See 'CurrentPet' for usage.
        None = 0,
        Imp = 23,
        Felguard = 29,
        Voidwalker = 16,
        Felhunter = 15,
        Succubus = 17,
    }

    internal class PetManager
    {
        private static readonly WaitTimer CallPetTimer = WaitTimer.OneSecond;
        private const long PetSpellAttemptThrottleMs = 1500L;

        private static ulong _petGuid;
        private static bool _petDungeonGuardActive;
        internal static readonly List<WoWPetSpell> PetSpells = new List<WoWPetSpell>();
        private static readonly Dictionary<string, long> PetSpellAttemptUntilMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        static PetManager()
        {
            // NOTE: This is a bit hackish. This fires VERY OFTEN in major cities. But should prevent us from summoning right after dismounting.
            // Lua.Events.AttachEvent("COMPANION_UPDATE", (s, e) => CallPetTimer.Reset());
            // Note: To be changed to OnDismount with new release
            Mount.OnDismount += (s, e) =>
                    {
                        // Check if player has a pet class (Hunter/Warlock) or has an active pet
                        if (StyxWoW.Me.Class == WoWClass.Hunter || StyxWoW.Me.Class == WoWClass.Warlock || StyxWoW.Me.HasPet)
                        {
                            PetTimer.Reset();
                        }
                    };
        }

        public static PetType CurrentPetType
        {
            get
            {
                WoWUnit myPet = StyxWoW.Me.Pet;
                if (myPet == null)
                {
                    return PetType.None;
                }
                WoWCache.CreatureCacheEntry c;
                myPet.GetCachedInfo(out c);
                return (PetType)c.FamilyID;
            }
        }

        public static bool HavePet { get { return StyxWoW.Me.GotAlivePet; } }

        public static string WantedPet { get; set; }

        public static readonly WaitTimer PetTimer = new WaitTimer(TimeSpan.FromSeconds(2));

        private static bool _wasMounted;
        internal static void Pulse()
        {
            if (!StyxWoW.Me.GotAlivePet)
            {
                _petGuid = 0;
                PetSpells.Clear();
                PetSpellAttemptUntilMs.Clear();
                return;
            }

            if (StyxWoW.Me.Mounted)
            {
                _wasMounted = true;
            }

            if (_wasMounted && !StyxWoW.Me.Mounted)
            {
                _wasMounted = false;
                PetTimer.Reset();
            }

            bool dungeonGuardActive = CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.Active;
            if (StyxWoW.Me.Pet != null && (_petGuid != StyxWoW.Me.Pet.Guid || _petDungeonGuardActive != dungeonGuardActive))
            {
                _petGuid = StyxWoW.Me.Pet.Guid;
                _petDungeonGuardActive = dungeonGuardActive;
                PetSpells.Clear();
                PetSpellAttemptUntilMs.Clear();
                // Cache the list. yea yea, we should just copy it, but I'd rather have shallow copies of each object, rather than a copy of the list.
                PetSpells.AddRange(StyxWoW.Me.PetSpells);
                PetTimer.Reset();
            }
        }

        private static bool IsPetSpellOnCooldown(WoWPetSpell petAction)
        {
            if (petAction.Spell == null || petAction.Spell.Cooldown)
                return true;

            if (petAction.ActionBarIndex < 0)
                return false;

            return Lua.GetReturnVal<int>(
                string.Format("local s,d=GetPetActionCooldown({0}); if not s or not d or d<=0 then return 0 end; return (s+d-GetTime())>0.05 and 1 or 0", petAction.ActionBarIndex + 1),
                0) == 1;
        }

        public static bool CanCastPetAction(string action)
        {
            if (!CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowPetAreaAction(action))
                return false;
            WoWPetSpell petAction = PetSpells.FirstOrDefault(p => p.ToString() == action);
            if (petAction == null)
                return false;
            if (CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.Active &&
                (petAction.SpellType == WoWPetSpell.PetSpellType.Action || petAction.SpellType == WoWPetSpell.PetSpellType.Stance))
                return true;
            if (string.IsNullOrEmpty(action))
                return false;
            if (PetSpellAttemptUntilMs.TryGetValue(action, out long untilMs) && Environment.TickCount64 < untilMs)
                return false;
            return !IsPetSpellOnCooldown(petAction);
        }

        public static void CastPetAction(string action)
        {
            if (CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.Active)
            {
                if (!CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowPetAreaAction(action))
                    return;
                var target = StyxWoW.Me.CurrentTarget;
                if (string.Equals(action, "Attack", StringComparison.OrdinalIgnoreCase))
                {
                    if (target != null && CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.CanAttack(target))
                        WoWPetControl.Attack(target);
                    return;
                }
                if (!WoWPetControl.IsControlOrWithdrawalAction(action) &&
                    target != null && target.Attackable && !target.IsFriendly &&
                    !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.CanAttack(target))
                    return;
            }
            var spell = PetSpells.FirstOrDefault(p => p.ToString() == action);
            if (spell == null)
                return;

            Logger.Write(string.Format("[Pet] Casting {0}", action));
            if (spell.SpellType == WoWPetSpell.PetSpellType.Spell)
                PetSpellAttemptUntilMs[action] = Environment.TickCount64 + PetSpellAttemptThrottleMs;
            Lua.DoString("CastPetAction({0})", spell.ActionBarIndex + 1);
        }

        public static void CastPetAction(string action, WoWUnit on)
        {
            if (CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.Active)
            {
                if (!CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowPetAreaAction(action))
                    return;
                if (string.Equals(action, "Attack", StringComparison.OrdinalIgnoreCase))
                {
                    if (on != null && on.IsValid && CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.CanAttack(on))
                        WoWPetControl.Attack(on);
                    return;
                }
                var guardedSpell = PetSpells.FirstOrDefault(p => p.ToString() == action);
                if (guardedSpell == null)
                    return;
                if (guardedSpell.SpellType == WoWPetSpell.PetSpellType.Stance ||
                    (guardedSpell.SpellType == WoWPetSpell.PetSpellType.Action && guardedSpell.Action != WoWPetSpell.PetAction.Attack))
                {
                    CastPetAction(action);
                    return;
                }
                if (on == null || !on.IsValid || (on.Attackable && !on.IsFriendly &&
                    !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.CanAttack(on)))
                    return;
                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    if (StyxWoW.Me.CurrentTargetGuid != on.Guid ||
                        Lua.GetReturnVal<ulong>("return UnitGUID('target') or '0x0'", 0) != on.Guid)
                        return;
                    Logger.Write(string.Format("[Pet] Casting {0} on {1}", action, on.SafeName()));
                    if (guardedSpell.SpellType == WoWPetSpell.PetSpellType.Spell)
                        PetSpellAttemptUntilMs[action] = Environment.TickCount64 + PetSpellAttemptThrottleMs;
                    Lua.DoString($"if string.upper(UnitGUID('target') or '') == '0X{on.Guid:X16}' then CastPetAction({guardedSpell.ActionBarIndex + 1}, 'target') end");
                }
                return;
            }
            var spell = PetSpells.FirstOrDefault(p => p.ToString() == action);
            if (spell == null)
                return;

            Logger.Write(string.Format("[Pet] Casting {0} on {1}", action, on.SafeName()));
            if (spell.SpellType == WoWPetSpell.PetSpellType.Spell)
                PetSpellAttemptUntilMs[action] = Environment.TickCount64 + PetSpellAttemptThrottleMs;
            StyxWoW.Me.SetFocus(on);
            Lua.DoString("CastPetAction({0}, 'focus')", spell.ActionBarIndex + 1);
            StyxWoW.Me.SetFocus(0);
        }

        //public static void EnableActionAutocast(string action)
        //{
        //    var spell = PetSpells.FirstOrDefault(p => p.ToString() == action);
        //    if (spell == null)
        //        return;

        //    var index = spell.ActionBarIndex + 1;
        //    Logger.Write("[Pet] Enabling autocast for {0}", action, index);
        //    Lua.DoString("local index = " + index + " if not select(6, GetPetActionInfo(index)) then TogglePetAutocast(index) end");
        //}

        /// <summary>
        ///   Calls a pet by name, if applicable.
        /// </summary>
        /// <remarks>
        ///   Created 2/7/2011.
        /// </remarks>
        /// <param name = "petName">Name of the pet. This parameter is ignored for mages. Warlocks should pass only the name of the pet. Hunters should pass which pet (1, 2, etc)</param>
        /// <returns>true if it succeeds, false if it fails.</returns>
        public static bool CallPet(string petName)
        {
            if (!CallPetTimer.IsFinished)
            {
                return false;
            }

            switch (StyxWoW.Me.Class)
            {
                case WoWClass.Warlock:
                    if (SpellManager.CanCast("Summon " + petName))
                    {
                        Logger.Write(string.Format("[Pet] Calling out my {0}", petName));
                        bool result = SpellManager.Cast("Summon " + petName);
                        //if (result)
                        //    StyxWoW.SleepForLagDuration();
                        return result;
                    }
                    break;

                case WoWClass.Mage:
                    if (SpellManager.CanCast("Summon Water Elemental"))
                    {
                        Logger.Write("[Pet] Calling out Water Elemental");
                        bool result = SpellManager.Cast("Summon Water Elemental");
                        //if (result)   - All calls to this method are now placed in a sequence that uses WaitContinue 
                        //    StyxWoW.SleepForLagDuration();
                        return result;
                    }
                    break;

                case WoWClass.Hunter:
                    // WotLK: Only one "Call Pet" spell exists (no numbered variants like Cata's "Call Pet 1/2/3")
                    if (SpellManager.CanCast("Call Pet"))
                    {
                        if (!StyxWoW.Me.GotAlivePet)
                        {
                            Logger.Write("[Pet] Calling out pet");
                            bool result = SpellManager.Cast("Call Pet");
                            //if (result)
                            //    StyxWoW.SleepForLagDuration();
                            return result;
                        }
                    }
                    break;
            }
            return false;
        }
    }
}