using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rovia.Platform.Windows.Security;

/// <summary>Contains the dedicated foreground launcher and all descendants in a kill-on-close job.</summary>
public static class WindowsTaskJob
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    // The launcher must keep the sole, non-inheritable handle until process exit. Closing it
    // inside the launcher would terminate the launcher itself before it returns the child code.
    private static SafeFileHandle? _job;

    public static void AttachCurrentLauncher()
    {
        if (!OperatingSystem.IsWindows() || _job is not null)
            return;
        SafeFileHandle job = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid)
                throw new Win32Exception();
            ExtendedLimits limits = new() { Basic = new() { LimitFlags = KillOnJobClose } };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) ||
                !AssignProcessToJobObject(job, GetCurrentProcess()))
                throw new Win32Exception();
            _job = job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations;
        public ulong ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
}
