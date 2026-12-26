using System.Diagnostics;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Backends.SingBox;

/// <summary>Manages a sing-box child process and its generated runtime configuration.</summary>
public sealed class SingBoxBackend(
    SingBoxOptions options,
    SingBoxConfigBuilder configBuilder,
    Action<string, string>? liveLog = null,
    BackendReadinessProbe? readinessProbe = null) : IProxyBackend
{
    private readonly BackendConfigFile _config = new(options.WorkingDirectory, "sing-box.json");
    private readonly BackendReadinessProbe _readinessProbe = readinessProbe ?? new();
    private Process? _process;
    private long? _processStartedUtcTicks;
    private string? _nodeId;
    private string? _lastError;

    public BackendCapabilities Capabilities { get; } = new(true, true, true, false,
        new HashSet<ProxyProtocol> { ProxyProtocol.Vless, ProxyProtocol.Vmess, ProxyProtocol.Trojan, ProxyProtocol.Shadowsocks, ProxyProtocol.Tuic, ProxyProtocol.Hysteria2 });

    public async Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        if (_process is { HasExited: false })
            throw new InvalidOperationException("sing-box is already running.");

        try
        {
            _lastError = null;
            var configuration = await configBuilder.BuildVerifiedAsync(node, options, cancellationToken);
            string configPath = await _config.WriteAsync(configuration, cancellationToken);
            _process = BackendProcess.Prepare(options.ExecutablePath, options.WorkingDirectory, configPath);
            _process.ErrorDataReceived += (_, eventArgs) => Capture("WARN", eventArgs.Data);
            _process.OutputDataReceived += (_, eventArgs) => Capture("INFO", eventArgs.Data);
            _processStartedUtcTicks = BackendProcess.Start(_process);
            await _readinessProbe.WaitAsync(options.ListenAddress, options.ListenPort,
                () => _process.HasExited, () => _lastError, "sing-box", cancellationToken);
            _config.Remove();
            if (OperatingSystem.IsWindows() && options.Mode == SingBoxConnectionMode.Tun)
                await WindowsTunnelReadiness.WaitAsync(() => OperatingSystem.IsWindows() && WindowsTunnelReadiness.IsReady("Rovia"),
                    () => _process.HasExited, cancellationToken);
            _nodeId = node.Id;
        }
        catch
        {
            await StopAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (_process is null)
                return;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(true);
                    await _process.WaitForExitAsync(cancellationToken);
                }
            }
            catch (InvalidOperationException) { }
            _process.Dispose();
            _process = null;
            _processStartedUtcTicks = null;
            _nodeId  = null;
        }
        finally { _config.Remove(); }
    }

    public async Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken);
        await StartAsync(node, cancellationToken);
    }

    public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        bool running = _process is { HasExited: false };
        BackendStatus status = new(running, running ? _process!.Id : null, _nodeId,
            running ? new Uri($"socks5://{options.ListenAddress}:{options.ListenPort}") : null, _lastError, "sing-box")
        {
            ProcessStartedUtcTicks = running ? _processStartedUtcTicks : null,
            ProxyRemoteDns = running ? options.DnsPolicy.ProxyRemoteQueries : null
        };
        return Task.FromResult(status);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private void Capture(string level, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        var (classified, text) = BackendLogLevel.Normalize(level, message);
        if (string.IsNullOrWhiteSpace(text)) return;
        _lastError = classified is "WARN" or "ERROR" ? text : _lastError;
        liveLog?.Invoke(classified, text);
    }
}
