using System;

namespace Styx.Helpers
{
    internal static class DiagnosticLog
    {
        internal static void TryWrite(Action write)
        {
            try
            {
                write();
            }
            catch
            {
            }
        }
    }
}
