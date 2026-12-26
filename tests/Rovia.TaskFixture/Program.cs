using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Platform.Windows.Security;
using Rovia.Runtime.Tasks;

if (args is ["canary", .. var request])
    return await LoopbackCanary.RunAsync(request);

if (args is ["hold-detached"])
{
    await Task.Delay(TimeSpan.FromSeconds(8));
    return 0;
}

if (args is ["detach"])
{
    DetachedHostHandles.ProtectLauncherStreams();
    ProcessStartInfo detached = new("dotnet")
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true, CreateNoWindow = true
    };
    detached.ArgumentList.Add(typeof(Program).Assembly.Location);
    detached.ArgumentList.Add("hold-detached");
    using var peer = Process.Start(detached)!;
    Console.WriteLine(peer.Id);
    return 0;
}

// The transport fixture emits only booleans and accepts connections on the loopback interface.
if (args is ["run", "-c", string path])
{
    using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
    using var held = File.Exists("hold-open") ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
    var inbound = config.RootElement.GetProperty("inbounds")[0];
    int port = (inbound.TryGetProperty("listen_port", out var listen) ? listen : inbound.GetProperty("port")).GetInt32();
    string[] excluded = ["ROVIA_TEST_PRIVATE_CANARY", "OPENAI_API_KEY", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"];
    bool clean = Environment.GetEnvironmentVariables().Keys.Cast<string>()
        .All(key => !excluded.Contains(key, StringComparer.OrdinalIgnoreCase));
    bool closed = Console.IsInputRedirected && Console.OpenStandardInput().ReadByte() == -1;
    File.WriteAllText("isolation.txt", $"{clean} {closed}");
    using TcpListener listener = new(IPAddress.Loopback, port);
    listener.Start();
    await Task.Delay(TimeSpan.FromSeconds(30));
    return 0;
}

// A self-terminating synthetic launcher and descendant. Never reads application data.
if (args is ["listener"])
{
    using TcpListener listener = new(IPAddress.Loopback, 0);
    listener.Start();
    Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);
    await Task.Delay(TimeSpan.FromSeconds(60));
    return 0;
}

if (args is not ["host", string root, string id])
    return 1;
WindowsTaskJob.AttachCurrentLauncher();
TaskSessionStore store = new(root);
PrivateTaskDirectory.Create(store.SessionDirectory(id));
using CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(50));
await using TaskSessionHost session = new(store, id, true, lifetime);
ProcessStartInfo start = new(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    start.ArgumentList.Add(typeof(Program).Assembly.Location);
start.ArgumentList.Add("listener");
using Process child = Process.Start(start)!;
try
{
    int port = int.Parse((await child.StandardOutput.ReadLineAsync(lifetime.Token))!);
    session.Ready(new("fixture", port, DateTimeOffset.UtcNow, 1, Child: TaskProcess.Capture(child)));
    Console.WriteLine("ready");
    try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token); }
    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
}
finally
{
    if (!child.HasExited)
        child.Kill();
    await child.WaitForExitAsync();
}
return 37;
