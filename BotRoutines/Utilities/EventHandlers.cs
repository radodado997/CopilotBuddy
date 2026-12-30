using System;
using System.Collections.Generic;
using Singular.Helpers;
using Singular.Managers;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.POI;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace Singular.Utilities
{
    public static class EventHandlers
    {
        public static void Init()
        {
            InitializeLocalizedValues();

            LastNoPathFailure = DateTime.MinValue;
            LastNoPathTarget = 0;

            // WotLK 3.3.5a: Re-enabled with direct memory reading in LuaEvents
            if (SingularRoutine.CurrentWoWContext != WoWContext.Battlegrounds &&
                !StyxWoW.Me.CurrentMap.IsRaid)
                AttachCombatLogEvent();
        }

        public static DateTime LastNoPathFailure { get; set; }
        public static ulong LastNoPathTarget { get; set; }

        private static string LocalizedNoPathAvailableFailure;

        private static void InitializeLocalizedValues()
        {
            LocalizedNoPathAvailableFailure = GetSymbolicLocalizeValue("SPELL_FAILED_NOPATH");
            if (string.IsNullOrEmpty(LocalizedNoPathAvailableFailure))
                LocalizedNoPathAvailableFailure = "No path available";
        }

        private static string GetSymbolicLocalizeValue(string symbolicName)
        {
            try
            {
                return Lua.GetReturnVal<string>("return " + symbolicName, 0);
            }
            catch
            {
                return null;
            }
        }

        internal static void PlayerOnMapChanged(BotEvents.Player.MapChangedEventArgs args)
        {
            // Since we hooked this in ctor, make sure we are the selected CC
            if (RoutineManager.Current.Name != SingularRoutine.Instance.Name)
                return;

            if (SingularRoutine.CurrentWoWContext == WoWContext.Battlegrounds ||
                StyxWoW.Me.CurrentMap.IsRaid)
                DetachCombatLogEvent();
            else
                AttachCombatLogEvent();

            //Why would we create same behaviors all over ?
            if (SingularRoutine.LastWoWContext == SingularRoutine.CurrentWoWContext)
            {
                return;
            }

            Logger.Write("Context changed. New context: " + SingularRoutine.CurrentWoWContext + ". Rebuilding behaviors.");
            SingularRoutine.Instance.CreateBehaviors();
        }

        private static bool _combatLogAttached;
        private static void AttachCombatLogEvent()
        {
            if (_combatLogAttached)
                return;

            // DO NOT EDIT THIS UNLESS YOU KNOW WHAT YOU'RE DOING!
            // This ensures we only capture certain combat log events, not all of them.
            // This saves on performance, and possible memory leaks. (Leaks due to Lua table issues.)
            Lua.Events.AttachEvent("COMBAT_LOG_EVENT_UNFILTERED", HandleCombatLog);
            if (
                !Lua.Events.AddFilter(
                    "COMBAT_LOG_EVENT_UNFILTERED",
                    "return args[2] == 'SPELL_CAST_SUCCESS' or args[2] == 'SPELL_CAST_FAILED' or args[2] == 'SPELL_AURA_APPLIED' or args[2] == 'SPELL_MISSED' or args[2] == 'RANGE_MISSED' or args[2] =='SWING_MISSED'"))
            {
                Logger.Write("ERROR: Could not add combat log event filter! - Performance may be horrible, and things may not work properly!");
            }

            Logger.WriteDebug("Attached combat log");
            _combatLogAttached = true;
        }

        private static void DetachCombatLogEvent()
        {
            if (!_combatLogAttached)
                return;

            Logger.WriteDebug("Detached combat log");
            Lua.Events.DetachEvent("COMBAT_LOG_EVENT_UNFILTERED", HandleCombatLog);
            _combatLogAttached = false;
        }

        private static readonly HashSet<int> ControlImmunityIgnoredSpellIds = new HashSet<int>
        {
            44572,
            122, 865, 6131, 10230, 27088, 42917,
            33395,
            853, 5588, 5589, 10308,
            6789, 17925, 17926, 27223, 47859, 47860,
            8122, 8124, 10888, 10890,
            5782, 6213, 6215,
            118, 12824, 12825, 12826, 28271, 28272, 61305, 61721, 61780,
            339, 1062, 5195, 5196, 9852, 9853, 26989, 53308,
            33786,
            9484, 9485, 10955,
            710, 18647,
            2637, 18657, 18658,
            20066,
            6770, 2070, 11297, 51724,
            408, 8643,
            1833,
            5246,
            45524,
            51514,
            19503,
            15487,
            2139
        };

        private static readonly HashSet<string> ControlImmunityIgnoredSpellNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Deep Freeze",
            "Frost Nova",
            "Freeze",
            "Hammer of Justice",
            "Psychic Scream",
            "Fear",
            "Polymorph",
            "Entangling Roots",
            "Cyclone",
            "Shackle Undead",
            "Banish",
            "Hibernate",
            "Repentance",
            "Sap",
            "Kidney Shot",
            "Cheap Shot",
            "Intimidating Shout",
            "Chains of Ice",
            "Hex",
            "Scatter Shot",
            "Silence",
            "Counterspell"
        };

        internal static bool ShouldRecordSpellSchoolImmunity(int spellId, string spellName)
        {
            if (spellId > 0 && ControlImmunityIgnoredSpellIds.Contains(spellId))
                return false;
            if (!string.IsNullOrEmpty(spellName) && ControlImmunityIgnoredSpellNames.Contains(spellName))
                return false;
            return true;
        }

        private static void HandleCombatLog(object sender, LuaEventArgs args)
        {
            var e = new CombatLogEventArgs(args.EventName, args.FireTimeStamp, args.Args);
            //Logger.WriteDebug("[CombatLog] " + e.Event + " - " + e.SourceName + " - " + e.SpellName);
            switch (e.Event)
            {
                case "SPELL_AURA_APPLIED":
                case "SPELL_CAST_SUCCESS":
                    if (e.SourceGuid != StyxWoW.Me.Guid)
                    {
                        return;
                    }

                    // Update the last spell we cast. So certain classes can 'switch' their logic around.
                    Spell.LastSpellCast = e.SpellName;
                    //Logger.WriteDebug("Successfully cast " + Spell.LastSpellCast);

                    // Force a wait for all summoned minions. This prevents double-casting it.
                    if (SingularRoutine.MyClass == WoWClass.Warlock && e.SpellName.StartsWith("Summon "))
                    {
                        StyxWoW.SleepForLagDuration();
                    }
                    break;

                case "SPELL_CAST_FAILED":
                    if (e.SourceGuid != StyxWoW.Me.Guid || e.Args.Length <= 11 || e.Args[11] == null)
                    {
                        return;
                    }

                    if (e.Args[11].ToString() == LocalizedNoPathAvailableFailure)
                    {
                        LastNoPathFailure = DateTime.Now;
                        LastNoPathTarget = StyxWoW.Me.CurrentTargetGuid;
                        Logger.WriteDebug("Cast failed due to no path available to current target");
                    }
                    break;

                case "SPELL_MISSED":
                case "RANGE_MISSED":
                case "SWING_MISSED":
                    if (e.Event == "SWING_MISSED" || e.Args.Length <= 11 || e.Args[11] == null)
                        return;

                    if (e.Args[11].ToString() == "EVADE")
                    {
                        if (StyxWoW.Me.CurrentTargetGuid == e.DestGuid)
                        {
                            StyxWoW.Me.ClearTarget();
                        }

                        if (!Blacklist.Contains(e.DestGuid))
                        {
                            Logger.Write("Mob is evading. Blacklisting it!");
                            Blacklist.Add(e.DestGuid, TimeSpan.FromMinutes(30));
                            BotPoi.Clear("Blacklisting evading mob");
                            StyxWoW.SleepForLagDuration();
                        }
                    }
                    else if (e.Args[11].ToString() == "IMMUNE")
                    {
                        WoWUnit unit = e.DestUnit;
                        if (unit != null && !unit.IsPlayer && !unit.PlayerControlled && unit.ControllingPlayer == null && !unit.IsFriendly &&
                            unit.Entry != 26793 &&
                            unit.Entry != 26763 &&
                            !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.HasTemporarySpellImmunityAura(unit) &&
                            ShouldRecordSpellSchoolImmunity(e.SpellId, e.SpellName))
                        {
                            Logger.WriteDebug("{0} is immune to {1} spell school", unit.Name,e.SpellSchool);
                            SpellImmunityManager.Add(unit.Entry, e.SpellSchool);
                        }
                    }
                    break;
            }
        }
    }
}
