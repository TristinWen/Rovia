using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Core.Models;
using Rovia.Platform.Windows.Proxy;

namespace Rovia.Platform.Windows.Tests;

/// <summary>The connection tuple and process birth time must both agree before any forwarding.</summary>
public sealed class WindowsTaskPathGuardTests
{
    [Fact]
    public async Task RejectsStaleOwnersAndOtherConnectionsOnTheSameListener()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = Process.GetCurrentProcess();
        using TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var status = new BackendStatus(true, process.Id, "test", new($"http://127.0.0.1:{port}"))
            { ProcessStartedUtcTicks = process.StartTime.ToUniversalTime().Ticks };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 10; i++)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            int sourcePort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
            Assert.True(WindowsTaskPathGuard.Verify(status, sourcePort));
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            Assert.True(WindowsTaskPathGuard.Verify(status, sourcePort));
            Assert.False(WindowsTaskPathGuard.Verify(status, 1));
            Assert.False(WindowsTaskPathGuard.Verify(status with { ProcessStartedUtcTicks = 123 }, sourcePort));
            Assert.False(WindowsTaskPathGuard.Verify(status with { ProcessId = null }, sourcePort));
        }
    }
}
