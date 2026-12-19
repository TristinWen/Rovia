using System.ComponentModel;
using System.Diagnostics;

namespace Rovia.Backends;

/// <summary>Captures creation time from the child we started, never by looking up a potentially recycled PID.</summary>
internal static class BackendProcessIdentity
{
    public static long? CaptureStartedUtcTicks(Process child)
    {
        try { return child.StartTime.ToUniversalTime().Ticks; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or
                                      UnauthorizedAccessException or NotSupportedException or IOException)
        {
            // An unverified process can run, but later crash recovery must leave it alone.
            return null;
        }
    }
}
