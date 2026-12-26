using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using Rovia.Core.Models;

namespace Rovia.Platform.Windows.Proxy;

/// <summary>Confirms the server side of this particular established TCP pair before task bytes can cross.</summary>
public static class WindowsTaskPathGuard
{
    public static bool Verify(BackendStatus expected, int sourcePort)
    {
        if (!OperatingSystem.IsWindows() || sourcePort is < 1 or > 65535 ||
            expected is not { IsRunning: true, ProcessId: > 0, ProcessStartedUtcTicks: > 0,
                LocalEndpoint: { Host: "127.0.0.1", Port: > 0 } } || sourcePort == expected.LocalEndpoint.Port)
            return false;
        try
        {
            using var owner = Process.GetProcessById(expected.ProcessId.Value);
            if (owner.StartTime.ToUniversalTime().Ticks != expected.ProcessStartedUtcTicks) return false;
            // One IPv4 connection-table read, without enumerating the process tree or sending data.
            using var table = WindowsLoopbackListener.ReadTable(AddressFamily.InterNetwork, 4);
            return table != null && Owns(table.Data, expected.LocalEndpoint.Port, sourcePort, owner.Id) && !owner.HasExited;
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or IOException or DllNotFoundException or
            EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static bool Owns(ReadOnlySpan<byte> table, int listenerPort, int sourcePort, int expectedPid)
    {
        const int stride = 24;
        if (table.Length < 4) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        if (count > (table.Length - 4) / stride) return false;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * stride, stride);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != listenerPort ||
                BinaryPrimitives.ReadUInt16BigEndian(row[16..]) != sourcePort ||
                BinaryPrimitives.ReadUInt32BigEndian(row[4..]) != 0x7f000001 ||
                BinaryPrimitives.ReadUInt32BigEndian(row[12..]) != 0x7f000001) continue;
            if (found || BinaryPrimitives.ReadInt32LittleEndian(row) != 5 ||
                BinaryPrimitives.ReadInt32LittleEndian(row[20..]) != expectedPid) return false;
            found = true;
        }
        return found;
    }
}
