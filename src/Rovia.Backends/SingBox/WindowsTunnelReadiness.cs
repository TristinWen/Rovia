using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Rovia.Backends.SingBox;

/// <summary>TCP readiness for a mixed inbound does not establish Windows TUN readiness.</summary>
public static class WindowsTunnelReadiness
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterfaceEx(byte[] destination, out uint index);

    // Route lookup only. No probes are sent to the documentation addresses.
    private static bool RoutesVia(string destination, int index)
    {
        var socket = new IPEndPoint(IPAddress.Parse(destination), 0).Serialize();
        byte[] bytes = new byte[socket.Size];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = socket[i];
        return GetBestInterfaceEx(bytes, out uint actual) == 0 && actual == index;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static bool IsReady(string interfaceName)
    {
        try
        {
            NetworkInterface? adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase) && n.OperationalStatus == OperationalStatus.Up);
            if (adapter is null) return false;
            var ip = adapter.GetIPProperties();
            bool Preferred(string address) => ip.UnicastAddresses.Any(a => a.Address.Equals(IPAddress.Parse(address))
                && a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred);
            return Preferred("172.19.0.1") && Preferred("fd26:524f:5649::1") &&
                RoutesVia("192.0.2.71", ip.GetIPv4Properties().Index) &&
                RoutesVia("2001:db8:71::71", ip.GetIPv6Properties().Index);
        }
        catch (NetworkInformationException) { return false; }
    }

    /// <summary>Wait for consecutive stable checks and abort if backend ownership is lost.</summary>
    public static async Task WaitAsync(Func<bool> ready, Func<bool> exited, CancellationToken token,
        TimeSpan? timeout = null)
    {
        long start = Stopwatch.GetTimestamp();
        int consecutive = 0;
        while (Stopwatch.GetElapsedTime(start) < (timeout ?? TimeSpan.FromSeconds(12)))
        {
            token.ThrowIfCancellationRequested();
            if (exited()) throw new IOException("The backend exited while waiting for the virtual adapter.");
            consecutive = ready() ? consecutive + 1 : 0;
            if (consecutive >= 3) return;
            await Task.Delay(150, token);
        }
        throw new TimeoutException("Windows did not select the Rovia adapter for both IPv4 and IPv6. Check conflicting routes.");
    }
}
