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
    private readonly BackendReadinessProbe _readinessProbe = readinessProbe ?? new();
    private Process? _process;
    private long? _processStartedUtcTicks;
    private string? _nodeId;
    private string? _lastError;

    public BackendCapabilities Capabilities { get; } = new(true, true, true, false,
        new HashSet<ProxyProtocol> { ProxyProtocol.Vless, ProxyProtocol.Vmess, ProxyProtocol.Trojan, ProxyProtocol.Shadowsocks });

    public async Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        if (_process is { HasExited: false })
            throw new InvalidOperationException("sing-box is already running.");

        Directory.CreateDirectory(options.WorkingDirectory);
        string configPath = Path.Combine(options.WorkingDirectory, "sing-box.json");
        await File.WriteAllTextAsync(configPath, configBuilder.Build(node, options), cancellationToken);
        ProcessStartInfo startInfo = new()
        {
            FileName               = options.ExecutablePath,
            WorkingDirectory       = options.WorkingDirectory,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(configPath);

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.ErrorDataReceived += (_, eventArgs) => Capture("WARN", eventArgs.Data);
        _process.OutputDataReceived += (_, eventArgs) => Capture("INFO", eventArgs.Data);
        try
        {
            if (!_process.Start())
                throw new InvalidOperationException("Unable to start sing-box.");
            _processStartedUtcTicks = BackendProcessIdentity.CaptureStartedUtcTicks(_process);
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();
            await _readinessProbe.WaitAsync(options.ListenAddress, options.ListenPort,
                () => _process.HasExited, () => _lastError, "sing-box", cancellationToken);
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
        finally { DeleteRuntimeConfig(); }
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
        string classified = BackendLogLevel.Classify(level, message);
        _lastError = classified is "WARN" or "ERROR" ? message : _lastError;
        liveLog?.Invoke(classified, message);
    }

    private void DeleteRuntimeConfig()
    {
        try { File.Delete(Path.Combine(options.WorkingDirectory, "sing-box.json")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
