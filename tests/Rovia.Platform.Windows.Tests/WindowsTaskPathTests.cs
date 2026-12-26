using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Tasks;

namespace Rovia.Platform.Windows.Tests;

/// <summary>Cross-family path classification and an actual child process on a loopback-only fixture.</summary>
public sealed class WindowsTaskPathTests
{
    [Fact]
    public void SnapshotTraversalIgnoresStaleRowsRecycledParentsAndCycles()
    {
        TaskProcess root = new(1, 100);
        (int Id, int Parent)[] rows = [(3, 2), (2, 1), (4, 1), (5, 4), (1, 3), (6, 1)];
        var tree = WindowsTaskPath.Descendants(root, rows.AsSpan(0, 5), id => id switch
        {
            2 => 200, 3 => 300, 4 => 50, _ => throw new InvalidOperationException()
        });
        Assert.Equal(new TaskProcess[] { root, new(2, 200), new(3, 300) }, tree);
        // The next sample must not reuse any of the previous relationships or creation times.
        Assert.Equal(new[] { root }, WindowsTaskPath.Descendants(root, rows, _ => 0));
    }

    [Fact]
    public void SnapshotTraversalRetainsTheProcessLimit()
    {
        (int Id, int Parent)[] rows = Enumerable.Range(2, 1000).Select(id => (id, 1)).ToArray();
        var tree = WindowsTaskPath.Descendants(new TaskProcess(1, 100), rows, _ => 200);
        Assert.Equal(128, tree.Count);
    }

    [Fact]
    public void OnlyEstablishedSocketsOwnedByTheTaskCanContribute()
    {
        var a = Table(4, (42, "127.0.0.1", 2080, 5), (42, "127.0.0.1", 1080, 5),
            (43, "192.0.2.2", 2080, 5), (42, "192.0.2.2", 2080, 4));
        var b = Table(6, (79, "2001:db8::1", 2080, 5), (42, "::1", 2080, 5));
        Assert.Equal(new TaskPathSample(true, true, false, 0, 0, 0), WindowsTaskPath.Classify(2080, [42], a, b));
        Assert.Equal(new TaskPathSample(true, true, true, 1, 0, 0), WindowsTaskPath.Classify(2080, [42, 79], a, b));
        Assert.Equal(new TaskPathSample(false, false, true, 0, 0, 0), WindowsTaskPath.Classify(2080, [43], a, b));
        Assert.True(WindowsTaskPath.Classify(2080, [42], new byte[4],
            Table(6, (42, "::ffff:127.0.0.1", 2080, 5))).Expected);
        Assert.Throws<InvalidDataException>(() => WindowsTaskPath.Classify(2080, [42], a, b[..^1]));
    }

    [Fact]
    public async Task SamplesLocalDescendantAndRejectsRecycledRootIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        using TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var launcher = Process.GetCurrentProcess();
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command",
                $"$c = [Net.Sockets.TcpClient]::new('127.0.0.1',{port}); $c.GetStream().ReadByte()" }
        };
        using var child = Process.Start(info)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
            var root = TaskProcess.Capture(launcher);
            TaskRoute route = new("test", port, DateTimeOffset.UtcNow, 0, Child: root);
            var sample = WindowsTaskPath.Sample(route);
            Assert.NotNull(sample);
            Assert.True(sample.Expected);
            Assert.True(sample.Descendants >= 1);
            Assert.True(sample.WorkingSetBytes > 0);
            // A repeated query must preserve identity and resource accounting while the socket stays open.
            var next = WindowsTaskPath.Sample(route);
            Assert.NotNull(next);
            Assert.True(next.Expected);
            Assert.True(next.WorkingSetBytes > 0);
            Assert.True(next.CpuMs > 0);
            Assert.Null(WindowsTaskPath.Sample(route with { Child = root with { StartedUtcTicks = 0 } }));
            Assert.Null(WindowsTaskPath.Sample(route with { Child = root with { StartedUtcTicks = 1 } }));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }

    private static byte[] Table(int family, params (int Pid, string Address, int Port, int State)[] rows)
    {
        bool v6 = family == 6;
        int stride = v6 ? 56 : 24;
        byte[] bytes = new byte[4 + rows.Length * stride];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, rows.Length);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = bytes.AsSpan(4 + i * stride, stride);
            var item = rows[i];
            BinaryPrimitives.WriteInt32LittleEndian(row[(v6 ? 48 : 0)..], item.State);
            BinaryPrimitives.WriteInt32LittleEndian(row[(stride - 4)..], item.Pid);
            IPAddress.Parse(item.Address).GetAddressBytes().CopyTo(row[(v6 ? 24 : 12)..]);
            BinaryPrimitives.WriteUInt16BigEndian(row[(v6 ? 44 : 16)..], (ushort)item.Port);
        }
        return bytes;
    }
}
