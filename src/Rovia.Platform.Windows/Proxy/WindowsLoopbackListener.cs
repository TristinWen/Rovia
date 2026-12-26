using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Rovia.Platform.Windows.Proxy;

/// <summary>Identifies an exact IPv4 loopback listener without connecting to it.</summary>
public static class WindowsLoopbackListener
{
    private const int OwnerPidListener = 3;
    private const uint InsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, bool sort,
        AddressFamily family, int tableClass, uint reserved);

    public static (int ProcessId, long StartedUtcTicks)? GetOwner(int port)
    {
        if (!OperatingSystem.IsWindows() || port is < 1 or > 65535) return null;
        try
        {
            if (ReadOwner(port) is not int pid) return null;
            using Process process = Process.GetProcessById(pid);
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            // The listener could have closed or moved while opening the process.
            if (ticks <= 0 || ReadOwner(port) != pid || process.HasExited) return null;
            return (pid, ticks);
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or IOException or DllNotFoundException or
            EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static int? ReadOwner(int port)
    {
        using var ipv4 = ReadTable(AddressFamily.InterNetwork);
        if (ipv4 is null) return null;
        using var ipv6 = Socket.OSSupportsIPv6 ? ReadTable(AddressFamily.InterNetworkV6) : null;
        if (Socket.OSSupportsIPv6 && ipv6 is null) return null;
        return FindOwner(port, ipv4.Data, ipv6 is null ? [0, 0, 0, 0] : ipv6.Data);
    }

    internal sealed class TcpTable(byte[] buffer, int length) : IDisposable
    {
        private byte[]? _buffer = buffer;
        public ReadOnlySpan<byte> Data =>
            (_buffer ?? throw new ObjectDisposedException(nameof(TcpTable))).AsSpan(0, length);

        public void Dispose()
        {
            var bytes = Interlocked.Exchange(ref _buffer, null);
            if (bytes != null) ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    internal static TcpTable? ReadTable(AddressFamily family, int tableClass = OwnerPidListener)
    {
        // Allow for listeners arriving between the size hint and the next snapshot.
        int size = tableClass == OwnerPidListener ? 4096 : 16384;
        for (int attempt = 0; attempt < 3 && size is >= 4 and <= 16 * 1024 * 1024; attempt++)
        {
            byte[]? buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                int capacity = size;
                uint status = GetExtendedTcpTable(buffer, ref size, false, family, tableClass, 0);
                if (status == 0)
                {
                    // Never expose the unused tail of a larger rented buffer.
                    if (size < 4 || size > capacity) return null;
                    var table = new TcpTable(buffer, size);
                    buffer = null;
                    return table;
                }
                if (status != InsufficientBuffer) break;
            }
            finally
            {
                if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        return null;
    }

    // MIB_TCPTABLE_OWNER_PID and MIB_TCP6TABLE_OWNER_PID start with a DWORD row count.
    // Address and port fields use network byte order, unlike the PID and connection state.
    internal static int? FindOwner(int port, ReadOnlySpan<byte> ipv4, ReadOnlySpan<byte> ipv6)
    {
        const int listen = 2, row4 = 24, row6 = 56;
        if (ipv4.Length < 4 || ipv6.Length < 4) return null;
        uint count4 = BinaryPrimitives.ReadUInt32LittleEndian(ipv4);
        uint count6 = BinaryPrimitives.ReadUInt32LittleEndian(ipv6);
        if (count4 > (ipv4.Length - 4) / row4 || count6 > (ipv6.Length - 4) / row6) return null;

        int? owner = null;
        for (int i = 0; i < count4; i++)
        {
            var row = ipv4.Slice(4 + i * row4, row4);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[8..]) != port) continue;
            uint address = BinaryPrimitives.ReadUInt32BigEndian(row[4..]);
            if (address == 0) return null;
            if (address != 0x7f000001) continue;
            if (owner is not null || BinaryPrimitives.ReadInt32LittleEndian(row) != listen) return null;
            owner = BinaryPrimitives.ReadInt32LittleEndian(row[20..]);
        }
        if (owner is not > 0) return null;

        // The IPv6 table cannot establish that a wildcard is IPv6-only.
        for (int i = 0; i < count6; i++)
        {
            var row = ipv6.Slice(4 + i * row6, row6);
            if (BinaryPrimitives.ReadUInt16BigEndian(row[20..]) != port) continue;
            IPAddress address = new(row[..16]);
            if (address.Equals(IPAddress.IPv6Any) || (address.IsIPv4MappedToIPv6 &&
                (address.MapToIPv4().Equals(IPAddress.Any) || address.MapToIPv4().Equals(IPAddress.Loopback))))
                return null;
        }
        return owner;
    }
}
