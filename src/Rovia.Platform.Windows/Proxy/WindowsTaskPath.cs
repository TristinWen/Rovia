using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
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

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, [In, Out] byte[] entry);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, [In, Out] byte[] entry);

    public static TaskPathSample? Sample(TaskRoute route)
    {
        if (!OperatingSystem.IsWindows() || route.Child is null || route.Port is < 1 or > 65535) return null;
        try
        {
            using Process? child = route.Child.Open();
            if (child is null) return null;
            var tree = ReadTree(route.Child);
            var ipv4 = WindowsLoopbackListener.ReadTable(AddressFamily.InterNetwork, ConnectionsByPid);
            var ipv6 = Socket.OSSupportsIPv6
                ? WindowsLoopbackListener.ReadTable(AddressFamily.InterNetworkV6, ConnectionsByPid) : new byte[4];
            if (ipv4 is null || ipv6 is null || child.HasExited) return null;
            long bytes = 0, cpu = 0;
            HashSet<int> live = [];
            foreach (var identity in tree)
            {
                try
                {
                    // Reopen after reading both TCP tables to exclude recycled PIDs.
                    using var process = identity.Open();
                    if (process is null) continue;
                    live.Add(identity.Id);
                    bytes += process.WorkingSet64;
                    cpu += (long)process.TotalProcessorTime.TotalMilliseconds;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            }
            if (!live.Contains(route.Child.Id)) return null;
            return Classify(route.Port, live, ipv4, ipv6) with { WorkingSetBytes = bytes, CpuMs = cpu };
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or IOException or DllNotFoundException or
            EntryPointNotFoundException)
        {
            return null;
        }
    }

    // PROCESSENTRY32W contains a pointer-sized default heap ID before the parent PID.
    // Use one buffer, retaining only the integers needed for the ancestry walk.
    private static List<TaskProcess> ReadTree(TaskProcess root)
    {
        List<TaskProcess> tree = [root];
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return tree;
        var entry = new byte[IntPtr.Size == 8 ? 568 : 556];
        BinaryPrimitives.WriteInt32LittleEndian(entry, entry.Length);
        if (!Process32FirstW(snapshot, entry)) return tree;
        Dictionary<int, List<int>> children = [];
        do
        {
            int parent = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(IntPtr.Size == 8 ? 32 : 24));
            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8)));
        }
        while (Process32NextW(snapshot, entry));

        HashSet<int> seen = [root.Id];
        for (int index = 0; index < tree.Count; index++)
        {
            TaskProcess parent = tree[index];
            if (!children.TryGetValue(parent.Id, out var list)) continue;
            foreach (int id in list)
            {
                if (tree.Count >= MaxProcesses) return tree;
                if (!seen.Add(id)) continue;
                try
                {
                    if (TaskProcess.Capture(id) is { } child && child.StartedUtcTicks >= parent.StartedUtcTicks)
                        tree.Add(child);
                }
                catch (Win32Exception) { }
            }
        }
        return tree;
    }

    internal static TaskPathSample Classify(int port, HashSet<int> live, byte[] v4, byte[] v6)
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
