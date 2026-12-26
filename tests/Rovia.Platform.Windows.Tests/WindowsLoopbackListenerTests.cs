using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Platform.Windows.Proxy;

namespace Rovia.Platform.Windows.Tests;

public sealed class WindowsLoopbackListenerTests
{
    [Fact]
    public void OnlyTheCurrentTableLengthIsReadableUntilDisposal()
    {
        var bytes = ArrayPool<byte>.Shared.Rent(128);
        var rows = Listeners(("127.0.0.1", 123));
        rows.CopyTo(bytes, 0);
        // The last PID byte is present in the backing store but outside this snapshot.
        using var table = new WindowsLoopbackListener.TcpTable(bytes, rows.Length - 1);
        Assert.Null(WindowsLoopbackListener.FindOwner(Port, table.Data, new byte[4]));
        table.Dispose();
        Assert.Throws<ObjectDisposedException>(() => table.Data.Length);
    }

    [Fact]
    public void ReportsTheListeningProcessAndRejectsAClosedPort()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = Process.GetCurrentProcess();
        using var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var owner = WindowsLoopbackListener.GetOwner(port);
        Assert.NotNull(owner);
        Assert.Equal(process.Id, owner.Value.ProcessId);
        Assert.Equal(process.StartTime.ToUniversalTime().Ticks, owner.Value.StartedUtcTicks);
        listener.Stop();
        Assert.Null(WindowsLoopbackListener.GetOwner(port));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    public void RejectsInvalidPorts(int port) => Assert.Null(WindowsLoopbackListener.GetOwner(port));

    // Keep wildcards and ambiguous bindings entirely synthetic.
    private const int Port = 0xabcd;
    private static byte[] Listeners(params (string Address, int Pid)[] entries)
    {
        byte[] table = new byte[4 + 24 * entries.Length];
        BinaryPrimitives.WriteInt32LittleEndian(table, entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            Span<byte> row = table.AsSpan(4 + i * 24, 24);
            BinaryPrimitives.WriteInt32LittleEndian(row, 2);
            IPAddress.Parse(entries[i].Address).GetAddressBytes().CopyTo(row[4..]);
            BinaryPrimitives.WriteUInt16BigEndian(row[8..], Port);
            BinaryPrimitives.WriteInt32LittleEndian(row[20..], entries[i].Pid);
        }
        return table;
    }

    [Fact]
    public void RejectsWildcardAmbiguousAndUnverifiableListeners()
    {
        var exact = ("127.0.0.1", 123);
        var wildcard = ("0.0.0.0", 456);
        var other = ("127.0.0.2", 789);
        int? Read(byte[] rows) => WindowsLoopbackListener.FindOwner(Port, rows, new byte[4]);
        Assert.Equal(123, Read(Listeners(other, exact)));
        Assert.Null(Read(Listeners(other)));
        Assert.Null(Read(Listeners(wildcard)));
        Assert.Null(Read(Listeners(exact, wildcard)));
        Assert.Null(Read(Listeners(exact, ("127.0.0.1", 456))));
        Assert.Null(Read(Listeners(exact, exact)));
        Assert.Null(Read(Listeners(("127.0.0.1", 0))));
        Assert.Null(Read(Listeners(exact)[..^1]));
        byte[] established = Listeners(exact);
        established[4] = 5;
        Assert.Null(Read(established));
    }

    [Theory]
    [InlineData("::", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::1", true)]
    public void RejectsPossibleDualStackConflicts(string address, bool expected)
    {
        byte[] ipv6 = new byte[4 + 56];
        BinaryPrimitives.WriteInt32LittleEndian(ipv6, 1);
        IPAddress.Parse(address).GetAddressBytes().CopyTo(ipv6, 4);
        BinaryPrimitives.WriteUInt16BigEndian(ipv6.AsSpan(4 + 20), Port);
        BinaryPrimitives.WriteInt32LittleEndian(ipv6.AsSpan(4 + 48), 2);
        BinaryPrimitives.WriteInt32LittleEndian(ipv6.AsSpan(4 + 52), 456);
        var owner = WindowsLoopbackListener.FindOwner(Port, Listeners(("127.0.0.1", 123)), ipv6);
        Assert.Equal(expected, owner.HasValue);
    }
}
