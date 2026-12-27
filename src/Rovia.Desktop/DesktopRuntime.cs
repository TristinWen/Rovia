using System.Diagnostics;
using System.Text.Json;
using Rovia.Platform.Windows.Proxy;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

namespace Rovia.Desktop;

/// <summary>Command output is drained concurrently. Exit status, rather than stderr, indicates failure.</summary>
internal sealed record CommandResult(int ExitCode, string Output, string Error)
{
    public string RequireSuccess()
    {
        if (ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(Error) ? $"Rovia exited with code {ExitCode}." : Error);
        return Output;
    }

    public Dictionary<string, string> ProbeResults()
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (string line in RequireSuccess().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string[] columns = line.Split('\t');
            if (columns.Length == 3 && columns[0].Length > 0)
                values[columns[0]] = columns[2];
        }
        return values;
    }
}

internal readonly record struct DesktopStatus(RuntimeState? State, bool ReadOnly = false);

internal sealed class ProxyMismatchException(UnauthorizedAccessException denied)
    : UnauthorizedAccessException("Windows proxy settings differ from the saved session.", denied) { }

/// <summary>Separates detached host control, status validation and CLI launching from the window.</summary>
internal sealed class DesktopRuntime(string directory, string? pipeName = null,
    Func<CancellationToken, Task<RuntimeState>>? readStatus = null,
    Func<string, RuntimeState, RuntimeState?>? verifySnapshot = null,
    Func<SystemProxySnapshot>? readProxy = null)
{
    private readonly RuntimeStateStore _store = new(Path.Combine(directory, "runtime-state.json"));
    private readonly RuntimeControlClient _client = new(pipeName ?? $"rovia-{Environment.UserName}");

    public static string DataDirectory => Environment.GetEnvironmentVariable("ROVIA_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rovia");

    public async Task<RuntimeState?> StatusAsync(CancellationToken token) => (await ObserveAsync(token)).State;

    public async Task<DesktopStatus> ObserveAsync(CancellationToken token)
    {
        RuntimeState? saved = await Task.Run(_store.Read, token);
        if (saved is not { IsRunning: true })
            return new(saved);
        RuntimeState live;
        try
        {
            live = await (readStatus?.Invoke(token) ?? _client.SendAsync("status", cancellationToken: token));
        }
        catch (UnauthorizedAccessException denied)
        {
            // A standard user's tray cannot control the elevated host. Require independent
            // process, listener, route and system proxy verification on every refresh.
            var verify = verifySnapshot ?? VerifiedProxySnapshot.Read;
            var verified = await Task.Run(() => verify(directory, saved), token);
            if (verified == null)
            {
                if (await Task.Run(() => ProxyDiffers(saved), token))
                    throw new ProxyMismatchException(denied);
                throw;
            }
            return new(verified, ReadOnly: true);
        }
        if (live.ProcessId != saved.ProcessId || live.StartedAt != saved.StartedAt)
            throw new IOException("The runtime session changed. Refresh to retry.");
        return new(live);
    }

    // This comparison can only explain a refused snapshot. It cannot verify a connection.
    private bool ProxyDiffers(RuntimeState saved)
    {
        if (saved is not { TrafficMode: "tun-proxy", Switching: false, BackendName: "sing-box" } ||
            !Uri.TryCreate(saved.LocalEndpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Port <= 0 || saved.LocalEndpoint != $"socks5://127.0.0.1:{endpoint.Port}/") return false;
        try
        {
            var proxy = readProxy?.Invoke() ?? (OperatingSystem.IsWindows() ? new WindowsSystemProxySettings().Read() : null);
            return proxy != null && (proxy.GetLoopbackPort() != endpoint.Port || proxy.Override != "<local>");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or InvalidOperationException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    public Task<IReadOnlyList<RuntimeLiveLogEntry>> LogsAsync(long cursor, CancellationToken token) =>
        _client.ReadLiveLogsAsync(cursor, cancellationToken: token);

    public Task<RuntimeState> MeasureAsync(CancellationToken token) =>
        _client.SendAsync("speed-test", TimeSpan.FromSeconds(30), token);

    public async Task DisconnectAsync(CancellationToken token)
    {
        RuntimeState response = await _client.SendAsync("disconnect", cancellationToken: token);
        // The acknowledgement precedes platform restoration. Wait for the host to finish.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        while (await Task.Run(_store.Read, timeout.Token) is { IsRunning: true } active &&
               active.ProcessId == response.ProcessId && active.StartedAt == response.StartedAt)
            await Task.Delay(150, timeout.Token);
    }

    public async Task ConnectAsync(string? nodeId, string mode, string logLevel, CancellationToken token, bool stable = false)
    {
        CommandResult check = await RunAsync(token, "runtime-info");
        RuntimeProtocolInfo? info = JsonSerializer.Deserialize<RuntimeProtocolInfo>(check.RequireSuccess());
        if (info?.ProtocolVersion != RuntimeProtocol.Version)
            throw new InvalidOperationException("Desktop and CLI versions differ. Re-publish Rovia.");

        string[] arguments = nodeId is not null ? ["connect", nodeId] : stable ? ["connect-auto", "--stable"] : ["connect-auto"];
        ProcessStartInfo start = CreateStartInfo(arguments);
        start.Environment["ROVIA_MODE"] = mode;
        start.Environment["ROVIA_LOG_LEVEL"] = logLevel;
        // The launcher already waits for the detached host and reports any startup error.
        (await ExecuteAsync(start, token)).RequireSuccess();
    }

    public Task<CommandResult> RunAsync(CancellationToken token, params string[] arguments) =>
        ExecuteAsync(CreateStartInfo(arguments), token);

    private ProcessStartInfo CreateStartInfo(string[] arguments)
    {
        string packaged = Path.Combine(AppContext.BaseDirectory, "runtime", "rovia.exe");
        string cli = File.Exists(packaged) ? packaged : Path.Combine(AppContext.BaseDirectory, "rovia.exe");
        if (!File.Exists(cli))
            throw new FileNotFoundException("Rovia CLI is missing. Build or reinstall the complete package.");
        ProcessStartInfo start = new(cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        if (arguments.FirstOrDefault() == "preflight")
        {
            start.RedirectStandardInput = true;
            start.Environment["ROVIA_PREFLIGHT_OWNER"] = "stdin";
        }
        start.Environment["ROVIA_DATA_DIR"] = directory;
        return start;
    }

    private static async Task<CommandResult> ExecuteAsync(ProcessStartInfo start, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using Process process = Process.Start(start) ?? throw new IOException("Cannot start the Rovia CLI.");
        // Only preflight has an owner pipe. Closing it cancels the temporary task and lets the CLI clean up.
        using var registration = start.RedirectStandardInput ? token.Register(() =>
        {
            try { process.StandardInput.Close(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
        }) : default;
        Task<string> output = process.StandardOutput.ReadToEndAsync(token);
        Task<string> error = process.StandardError.ReadToEndAsync(token);
        await Task.WhenAll(process.WaitForExitAsync(token), output, error);
        return new(process.ExitCode, (await output).Trim(), (await error).Trim());
    }
}
