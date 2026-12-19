using System.Net;
using System.Net.Sockets;
using Rovia.Backends.SingBox;
using Rovia.Backends.Xray;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Backends.Tests;

/// <summary>Starts real child processes on loopback with a synthetic local transport.</summary>
public sealed class BackendIsolationTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-backend-");
    private static string Fixture => Path.Combine(AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "Rovia.TaskFixture.exe" : "Rovia.TaskFixture");
    private static ProxyNode Node(bool xray) => new()
    {
        Host = "example.invalid", Port = 443, Credentials = new("synthetic"), Protocol = ProxyProtocol.Vless,
        Transport = xray ? new("xhttp") : null
    };

    private IProxyBackend Create(bool xray, string executable)
    {
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        return xray
            ? new XrayBackend(new() { WorkingDirectory = _directory.FullName, ListenPort = port, ExecutablePath = executable }, new())
            : new SingBoxBackend(new() { WorkingDirectory = _directory.FullName, ListenPort = port, ExecutablePath = executable }, new());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportReceivesNeitherParentSecretsNorInput(bool xray)
    {
        const string key = "ROVIA_TEST_PRIVATE_CANARY";
        string? previous = Environment.GetEnvironmentVariable(key);
        await using IProxyBackend backend = Create(xray, Fixture);
        try
        {
            Environment.SetEnvironmentVariable(key, "synthetic");
            await backend.StartAsync(Node(xray));
            Assert.Equal("True True", File.ReadAllText(Path.Combine(_directory.FullName, "isolation.txt")));
            Assert.Equal("synthetic", Environment.GetEnvironmentVariable(key));
            Assert.True((await backend.GetStatusAsync()).IsRunning);
        }
        finally { Environment.SetEnvironmentVariable(key, previous); }
    }

    public void Dispose() => _directory.Delete(true);
}
