using Rovia.Backends.SingBox;
using Rovia.Backends.Xray;
using Rovia.Core.Abstractions;
using Rovia.Core.Models;

namespace Rovia.Backends;

/// <summary>Selects the compatible transport backend without changing existing node links.</summary>
public sealed class ProxyBackendRouter(
    string dataDirectory,
    SingBoxOptions singBoxOptions,
    XrayOptions xrayOptions,
    Action<string, string>? liveLog = null) : IProxyBackend
{
    private IProxyBackend? _active;
    public TransportProbe? LaunchProbe { get; init; }

    public BackendCapabilities Capabilities { get; } = new(true, true, true, false,
        new HashSet<ProxyProtocol> { ProxyProtocol.Vless, ProxyProtocol.Vmess, ProxyProtocol.Trojan, ProxyProtocol.Shadowsocks, ProxyProtocol.Tuic, ProxyProtocol.Hysteria2 });

    public async Task StartAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        ValidatePolicy(node, singBoxOptions);
        _active = await CreateAsync(node, cancellationToken);
        await _active.StartAsync(node, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_active is null)
            return;
        await _active.StopAsync(cancellationToken);
        await _active.DisposeAsync();
        _active = null;
    }

    public async Task SwitchNodeAsync(ProxyNode node, CancellationToken cancellationToken = default)
    {
        ValidatePolicy(node, singBoxOptions);
        await StopAsync(cancellationToken);
        await StartAsync(node, cancellationToken);
    }

    public Task<BackendStatus> GetStatusAsync(CancellationToken cancellationToken = default) => _active?.GetStatusAsync(cancellationToken)
        ?? Task.FromResult(new BackendStatus(false, null, null, null));

    public async ValueTask DisposeAsync() => await StopAsync();

    public static void ValidatePolicy(ProxyNode node, SingBoxOptions options)
    {
        if (node.Transport?.Type.Equals("xhttp", StringComparison.OrdinalIgnoreCase) != true) return;
        if (options.Mode == SingBoxConnectionMode.Tun)
            throw new InvalidOperationException("XHTTP requires system-proxy mode.");
        if (options.RoutingRules.Count != 0 || options.DnsPolicy != new Core.Policies.DnsPolicy() || options.HasRoutingFile)
            throw new InvalidOperationException("Xray cannot enforce the selected routing and DNS policies. Choose a sing-box route.");
    }

    private async Task<IProxyBackend> CreateAsync(ProxyNode node, CancellationToken cancellationToken)
    {
        if (node.Transport?.Type.Equals("xhttp", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (xrayOptions.ListenPort != singBoxOptions.ListenPort)
                throw new InvalidOperationException("Xray and sing-box must expose the same local proxy port.");
            string executable = await new XrayProvisioner().EnsureAsync(dataDirectory, cancellationToken);
            return new XrayBackend(xrayOptions with { ExecutablePath = executable }, new XrayConfigBuilder(), liveLog: liveLog);
        }
        string singBox = await new SingBoxProvisioner().EnsureAsync(dataDirectory, cancellationToken);
        return new SingBoxBackend(singBoxOptions with { ExecutablePath = singBox }, new SingBoxConfigBuilder { LaunchProbe = LaunchProbe }, liveLog);
    }
}
