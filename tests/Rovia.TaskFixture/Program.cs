using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Rovia.Platform.Windows.Security;
using Rovia.Runtime.Tasks;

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
