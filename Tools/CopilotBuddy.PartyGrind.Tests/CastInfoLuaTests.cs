using Styx.WoWInternals.WoWObjects;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class CastInfoLuaTests
    {
        // WotLK's CastingBarFrame consumes castID in slot 8 and notInterruptible in slot 9.
        [Fact]
        public void InterruptibilityReadsTheNinthSlotAndRequiresACast()
        {
            Assert.Equal("local n,_,_,_,_,_,_,_,blocked = UnitCastingInfo('target'); if n and not blocked then return 1 else return 0 end",
                CastInfoLua.Interruptible("target"));
        }

        [Fact]
        public void CastAndChannelUseTheSixthSlotForEndTime()
        {
            Assert.Equal("local _,_,_,_,_,endTime = UnitCastingInfo('player'); if endTime then return (endTime/1000) - GetTime() else return 0 end",
                CastInfoLua.CastTimeLeft("player"));
            Assert.Equal("local _,_,_,_,_,endTime = UnitChannelInfo('focus'); if endTime then return (endTime/1000) - GetTime() else return 0 end",
                CastInfoLua.ChannelTimeLeft("focus"));
        }
    }
}
