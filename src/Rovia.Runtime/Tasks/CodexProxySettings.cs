using System.Text;

namespace Rovia.Runtime.Tasks;

/// <summary>Codex loads its home .env after inheriting the launcher environment.</summary>
public static class CodexProxySettings
{
    private const int MaxBytes = 64 * 1024;

    public static bool Conflicts(int? port)
    {
        string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            string path = Path.Combine(home, ".env");
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return true;
            using FileStream input = File.OpenRead(path);
            if (input.Length > MaxBytes) return true;
            using StreamReader reader = new(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
            while (reader.ReadLine() is { } line)
                if (!Compatible(line, port)) return true;
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return true; }
    }

    // Only accept literal loopback destinations. Never expand substitutions or report file contents.
    public static bool Compatible(string line, int? port)
    {
        line = line.TrimStart('\uFEFF').TrimStart();
        if (line.StartsWith("export ", StringComparison.Ordinal) || line.StartsWith("export\t", StringComparison.Ordinal))
            line = line[7..].TrimStart();
        int separator = line.IndexOf('=');
        if (separator < 0) return true;
        string key = line[..separator].TrimEnd().ToUpperInvariant();
        if (key is not ("NO_PROXY" or "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY")) return true;
        string value = line[(separator + 1)..].Trim();
        if (value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0])
            value = value[1..^1];
        if (key == "NO_PROXY")
            return value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .All(item => item.ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]");
        return port is >= 1 and <= 65535 &&
               (value == $"http://127.0.0.1:{port}" || value == $"http://127.0.0.1:{port}/");
    }
}
