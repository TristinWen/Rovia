using System.Diagnostics;

namespace Rovia.Backends;

/// <summary>Starts a transport with a minimal environment and a dedicated, closed input pipe.</summary>
internal static class BackendProcess
{
    public static Process Prepare(string executable, string directory, string configPath)
    {
        ProcessStartInfo start = new(executable)
        {
            WorkingDirectory       = directory,
            UseShellExecute        = false,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };

        // Proxy settings, authentication and application-specific variables belong to the client.
        start.Environment.Clear();
        foreach (string key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR", "PATH", "LANG", "LC_ALL", "TZ" })
            if (Environment.GetEnvironmentVariable(key) is { } value)
                start.Environment[key] = value;
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(configPath);
        return new Process { StartInfo = start, EnableRaisingEvents = true };
    }

    public static long? Start(Process process)
    {
        if (!process.Start())
            throw new InvalidOperationException("Unable to start the transport.");
        process.StandardInput.Close();
        long? started = BackendProcessIdentity.CaptureStartedUtcTicks(process);
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return started;
    }
}
