namespace Styx.WoWInternals.WoWObjects
{
    // The unit IDs used here come from WoWUnit.GetLuaUnitId (player/target/focus).
    internal static class CastInfoLua
    {
        internal static string Interruptible(string unitId) =>
            $"local n,_,_,_,_,_,_,_,blocked = UnitCastingInfo('{unitId}'); if n and not blocked then return 1 else return 0 end";

        internal static string CastTimeLeft(string unitId) =>
            $"local _,_,_,_,_,endTime = UnitCastingInfo('{unitId}'); if endTime then return (endTime/1000) - GetTime() else return 0 end";

        internal static string ChannelTimeLeft(string unitId) =>
            $"local _,_,_,_,_,endTime = UnitChannelInfo('{unitId}'); if endTime then return (endTime/1000) - GetTime() else return 0 end";
    }
}
