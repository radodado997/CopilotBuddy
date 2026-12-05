namespace Styx.WoWInternals.WoWObjects
{
    internal static class CastInfoLua
    {
        internal static string Interruptible(string unitId) =>
            $"local n,_,_,_,_,_,_,_,blocked = UnitCastingInfo('{unitId}'); if n then if not blocked then return 1 else return 0 end end; local cn,_,_,_,_,_,_,cblocked = UnitChannelInfo('{unitId}'); if cn and not cblocked then return 1 else return 0 end";

        internal static string CastTimeLeft(string unitId) =>
            $"local _,_,_,_,_,endTime = UnitCastingInfo('{unitId}'); if endTime then return (endTime/1000) - GetTime() else return 0 end";

        internal static string ChannelTimeLeft(string unitId) =>
            $"local _,_,_,_,_,endTime = UnitChannelInfo('{unitId}'); if endTime then return (endTime/1000) - GetTime() else return 0 end";
    }
}
