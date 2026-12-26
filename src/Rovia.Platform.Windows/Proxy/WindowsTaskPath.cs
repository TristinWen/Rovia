using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Rovia.Runtime.Tasks;

namespace Rovia.Platform.Windows.Proxy;

/// <summary>Samples established Windows TCP peers of a live child and its identifiable descendants.</summary>
public static class WindowsTaskPath
{
    private const int ConnectionsByPid = 4;
    private const int MaxProcesses = 128;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint id);

    // PROCESSENTRY32W includes a pointer-sized default heap ID and MAX_PATH UTF-16 characters.
    // Use a blittable layout to avoid marshalling names we never read.
    [StructLayout(LayoutKind.Sequential, Size = 260 * 2)]
    private struct FileNameBuffer { }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessEntry
    {
        public int Size, Usage, Id;
        public nuint DefaultHeap;
        public int ModuleId, Threads, Parent, Priority, Flags;
        public FileNameBuffer FileName;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    // Use query-only handles. Process.WorkingSet64 can cause a system-wide process query per PID.
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeProcessHandle OpenProcess(uint rights, bool inherit, int id);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    /// <summary>PROCESS_MEMORY_COUNTERS uses pointer-width sizes on both supported Windows architectures.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size, PageFaults;
        public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, PageFile, PeakPageFile;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle handle, out MemoryCounters counters, int size);

    private static long StartTime(int id, out long cpu, out long bytes, bool measure = false)
    {
        const uint queryLimitedInformation = 0x1000, synchronize = 0x100000, waitTimeout = 258;
        cpu = bytes = 0;
        using var handle = OpenProcess(queryLimitedInformation | synchronize, false, id);
        if (handle.IsInvalid || !GetProcessTimes(handle, out long created, out _, out long kernel, out long user) ||
            WaitForSingleObject(handle, 0) != waitTimeout) return 0;
        if (measure)
        {
            cpu = (kernel + user) / TimeSpan.TicksPerMillisecond;
            if (K32GetProcessMemoryInfo(handle, out var memory, Marshal.SizeOf<MemoryCounters>()))
                bytes = (long)memory.WorkingSet;
        }
        return DateTime.FromFileTimeUtc(created).Ticks;
    }

    public static TaskPathSample? Sample(TaskRoute route)
    {
        if (!OperatingSystem.IsWindows() || route.Child is null || route.Port is < 1 or > 65535) return null;
        try
        {
            if (route.Child.StartedUtcTicks <= 0 || StartTime(route.Child.Id, out _, out _) != route.Child.StartedUtcTicks) return null;
            var tree = ReadTree(route.Child);
            using var ipv4 = WindowsLoopbackListener.ReadTable(AddressFamily.InterNetwork, ConnectionsByPid);
            if (ipv4 is null) return null;
            using var ipv6 = Socket.OSSupportsIPv6
                ? WindowsLoopbackListener.ReadTable(AddressFamily.InterNetworkV6, ConnectionsByPid) : null;
            if (Socket.OSSupportsIPv6 && ipv6 is null) return null;
            long bytes = 0, cpu = 0;
            HashSet<int> live = [];
            foreach (var identity in tree)
            {
                // Reopen after reading both TCP tables to exclude recycled PIDs.
                long ticks = StartTime(identity.Id, out long usedCpu, out long workingSet, measure: true);
                if (ticks != identity.StartedUtcTicks) continue;
                live.Add(identity.Id);
                bytes += workingSet;
                cpu += usedCpu;
            }
            if (!live.Contains(route.Child.Id)) return null;
            return Classify(route.Port, live, ipv4.Data, ipv6 is null ? [0, 0, 0, 0] : ipv6.Data)
                with { WorkingSetBytes = bytes, CpuMs = cpu };
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or IOException or DllNotFoundException or
            EntryPointNotFoundException)
        {
            return null;
        }
    }

    // Pool only storage. Every observation takes a fresh process snapshot.
    private static List<TaskProcess> ReadTree(TaskProcess root)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        ProcessEntry entry = new() { Size = Marshal.SizeOf<ProcessEntry>() };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref entry)) return [root];
        var pool = ArrayPool<(int Id, int Parent)>.Shared;
        var rows = pool.Rent(512);
        try
        {
            int count = 0;
            do
            {
                if (count == rows.Length)
                {
                    var larger = pool.Rent(count * 2);
                    rows.CopyTo(larger, 0);
                    pool.Return(rows, clearArray: true);
                    rows = larger;
                }
                rows[count++] = (entry.Id, entry.Parent);
            }
            while (Process32NextW(snapshot, ref entry));
            return Descendants(root, rows.AsSpan(0, count), static id => StartTime(id, out _, out _));
        }
        finally { pool.Return(rows, clearArray: true); }
    }

    internal static List<TaskProcess> Descendants(TaskProcess root, ReadOnlySpan<(int Id, int Parent)> rows,
        Func<int, long> startedAt)
    {
        List<TaskProcess> tree = [root];
        HashSet<int> seen = [root.Id];
        for (int index = 0; index < tree.Count; index++)
        {
            TaskProcess parent = tree[index];
            foreach (var (id, parentId) in rows)
            {
                if (tree.Count >= MaxProcesses) return tree;
                if (parentId != parent.Id || !seen.Add(id)) continue;
                var started = startedAt(id);
                if (started >= parent.StartedUtcTicks) tree.Add(new TaskProcess(id, started));
            }
        }
        return tree;
    }

    internal static TaskPathSample Classify(int port, HashSet<int> live, ReadOnlySpan<byte> v4, ReadOnlySpan<byte> v6)
    {
        bool expected = false, other = false, remote = false;
        void Scan(ReadOnlySpan<byte> table, bool ipv6)
        {
            int stride = ipv6 ? 56 : 24;
            if (table.Length < 4) throw new InvalidDataException();
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(table);
            if (count > (table.Length - 4) / stride) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                var row = table.Slice(4 + i * stride, stride);
                if (BinaryPrimitives.ReadInt32LittleEndian(row[(ipv6 ? 48 : 0)..]) != 5 ||
                    !live.Contains(BinaryPrimitives.ReadInt32LittleEndian(row[(stride - 4)..]))) continue;
                IPAddress peer = new(ipv6 ? row.Slice(24, 16) : row.Slice(12, 4));
                if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
                int peerPort = BinaryPrimitives.ReadUInt16BigEndian(row[(ipv6 ? 44 : 16)..]);
                if (peer.Equals(IPAddress.Loopback) && peerPort == port) expected = true;
                else if (IPAddress.IsLoopback(peer)) other = true;
                else remote = true;
            }
        }
        Scan(v4, false);
        Scan(v6, true);
        return new(expected, other, remote, live.Count - 1, 0, 0);
    }
}
