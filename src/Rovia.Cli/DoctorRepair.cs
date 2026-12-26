using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rovia.Platform.Windows.Security;

internal static partial class RoviaCli
{
    /// <summary>Protected rollback data tied to the absolute Codex environment file.</summary>
    private sealed record DoctorBackup(string Target, byte[] Content);

    // No arbitrary settings editor. The entire file must consist of literal local proxy assignments.
    private static int RepairDoctor(string directory, string operationId, bool restore, bool apply)
    {
        string action = restore ? "restore" : "remove-codex-overrides";
        int Reply(string reason, int count = 0) => apply && reason != "ready"
            ? WriteAgentResult("doctor", errorCode: "invalid_configuration", operationId: operationId)
            : WriteAgentResult("doctor", new { action, eligible = reason == "ready", reason, count, changed = apply },
                operationId: operationId, state: apply ? "ok" : "planned");
        if (!OperatingSystem.IsWindows()) return Reply("windows-only");
        if (!Path.IsPathFullyQualified(CodexEnvironmentFile())) return Reply("unsafe-path");
        string target = Path.GetFullPath(CodexEnvironmentFile());
        string backup = Path.GetFullPath(Path.Combine(directory, "doctor-codex.dpapi"));
        if (!LocalDoctorPath(target) || !LocalDoctorPath(backup)) return Reply("unsafe-path");
        if (!File.Exists(target)) return Reply("no-file");
        if (restore != File.Exists(backup)) return Reply(restore ? "missing-backup" : "restore-first");

        using var input = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > 65536) return Reply("mixed-settings");
        byte[] current = new byte[input.Length];
        input.ReadExactly(current);

        var protector = new WindowsCredentialProtector();
        byte[] original = current;
        if (restore)
        {
            using var saved = new FileStream(backup, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (saved.Length > 256 * 1024) return Reply("invalid-backup");
            using var reader = new StreamReader(saved);
            string encrypted = reader.ReadToEnd();
            if (!protector.IsProtected(encrypted)) return Reply("invalid-backup");
            var data = JsonSerializer.Deserialize<DoctorBackup>(protector.Unprotect(encrypted));
            if (data?.Target != target || data.Content is not { Length: > 0 and <= 65536 })
                return Reply("invalid-backup");
            original = data.Content;
            // An interrupted save may have created a backup before replacing the original.
            if (current.Length != 0 && !current.SequenceEqual(original)) return Reply("file-changed");
        }

        int count = CountLocalOverrides(original);
        if (count == 0) return Reply("mixed-settings");
        if (!apply) return Reply("ready", count);
        if (!restore)
        {
            string secured = protector.Protect(JsonSerializer.Serialize(new DoctorBackup(target, original)));
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            string pending = backup + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(pending, secured);
                File.Move(pending, backup);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }

        string temp = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (restore) output.Write(original);
                output.Flush(true);
            }
            if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint) ||
                new FileInfo(target).Length != current.Length || !File.ReadAllBytes(target).SequenceEqual(current))
                return Reply("file-changed");
            File.Replace(temp, target, null);
            if (restore) File.Delete(backup);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return Reply("ready", count);
    }

    private static bool LocalDoctorPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || Directory.Exists(part)) && File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                return false;
        return true;
    }

    private static int CountLocalOverrides(byte[] bytes)
    {
        using var lines = new StringReader(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
        int count = 0;
        while (lines.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var match = Regex.Match(line.Trim(),
                @"^(?:export[ \t]+)?(?:HTTP|HTTPS|ALL)_PROXY[ \t]*=[ \t]*(['""]?)http://127\.0\.0\.1:([1-9]\d{0,4})/?\1$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out int port) || port > 65535)
                return 0;
            count++;
        }
        return count;
    }
}
