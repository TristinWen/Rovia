using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Net.NetworkInformation;
using Rovia.Backends;
using Rovia.Backends.SingBox;
using Rovia.Backends.Xray;
using Rovia.Config.Parsing;
using Rovia.Config.Export;
using Rovia.Config.Storage;
using Rovia.Config.Subscriptions;
using Rovia.Core.Engine;
using Rovia.Core.Failover;
using Rovia.Core.Health;
using Rovia.Core.Models;
using Rovia.Core.Policies;
using Rovia.Core.Routing;
using Rovia.Platform.Windows.Proxy;
using Rovia.Platform.Windows.Security;
using Rovia.Runtime.Monitoring;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;

return await RoviaCli.RunAsync(args);

/// <summary>Provides the command-line validation host for Rovia Core.</summary>
internal static partial class RoviaCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.FirstOrDefault()?.Equals("mcp", StringComparison.OrdinalIgnoreCase) == true)
            return await RunMcpAsync(args);
        if (await TryExtensionAsync(args) is int exitCode)
            return exitCode;
        if (args.Contains("--json") || args.Contains("--dry-run") || args.Contains("--wait") || args.Contains("--operation-id") ||
            args.FirstOrDefault()?.Equals("capabilities", StringComparison.OrdinalIgnoreCase) == true)
            return await RunAgentCommandAsync(args);

        if (args.Length > 1 && args[0].ToLowerInvariant() is "status" or "disconnect")
            return WriteAgentResult(args[0].ToLowerInvariant(), errorCode: "invalid_arguments");

        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        if (args[0].Equals("runtime-info", StringComparison.OrdinalIgnoreCase))
            return ShowRuntimeInfo();

        try
        {
            // Guard the text launcher and its detached host before platform recovery or any probes.
            if (args[0].ToLowerInvariant() is "connect" or "connect-auto" or "host" or "host-auto" &&
                TunModeRequested && OperatingSystem.IsWindows() && !WindowsPrivileges.IsAdministrator)
                throw new InvalidOperationException(TunAdministrationMessage);
            string dataDirectory = Environment.GetEnvironmentVariable("ROVIA_DATA_DIR")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rovia");
            WindowsCredentialProtector protector = new();
            JsonNodeRepository repository        = new(Path.Combine(dataDirectory, "nodes.json"), protector);
            JsonSubscriptionStore subscriptions  = new(Path.Combine(dataDirectory, "subscriptions.json"), protector);
            return args[0].ToLowerInvariant() switch
            {
                "import"       => Import(args, repository),
                "list"         => List(repository),
                "remove"       => Remove(args, repository),
                "subscription-add"     => await AddSubscriptionAsync(args, repository, subscriptions),
                "subscription-list"    => ListSubscriptions(subscriptions),
                "subscription-refresh" => await RefreshSubscriptionsAsync(args, repository, subscriptions),
                "subscription-remove"  => RemoveSubscription(args, repository, subscriptions),
                "probe"        => await ProbeAsync(repository),
                "rank"         => await RankAsync(repository),
                "connect"      => await LaunchHostAsync(args, dataDirectory, false),
                "connect-auto" => await LaunchHostAsync(args, dataDirectory, true),
                "host"         => await RunHostAsync(args, repository, dataDirectory, false),
                "host-auto"    => await RunHostAsync(args, repository, dataDirectory, true),
                "status"       => await StatusAsync(dataDirectory),
                "disconnect"   => await DisconnectAsync(dataDirectory),
                "speed-test"   => await SpeedTestAsync(dataDirectory),
                "diagnose"     => await DiagnoseAsync(dataDirectory),
                "network-diagnose" => await NetworkDiagnoseAsync(args, repository),
                "history"      => ShowHistory(dataDirectory),
                "export-diagnostics" => ExportDiagnostics(args, dataDirectory),
                "check-config" => await CheckConfigAsync(args, repository, dataDirectory),
                "xhttp-profiles" => GenerateXhttpProfiles(args, repository),
                _              => Unknown(args[0])
            };
        }
        catch (Exception exception) when (exception is ProxyLinkParseException or InvalidOperationException or IOException or
                                          HttpRequestException or OperationCanceledException or TimeoutException or Win32Exception or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
            string message = args[0].ToLowerInvariant() is "import" or "subscription-add" or "check-config" or "xhttp-profiles"
                ? "Check the supplied input, permissions and local configuration." : exception.Message;
            Console.Error.WriteLine($"error: {message}");
            return 2;
        }
    }

    private static int Import(string[] args, JsonNodeRepository repository)
    {
        RequireArguments(args, 2, "import requires a VLESS, Trojan, VMess or Shadowsocks share link.");
        ProxyNode node = ProxyLinkParsers.Parse(ReadSecret(args[1]));
        repository.Add(node);
        Console.WriteLine($"imported {node.Id}");
        return 0;
    }

    private static int List(JsonNodeRepository repository)
    {
        foreach (ProxyNode node in repository.GetAll())
            Console.WriteLine($"{node.Id}\t{node.Protocol.ToString().ToLowerInvariant()}\t{DisplayName(node)}\t{node.Host}:{node.Port}");
        return 0;
    }

    private static int Remove(string[] args, JsonNodeRepository repository)
    {
        RequireArguments(args, 2, "remove requires a node identifier.");
        if (!repository.Remove(args[1]))
            throw new InvalidOperationException($"Node '{args[1]}' was not found.");
        Console.WriteLine($"removed {args[1]}");
        return 0;
    }

    private static async Task<int> AddSubscriptionAsync(
        string[] args,
        JsonNodeRepository repository,
        JsonSubscriptionStore subscriptions)
    {
        RequireArguments(args, 3, "subscription-add requires a name and an HTTP(S) URL.");
        if (!Uri.TryCreate(ReadSecret(args[2]), UriKind.Absolute, out Uri? source) || source.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Subscription URL must use HTTP or HTTPS.");
        SubscriptionDefinition definition = new()
        {
            Id     = SubscriptionDefinition.SourceId(source),
            Name   = args[1],
            Source = source
        };
        subscriptions.Upsert(definition);
        SubscriptionImportResult result = await CreateSubscriptionService(repository, subscriptions).RefreshAsync(definition);
        Console.WriteLine($"added {definition.Id}\t{definition.Name}\t{result.Nodes.Count} nodes\t{result.Warnings.Count} warnings");
        return 0;
    }

    private static int ListSubscriptions(JsonSubscriptionStore subscriptions)
    {
        foreach (SubscriptionDefinition definition in subscriptions.GetAll())
            Console.WriteLine($"{definition.Id}\t{definition.Name}\t{(definition.Enabled ? "enabled" : "disabled")}\t{definition.LastRefreshedAt?.ToString("O") ?? "never"}\t{definition.LastError ?? "ok"}");
        return 0;
    }

    private static async Task<int> RefreshSubscriptionsAsync(
        string[] args,
        JsonNodeRepository repository,
        JsonSubscriptionStore subscriptions)
    {
        IReadOnlyList<SubscriptionDefinition> definitions = subscriptions.GetAll();
        if (args.Length >= 2)
            definitions = [definitions.FirstOrDefault(item => item.Id == args[1])
                ?? throw new InvalidOperationException($"Subscription '{args[1]}' was not found.")];
        SubscriptionRefreshService service = CreateSubscriptionService(repository, subscriptions);
        foreach (SubscriptionDefinition definition in definitions.Where(item => item.Enabled))
        {
            SubscriptionImportResult result = await service.RefreshAsync(definition);
            Console.WriteLine($"refreshed {definition.Id}\t{result.Nodes.Count} nodes\t{result.DuplicateCount} duplicates\t{result.Warnings.Count} warnings");
        }
        return 0;
    }

    private static int RemoveSubscription(
        string[] args,
        JsonNodeRepository repository,
        JsonSubscriptionStore subscriptions)
    {
        RequireArguments(args, 2, "subscription-remove requires a subscription identifier.");
        SubscriptionDefinition definition = subscriptions.GetAll().FirstOrDefault(item => item.Id == args[1])
            ?? throw new InvalidOperationException($"Subscription '{args[1]}' was not found.");
        repository.ReplaceSubscription(definition.Source.ToString(), []);
        subscriptions.Remove(definition.Id);
        Console.WriteLine($"removed {definition.Id}");
        return 0;
    }

    private static SubscriptionRefreshService CreateSubscriptionService(
        JsonNodeRepository repository,
        JsonSubscriptionStore subscriptions) => new(subscriptions, repository,
            new(ProxyLinkParsers.CreateDefault()));

    private static async Task<int> ProbeAsync(JsonNodeRepository repository)
    {
        await using AdaptiveRouteEngine engine = CreateEngine(repository, Path.GetTempPath());
        foreach (NodeHealth health in await engine.ProbeAllAsync())
            Console.WriteLine($"{health.NodeId}\t{health.State.ToString().ToLowerInvariant()}\t{(health.State == NodeHealthState.Unknown ? "unknown" : FormatMs(health.LatencyMs))}");
        return 0;
    }

    private static async Task<int> RankAsync(JsonNodeRepository repository)
    {
        await using AdaptiveRouteEngine engine = CreateEngine(repository, Path.GetTempPath());
        foreach (var (node, _, score) in await engine.RankNodesAsync())
            Console.WriteLine($"{score.Value,6:0.0}\t{score.NodeId}\t{DisplayName(node)}\t{score.Reason}");
        return 0;
    }

    private static async Task<int> LaunchHostAsync(string[] args, string dataDirectory, bool automatic, bool quiet = false)
    {
        if (!automatic)
            RequireArguments(args, 2, "connect requires a node identifier.");
        RuntimeState? current = new RuntimeStateStore(Path.Combine(dataDirectory, "runtime-state.json")).Read();
        if (current is { IsRunning: true })
            throw new InvalidOperationException("Rovia is already connected.");

        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Unable to locate the Rovia executable.");
        ProcessStartInfo startInfo = new()
        {
            FileName               = executable,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardInput  = true,
            RedirectStandardError  = true,
            RedirectStandardOutput = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            // Only the framework-dependent entry uses a DLL argument. A single-file executable
            // is its own launcher and has no assembly location on disk.
            string assembly = Path.Combine(AppContext.BaseDirectory, "rovia.dll");
            if (!File.Exists(assembly)) throw new InvalidOperationException("Unable to locate the Rovia CLI assembly.");
            startInfo.ArgumentList.Add(assembly);
        }
        startInfo.ArgumentList.Add(automatic ? "host-auto" : "host");
        if (automatic && args.Contains("--stable"))
            startInfo.Environment["ROVIA_ROUTE_POLICY"] = "stable";
        if (!automatic)
            startInfo.ArgumentList.Add(args[1]);
        DateTimeOffset deadline = DateTimeOffset.UtcNow + StartupHandoff.MaximumDuration;
        using CancellationTokenSource timeout = new(StartupHandoff.MaximumDuration);
        DetachedHostHandles.ProtectLauncherStreams();
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Unable to start the Rovia background host.");
        Task<string> errors = process.StandardError.ReadToEndAsync();
        RuntimeStateStore store = new(Path.Combine(dataDirectory, "runtime-state.json"));
        bool detached = false;
        try
        {
            RuntimeState state = await StartupHandoff.AuthorizeAsync(process.StandardOutput, process.StandardInput,
                process.Id, store.Read, deadline, timeout.Token);
            detached = true;
            if (!quiet)
                Console.WriteLine($"connected {state.NodeName} via {state.LocalEndpoint}");
            return 0;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Rovia background host did not become ready within two minutes.");
        }
        catch (EndOfStreamException)
        {
            string error = await errors.WaitAsync(TimeSpan.FromSeconds(3));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(error)
                ? "Rovia background host exited before becoming ready."
                : error.Trim());
        }
        finally
        {
            // Closing only this child's input revokes any pending activation. The host owns cleanup.
            try { process.StandardInput.Close(); }
            catch (IOException) { }
            if (!detached)
            {
                using CancellationTokenSource drain = new(TimeSpan.FromSeconds(10));
                try { await process.WaitForExitAsync(drain.Token); }
                catch (OperationCanceledException) { /* A blocked host still cannot commit after expiry. */ }
            }
        }
    }

    private static async Task<int> RunHostAsync(string[] args, JsonNodeRepository repository, string dataDirectory, bool automatic)
    {
        if (!automatic)
            RequireArguments(args, 2, "host requires a node identifier.");
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
            throw new InvalidOperationException("Start the background host with connect or connect-auto.");
        using StartupHandoff startup = await StartupHandoff.BeginAsync(Console.In, Console.Out);
        startup.CheckDeadline();
        using Mutex runtimeMutex = new(false, $"Rovia.Runtime.{Environment.UserName}", out bool ownsRuntime);
        if (!ownsRuntime)
            throw new InvalidOperationException("Another Rovia runtime is already connected or connecting.");
        RuntimeLog log = new(Path.Combine(dataDirectory, "logs"));
        RuntimeLiveLogBuffer liveLogs = new();
        RecoverInterruptedRuntime(dataDirectory);
        SingBoxOptions requestedOptions = CreateOptions(dataDirectory);
        NetworkEnvironmentSnapshot environment = NetworkEnvironmentInspector.Capture();
        if (requestedOptions.Mode == SingBoxConnectionMode.Tun && environment.CloudflareWarpDetected)
        {
            throw new InvalidOperationException(
                "Cloudflare WARP is active. Use system-proxy mode so Rovia can share the WARP path without creating a conflicting second TUN interface.");
        }
        RuntimePreflight.EnsurePortAvailable(requestedOptions.ListenPort);
        await using AdaptiveRouteEngine engine = CreateEngine(repository, dataDirectory, liveLogs);
        IReadOnlyList<ProxyNode> candidates;
        if (automatic)
        {
            candidates = (await engine.RankNodesAsync(startup.Token))
                .Where(route => route.Health.State != NodeHealthState.Offline)
                .Select(route => route.Node)
                .ToArray();
            if (StableMode)
                candidates = FallbackCandidateSelector.ForStableStartup(candidates, Environment.GetEnvironmentVariable("ROVIA_START_NODE"));
        }
        else
        {
            ProxyNode primary = repository.Get(args[1]) ?? throw new InvalidOperationException($"Node '{args[1]}' was not found.");
            candidates = FallbackCandidateSelector.ForManualSelection(primary, repository.GetAll());
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException("No TCP-reachable proxy node is available.");

        ProxyNode? node                         = null;
        BackendStatus? status                  = null;
        EgressVerificationResult? verification = null;
        List<string> failures                  = [];
        // TUN starts with the backend. The system proxy can wait until egress has been verified.
        if (requestedOptions.Mode == SingBoxConnectionMode.Tun)
            await startup.RequestActivationAsync();
        await foreach (ProxyNode candidate in ResolvedEndpointCandidateFactory.ExpandOnDemandAsync(candidates,
            cancellationToken: startup.Token))
        {
            startup.CheckDeadline();
            try
            {
                await engine.ConnectAsync(candidate, startup.Token);
                BackendStatus candidateStatus = await engine.GetStatusAsync(startup.Token);
                EgressVerificationResult candidateVerification = await new MultiTargetEgressVerifier(new HttpEgressProbe())
                    .VerifyAsync(candidateStatus.LocalEndpoint!, startup.Token);
                if (!candidateVerification.Success)
                {
                    failures.Add($"{DisplayName(candidate)}: {candidateVerification.Message}");
                    continue;
                }
                node         = candidate;
                status       = candidateStatus;
                verification = candidateVerification;
                break;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or TimeoutException)
            {
                failures.Add($"{DisplayName(candidate)}: {exception.Message}");
            }
        }
        if (node is null || status is null || verification is null)
        {
            await engine.DisconnectAsync();
            throw new InvalidOperationException($"All configured transport candidates failed. {string.Join(" | ", failures)}");
        }
        EgressProbeResult egress = verification.FastestSuccess!;

        string statePath    = Path.Combine(dataDirectory, "runtime-state.json");
        string historyPath  = Path.Combine(dataDirectory, "route-history.json");
        string snapshotPath = Path.Combine(dataDirectory, "system-proxy.json");
        string pipeName     = $"rovia-{Environment.UserName}";
        string trafficMode  = HostMode;
        string connected    = $"{verification.Message} Fastest response: {egress.Target.Host} in {egress.Duration.TotalMilliseconds:0} ms.";
        string? backendExit = null;
        using HttpProxyPerformanceProbe performanceProbe = new();
        using CancellationTokenSource exit = new();
        RuntimeSession session = new(new RuntimeStateStore(statePath), trafficMode, () => engine.FailoverState);
        RouteEvaluationSignal evaluationSignal = new();
        AdaptiveRouteMonitor monitor = new(engine, new RouteHistoryStore(historyPath), TimeSpan.FromSeconds(30),
            new HealthHistoryStore(Path.Combine(dataDirectory, "health-history.json")), evaluationSignal)
        {
            Compatible = candidate =>
            {
                try { ProxyBackendRouter.ValidatePolicy(candidate, requestedOptions); return true; }
                catch (InvalidOperationException) { return false; }
            },
            VerifyEgressAsync = async token =>
            {
                BackendStatus current = await engine.GetStatusAsync(token);
                return current.IsRunning && current.LocalEndpoint is not null &&
                    (await new MultiTargetEgressVerifier(new HttpEgressProbe()).VerifyAsync(current.LocalEndpoint, token)).Success;
            },
            RouteChangedAsync = async (selected, change, token) =>
            {
                BackendStatus current = await engine.GetStatusAsync(token);
                token.ThrowIfCancellationRequested();
                session.PublishRoute(selected, current, change.Reason);
                log.Write("Information", "route.changed", $"{change.PreviousNodeId ?? "none"} -> {change.CurrentNodeId}: {change.Reason}");
            }
        };

        RuntimeControlServer server = new(pipeName, () => session.Read() with
        {
            Switching = monitor.IsSwitching,
            WorkloadCompatible = !requestedOptions.RoutingRules.Any(rule =>
                rule.Action == Rovia.Core.Policies.RouteAction.Direct || rule.ProcessNames.Count != 0),
            RoutePolicy = automatic ? StableMode ? "stable" : "adaptive" : "manual"
        }, exit.Cancel, token => monitor.IsSwitching
            ? Task.FromException(new IOException("Route verification pending."))
            : session.MeasureAsync(performanceProbe, token), liveLogs.Since);
        RuntimeLifetimeSupervisor supervisor = new(async token =>
        {
            BackendStatus current = await engine.GetStatusAsync(token);
            return monitor.IsSwitching ? current with { IsRunning = true } : current;
        }, TimeSpan.FromSeconds(2));

        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; exit.Cancel(); };
        NetworkAddressChangedEventHandler addressChanged = (_, _) => evaluationSignal.Pulse();
        NetworkAvailabilityChangedEventHandler availabilityChanged = (_, _) => evaluationSignal.Pulse();
        List<Task> workers = [];
        Console.CancelKeyPress += cancel;
        try
        {
            if (requestedOptions.Mode == SingBoxConnectionMode.SystemProxy)
                await startup.RequestActivationAsync();
            startup.CheckDeadline();
            using IDisposable? proxyLease = OperatingSystem.IsWindows() && trafficMode != "tun"
                ? SystemProxyLease.Activate(new WindowsSystemProxySettings(), snapshotPath, $"127.0.0.1:{requestedOptions.ListenPort}",
                    adoptListener: Environment.GetEnvironmentVariable("ROVIA_ADOPT_LISTENER") == "1")
                : null;
            session.PublishRoute(node, status, connected);
            await startup.CommitAsync();
            log.Write("Information", "runtime.connected", $"Connected node {node.Id} on local port {requestedOptions.ListenPort}.");
            workers.Add(supervisor.RunAsync(message =>
            {
                backendExit = message;
                exit.Cancel();
                log.Write("Error", "runtime.backend-exited", message);
            }, exit.Token));
            if (automatic)
            {
                NetworkChange.NetworkAddressChanged += addressChanged;
                NetworkChange.NetworkAvailabilityChanged += availabilityChanged;
                workers.Add(monitor.RunAsync(exit.Token));
                workers.Add(RefreshSubscriptionsPeriodicallyAsync(repository, dataDirectory, log, exit.Token));
            }
            Task control = server.RunAsync(exit.Token);
            workers.Add(control);
            // A terminated worker must not leave the system proxy pointing at a dead backend.
            await Task.WhenAny(workers);
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (automatic)
            {
                NetworkChange.NetworkAddressChanged -= addressChanged;
                NetworkChange.NetworkAvailabilityChanged -= availabilityChanged;
            }
            exit.Cancel();
            try { await Task.WhenAll(workers); }
            catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
            finally
            {
                await engine.DisconnectAsync();
                session.Stop(backendExit ?? "Disconnected cleanly.");
                log.Write("Information", "runtime.disconnected", "Disconnected and restored platform settings.");
            }
        }
        return 0;
    }

    private static async Task RefreshSubscriptionsPeriodicallyAsync(
        JsonNodeRepository repository,
        string dataDirectory,
        RuntimeLog log,
        CancellationToken cancellationToken)
    {
        JsonSubscriptionStore subscriptions = new(Path.Combine(dataDirectory, "subscriptions.json"), new WindowsCredentialProtector());
        SubscriptionRefreshService service   = CreateSubscriptionService(repository, subscriptions);
        using PeriodicTimer timer             = new(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                IReadOnlyList<SubscriptionImportResult> results = await service.RefreshDueAsync(DateTimeOffset.UtcNow, cancellationToken);
                if (results.Count > 0)
                    log.Write("Information", "subscriptions.refreshed", $"Refreshed {results.Count} due subscription providers.");
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    log.Write("Warning", "subscriptions.refresh-failed", exception.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private static async Task<int> StatusAsync(string dataDirectory)
    {
        RuntimeState? stored = new RuntimeStateStore(Path.Combine(dataDirectory, "runtime-state.json")).Read();
        if (stored is null)
        {
            Console.WriteLine("stopped");
            return 0;
        }
        RuntimeState state = stored.IsRunning
            ? (await ReadHostStatusAsync(dataDirectory, stored)).State
            : stored;
        Console.WriteLine($"{(state.IsRunning ? "running" : "stopped")}\t{state.NodeName ?? "-"}\t{state.LocalEndpoint ?? "-"}\t{state.LastMessage}");
        if (state.ProxyLatencyMs.HasValue || state.DownloadMbps.HasValue)
            Console.WriteLine($"latency={FormatMetric(state.ProxyLatencyMs, "ms")}\tdownload={FormatMetric(state.DownloadMbps, "Mbps")}");
        return 0;
    }

    private static async Task<int> SpeedTestAsync(string dataDirectory)
    {
        RuntimeState? state = new RuntimeStateStore(Path.Combine(dataDirectory, "runtime-state.json")).Read();
        if (state is not { IsRunning: true })
            throw new InvalidOperationException("Rovia is not connected.");
        RuntimeState measured = await new RuntimeControlClient($"rovia-{Environment.UserName}").SendAsync("speed-test", TimeSpan.FromSeconds(30));
        Console.WriteLine($"latency={FormatMetric(measured.ProxyLatencyMs, "ms")}\tdownload={FormatMetric(measured.DownloadMbps, "Mbps")}");
        return 0;
    }

    private static async Task<int> DiagnoseAsync(string dataDirectory)
    {
        RuntimeState? state = await DiagnosticStateAsync(dataDirectory);
        if (state is null)
            throw new InvalidOperationException("A stable local Rovia proxy is required.");
        var results = await new MultiTargetDiagnostic(DiagnosticHttp.ReachabilityProbe()).RunAsync(new(state.LocalEndpoint!));
        if (!state.SameMeasurementRoute(await DiagnosticStateAsync(dataDirectory)))
            throw new InvalidOperationException("The route changed during the check.");
        foreach (DiagnosticTargetResult result in results)
            Console.WriteLine($"{result.Target.Host}\tdns=skipped\tegress={(result.Egress.Success ? "ok" : result.Egress.FailureKind.ToString().ToLowerInvariant())}\t{result.Egress.Duration.TotalMilliseconds:0} ms");
        return results.Any(result => result.Egress.Success) ? 0 : 2;
    }

    private static async Task<int> NetworkDiagnoseAsync(string[] args, JsonNodeRepository repository)
    {
        ProxyNode? configured = args.Length < 2
            ? repository.GetAll().FirstOrDefault()
            : repository.GetAll().FirstOrDefault(node => node.Host.Equals(args[1], StringComparison.OrdinalIgnoreCase) &&
                                                         (args.Length < 3 || !int.TryParse(args[2], out int matchedPort) || node.Port == matchedPort));
        string host = args.Length >= 2 ? args[1] : configured?.Host
            ?? throw new InvalidOperationException("network-diagnose requires a host when no nodes are configured.");
        int port = args.Length >= 3 && int.TryParse(args[2], out int requestedPort) ? requestedPort : configured?.Port ?? 443;
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("Diagnostic port must be between 1 and 65535.");

        NetworkEnvironmentSnapshot environment = NetworkEnvironmentInspector.Capture();
        Console.WriteLine($"cloudflare-warp={(environment.CloudflareWarpDetected ? "detected" : "not-detected")}");
        foreach (NetworkAdapterSnapshot adapter in environment.Adapters)
        {
            Console.WriteLine($"adapter\t{adapter.Name}\t{adapter.InterfaceType}\tmtu={adapter.Mtu?.ToString() ?? "unknown"}\twarp={adapter.IsCloudflareWarp}");
            Console.WriteLine($"  addresses={string.Join(',', adapter.Addresses)}");
            Console.WriteLine($"  dns={string.Join(',', adapter.DnsServers)}\tgateways={string.Join(',', adapter.Gateways)}");
        }
        if (OperatingSystem.IsWindows())
        {
            SystemProxySnapshot proxy = new WindowsSystemProxySettings().Read();
            Console.WriteLine($"windows-proxy\tenabled={proxy.Enabled}\tserver={proxy.Server ?? "none"}\tpac={(proxy.AutoConfigUrl is null ? "none" : "configured")}");
        }

        if (configured?.Quic != null)
        {
            var sample = await new TransportProbe().ProbeAsync(configured);
            Console.WriteLine($"QUIC {sample.State} {sample.LatencyMs:0.0} ms");
            return sample.State == NodeHealthState.Healthy ? 0 : 2;
        }
        EndpointConnectivityResult endpoint = await new EndpointConnectivityProbe().ProbeAsync(host, port);
        Console.WriteLine($"endpoint\t{endpoint.Host}:{endpoint.Port}\ttls={(endpoint.TlsSucceeded ? "ok" : "failed")}\tprotocol={endpoint.TlsProtocol ?? "none"}");
        foreach (EndpointAddressResult address in endpoint.Addresses)
            Console.WriteLine($"  {address.Address}\ttcp={(address.TcpConnected ? "ok" : "failed")}\t{(address.TcpMilliseconds.HasValue ? $"{address.TcpMilliseconds:0.0} ms" : address.Error)}");
        if (endpoint.TlsSucceeded)
            Console.WriteLine($"  certificate-subject={endpoint.CertificateSubject}\n  certificate-issuer={endpoint.CertificateIssuer}");
        else
            Console.WriteLine($"  tls-error={endpoint.TlsError}");
        bool websocketSucceeded = true;
        if (configured?.Transport?.Type.Equals("ws", StringComparison.OrdinalIgnoreCase) == true)
        {
            WebSocketConnectivityResult websocket = await new WebSocketConnectivityProbe().ProbeAsync(
                configured.Host,
                configured.Port,
                configured.Tls?.Enabled == true,
                configured.Transport.Path,
                configured.Transport.Host);
            websocketSucceeded = websocket.Success;
            Console.WriteLine($"websocket\t{websocket.Target}\tupgrade={(websocket.Success ? "ok" : "failed")}\t{websocket.DurationMilliseconds:0.0} ms");
            if (!websocket.Success)
                Console.WriteLine($"  websocket-error={websocket.Error}");
        }
        return endpoint.Addresses.Any(address => address.TcpConnected) && endpoint.TlsSucceeded && websocketSucceeded ? 0 : 2;
    }

    private static int ShowHistory(string dataDirectory)
    {
        foreach (RouteChangeRecord record in new RouteHistoryStore(Path.Combine(dataDirectory, "route-history.json")).Read().TakeLast(20))
            Console.WriteLine($"route\t{record.At:O}\t{record.PreviousNodeId ?? "-"}\t{record.CurrentNodeId}\t{record.Reason}");
        foreach (NodeHealth sample in new HealthHistoryStore(Path.Combine(dataDirectory, "health-history.json")).Read().TakeLast(20))
            Console.WriteLine($"health\t{sample.LastCheckedAt:O}\t{sample.NodeId}\t{sample.State}\tlatency={FormatMetric(sample.LatencyMs, "ms")}\tsuccess={sample.SuccessRate:P0}\tfailures={sample.ConsecutiveFailures}");
        return 0;
    }

    private static async Task<int> DisconnectAsync(string dataDirectory)
    {
        RuntimeState? state = new RuntimeStateStore(Path.Combine(dataDirectory, "runtime-state.json")).Read();
        if (state is not { IsRunning: true })
        {
            Console.WriteLine("already stopped");
            return 0;
        }
        await new RuntimeControlClient($"rovia-{Environment.UserName}").SendAsync("disconnect");
        Console.WriteLine("disconnect requested");
        return 0;
    }

    private static async Task<int> CheckConfigAsync(string[] args, JsonNodeRepository repository, string dataDirectory)
    {
        RequireArguments(args, 2, "check-config requires a node identifier.");
        ProxyNode node = repository.Get(args[1]) ?? throw new InvalidOperationException($"Node '{args[1]}' was not found.");
        ProxyBackendRouter.ValidatePolicy(node, CreateOptions(dataDirectory));
        string json = node.Transport?.Type.Equals("xhttp", StringComparison.OrdinalIgnoreCase) == true
            ? new XrayConfigBuilder().Build(node, CreateXrayOptions(dataDirectory))
            : await new SingBoxConfigBuilder().BuildVerifiedAsync(node, CreateOptions(dataDirectory), CancellationToken.None);
        Console.WriteLine(AllowSecretOutput(args) ? json : "Configuration generated successfully. Secrets withheld.");
        return 0;
    }

    private static int GenerateXhttpProfiles(string[] args, JsonNodeRepository repository)
    {
        RequireArguments(args, 2, "xhttp-profiles requires a node identifier.");
        ProxyNode node = repository.Get(args[1]) ?? throw new InvalidOperationException($"Node '{args[1]}' was not found.");
        bool reveal = AllowSecretOutput(args);
        foreach ((string name, string link) in new XhttpProfileGenerator().Generate(node))
            Console.WriteLine(reveal ? $"{name}: {link}" : name);
        return 0;
    }

    private static bool AllowSecretOutput(string[] args)
    {
        if (args.Length == 2) return false;
        if (args is not [_, _, "--reveal"] || Console.IsOutputRedirected || Console.IsInputRedirected)
            throw new InvalidOperationException("Secret export requires an interactive terminal.");
        Console.Error.Write("Display sensitive credentials on this terminal? [y/N] ");
        return Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
    }

    private static string ReadSecret(string argument)
    {
        if (argument != "--stdin") return argument;
        if (!Console.IsInputRedirected)
            throw new InvalidOperationException("Pipe a single line to standard input or use the masked Desktop dialog.");
        System.Text.StringBuilder value = new();
        while (value.Length <= 65_536)
        {
            int next = Console.In.Read();
            if (next is -1 or '\r' or '\n')
                return value.ToString().Trim();
            value.Append((char)next);
        }
        throw new InvalidOperationException("Input exceeds 64 KiB.");
    }

    private static int ShowRuntimeInfo()
    {
        string version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown";
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new RuntimeProtocolInfo(RuntimeProtocol.Version, version)));
        return 0;
    }

    private static int ExportDiagnostics(string[] args, string dataDirectory)
    {
        string destination = args.Length >= 2
            ? args[1]
            : Path.Combine(Environment.CurrentDirectory, $"rovia-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        Console.WriteLine(DiagnosticExporter.Export(dataDirectory, destination));
        return 0;
    }

    private static void RecoverInterruptedRuntime(string dataDirectory)
    {
        string statePath    = Path.Combine(dataDirectory, "runtime-state.json");
        string snapshotPath = Path.Combine(dataDirectory, "system-proxy.json");
        RuntimeStateStore store = new(statePath);
        RuntimeState? stale     = store.Read();
        if (stale is not { IsRunning: true })
        {
            bool backendStopped = RuntimePreflight.StopOrphanedBackend(stale);
            bool proxyRestored  = OperatingSystem.IsWindows() && SystemProxyLease.RestorePending(new WindowsSystemProxySettings(), snapshotPath);
            int configsDeleted  = RuntimePreflight.DeleteGeneratedConfigs(Path.Combine(dataDirectory, "runtime"));
            if (stale is not null && (backendStopped || proxyRestored || configsDeleted > 0))
                store.Write(stale with { UpdatedAt = DateTimeOffset.UtcNow, LastMessage = "Recovered resources left by an interrupted runtime." });
        }
    }

    private static bool StableMode => Environment.GetEnvironmentVariable("ROVIA_ROUTE_POLICY") == "stable";

    private static AdaptiveRouteEngine CreateEngine(JsonNodeRepository repository, string dataDirectory, RuntimeLiveLogBuffer? liveLogs = null)
    {
        SingBoxOptions options = CreateOptions(dataDirectory);
        return new(repository, new HealthMonitor(new TransportProbe()), new RouteScorer(), new RouteSelector(),
            new FailoverEngine(), new ProxyBackendRouter(dataDirectory, options, CreateXrayOptions(dataDirectory),
                liveLogs is null ? null : liveLogs.Add), new RoutingPolicy { PreserveHealthyRoute = StableMode });
    }

    private static SingBoxOptions CreateOptions(string dataDirectory, string? singBoxPath = null)
    {
        RoutingConfiguration routing = new JsonRoutingConfigurationStore(Path.Combine(dataDirectory, "routing.json")).Read();
        return new()
        {
            ExecutablePath   = singBoxPath ?? Environment.GetEnvironmentVariable("ROVIA_SING_BOX") ?? "sing-box",
            WorkingDirectory = Path.Combine(dataDirectory, "runtime"),
            ListenPort       = ConfiguredListenerPort,
            Mode             = TunModeRequested
                ? SingBoxConnectionMode.Tun : SingBoxConnectionMode.SystemProxy,
            RoutingRules     = new ApplicationRouteStore(dataDirectory).Merge(routing.Rules.Where(r => r.Enabled).ToArray()),
            HasRoutingFile   = File.Exists(Path.Combine(dataDirectory, "routing.json")),
            DnsPolicy        = routing.Dns,
            DomainStrategy   = routing.DomainStrategy,
            LogLevel         = Environment.GetEnvironmentVariable("ROVIA_LOG_LEVEL") ?? "info",
        };
    }

    private static XrayOptions CreateXrayOptions(string dataDirectory) => new()
    {
        ExecutablePath   = Environment.GetEnvironmentVariable("ROVIA_XRAY") ?? "xray",
        WorkingDirectory = Path.Combine(dataDirectory, "runtime"),
        ListenPort       = ConfiguredListenerPort,
        LogLevel         = Environment.GetEnvironmentVariable("ROVIA_LOG_LEVEL") ?? "warning"
    };

    private static string DisplayName(ProxyNode node) => string.IsNullOrWhiteSpace(node.Name) ? node.Host : node.Name;
    private static string FormatMs(double? value) => value.HasValue ? $"{value:0.0} ms" : "unreachable";
    private static string FormatMetric(double? value, string unit) => value.HasValue ? $"{value:0.0} {unit}" : "unavailable";
    private static void RequireArguments(string[] args, int count, string message) { if (args.Length < count) throw new InvalidOperationException(message); }
    private static int Unknown(string command) { Console.Error.WriteLine($"error: unknown command '{command}'"); PrintUsage(); return 1; }

    private static void PrintUsage() => Console.WriteLine("""
        Rovia CLI
          rovia mcp [--stdio]
          rovia capabilities --json
          rovia privacy [--test] --json
          rovia diagnose --target <alias> [--profile <id>] [--stream] --json
          rovia apps list|set <name.exe> proxy|direct|block|remove <name.exe> [--dry-run] --json
          rovia guard enable|disable|status <absolute.exe> [--dry-run|--confirm] --json
          rovia doctor [--app codex|git|npm|pip|nuget] [--explain] --json
          rovia doctor --fix|--restore --dry-run|--apply --json
          rovia check --workspace <folder>|--template --json
          rovia memory [off|observe|prefer|--workload <name>] --json
          rovia run --profile <id> --codex-events -- codex exec --json <task>
          rovia paths [--session <id>] --json
          rovia incident last|list|show <id>|clear --json
          rovia sessions [--cleanup] --json
          rovia status|disconnect --session <id> [--wait] --json
          rovia workloads [show <name>] --json
          rovia receipts [--replay <id> --workload <name>|--clear --confirm] --json
          rovia rules list|show [name]|preset global|bypass-cn|use <name>|delete <name>|reset --json
          rovia rules convert|check|save|apply --stdin --json
          rovia rules explain --domain <host> [--profile <name>] --json
          rovia rules lint|diff --profile <name> --json
          rovia rules test --stdin --json
          rovia rules snapshot|snapshots|restore <id> --json
          rovia run --profile <primary> [--standby <backup> [--standby-low-traffic]] [--policy <name>] [--duration-ms <ms>] [--no-receipt] -- <program>
            Fast failover adds one HTTPS check about every 2 seconds while healthy.
            --standby-low-traffic skips these checks. Both modes retain workload checks.
            Confirmed loss may close stalled connections. Rovia never replays the task.
          rovia preflight --profile auto --workspace <folder> [--deny-direct] [--dry-run] --json
          rovia preflight (--system | --active | --profile <id|alias|auto>) --workload <name> [--dry-run] [--no-receipt] --json
          rovia run (--system | --active | --profile <id|alias|auto>) [--workload <name> [--no-receipt]] [--dry-run --json] -- <program> [args]
          rovia <command> --json
          rovia connect <node-id> --dry-run --json
          rovia disconnect --wait --json
          rovia import --stdin | <share-link>  (VLESS, Trojan, VMess, Shadowsocks, HY2, TUIC v5)
          rovia list
          rovia remove <node-id>
          rovia subscription-add <name> --stdin | <url>
          rovia subscription-list
          rovia subscription-refresh [subscription-id]
          rovia subscription-remove <subscription-id>
          rovia probe
          rovia rank
          rovia check-config <node-id> [--reveal]
          rovia xhttp-profiles <node-id> [--reveal]
          rovia runtime-info
          rovia connect <node-id>
          rovia connect-auto [--stable]
          rovia status
          rovia disconnect
          rovia speed-test
          rovia diagnose
          rovia network-diagnose [host] [port]
          rovia history
          rovia export-diagnostics [output.zip]

        Environment:
          ROVIA_MODE         system-proxy, tun or tun-proxy
          ROVIA_ADOPT_LISTENER  Disable a retired identical loopback proxy on disconnect (1)
          ROVIA_DATA_DIR     Local state directory
          ROVIA_SING_BOX     sing-box executable path
          ROVIA_START_NODE   Preferred saved ID for eligible stable startup routes
          ROVIA_LISTEN_PORT  Local mixed proxy port (default: 2080)
        """);
}
