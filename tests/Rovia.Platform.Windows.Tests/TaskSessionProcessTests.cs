using System.Diagnostics;
using Rovia.Runtime.Tasks;

namespace Rovia.Platform.Windows.Tests;

/// <summary>Checks isolated Windows job containment and current-user task control with synthetic launchers.</summary>
public sealed class TaskSessionProcessTests
{
    [Fact]
    public async Task LauncherOutputReachesEofWhileDetachedDescendantIsAlive()
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Rovia.TaskFixture.dll"));
        start.ArgumentList.Add("detach");
        using var launcher = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        int pid = int.Parse((await launcher.StandardOutput.ReadLineAsync(deadline.Token))!);
        using var child = Process.GetProcessById(pid);
        try
        {
            await launcher.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, launcher.ExitCode);
            Assert.Empty(await launcher.StandardOutput.ReadToEndAsync(deadline.Token));
            Assert.Empty(await launcher.StandardError.ReadToEndAsync(deadline.Token));
            Assert.False(child.HasExited);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LauncherExit_ReleasesOwnedListenerAndDoesNotCancelAnotherTask(bool crash)
    {
        if (!OperatingSystem.IsWindows())
            return;
        DirectoryInfo root = Directory.CreateTempSubdirectory("rovia-session-test-");
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        TaskSessionStore store = new(root.FullName);
        string primary = Guid.NewGuid().ToString("N");
        string other = Guid.NewGuid().ToString("N");
        using Process host = Start(root.FullName, primary);
        using Process control = Start(root.FullName, other);
        try
        {
            Assert.Equal("ready", await host.StandardOutput.ReadLineAsync(deadline.Token));
            Assert.Equal("ready", await control.StandardOutput.ReadLineAsync(deadline.Token));
            TaskSessionInfo info = store.Find(primary)!;
            Assert.Equal(2, store.Active().Count());
            using Process child = info.Route!.Child!.Open()!;
            Assert.False(child.HasExited);
            if (crash)
            {
                File.WriteAllText(Path.Combine(store.SessionDirectory(primary), "sing-box.json"), "synthetic");
                host.Kill(entireProcessTree: false);
            }
            else
                Assert.True(await store.DisconnectAsync(primary, true, deadline.Token));
            await host.WaitForExitAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.True(await store.DisconnectAsync(primary, true, deadline.Token));
            Assert.False(File.Exists(Path.Combine(store.SessionDirectory(primary), "sing-box.json")));
            Assert.Null(store.Find(primary));
            Assert.Equal(other, store.Active().Single().Id);
            Assert.False(control.HasExited);
            Assert.True(await store.DisconnectAsync(other, true, deadline.Token));
            Assert.Equal(37, control.ExitCode);
        }
        finally
        {
            foreach (Process process in new[] { host, control })
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            root.Delete(true);
        }
    }

    private static Process Start(string root, string id)
    {
        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Rovia.TaskFixture.dll"));
        start.ArgumentList.Add("host");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(id);
        return Process.Start(start)!;
    }
}
