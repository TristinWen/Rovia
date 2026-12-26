using System.Net;
using System.Text;
using System.Xml;

namespace Rovia.Runtime.Diagnostics;

/// <summary>Only fixed identifiers and codes cross the CLI boundary.</summary>
public sealed record DoctorFinding(string Source, string Level, string Reason);

/// <summary>A local configuration snapshot. No request or route verification is implied.</summary>
public sealed record DoctorReport(IReadOnlyList<DoctorFinding> Checks, int Issues, bool NetworkProbed, string[]? Advice);

/// <summary>Inspects common user proxy keys without executing shell commands, includes or variable expansion.</summary>
public static class DoctorSettings
{
    public const int MaxBytes = 128 * 1024;

    public static DoctorFinding Inspect(string source, string text, int? expectedPort)
    {
        if (text.Length > MaxBytes || text.Contains('\0'))
            return new(source, "unknown", "unreadable");
        List<(string Key, string Value)> entries = [];
        if (source == "nuget")
        {
            try
            {
                using var xml = XmlReader.Create(new StringReader(text), new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes
                });
                while (xml.Read())
                    if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "add" &&
                        xml.GetAttribute("key") is string key && xml.GetAttribute("value") is string value)
                        entries.Add((key.ToLowerInvariant(), value));
            }
            catch (XmlException) { return new(source, "unknown", "unreadable"); }
        }
        else
        {
            string section = "";
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } raw)
            {
                string line = raw.TrimStart('\uFEFF').Trim();
                if (line is "" || line[0] is '#' or ';') continue;
                if (line.StartsWith('['))
                {
                    section = line.Trim('[', ']').Trim().ToLowerInvariant().Split(' ', '\t', '.')[0];
                    continue;
                }
                if (source == "git" && section is not ("http" or "https" or "remote")) continue;
                if (source == "codex" && (line.StartsWith("export ", StringComparison.Ordinal) ||
                                         line.StartsWith("export\t", StringComparison.Ordinal)))
                    line = line[7..].TrimStart();
                int separator = line.IndexOf('=');
                if (source == "pip" && separator < 0) separator = line.IndexOf(':');
                if (separator <= 0) continue;
                string key = line[..separator].Trim().ToLowerInvariant().Replace('-', '_');
                entries.Add((key, line[(separator + 1)..].Trim().Trim('\'', '"')));
            }
        }

        bool bypass = false, external = false, local = false, mismatch = false;
        foreach (var (key, value) in entries)
        {
            if (key is "no_proxy" or "noproxy")
            {
                bypass |= value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Any(v => v.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "::1" or "[::1]"));
            }
            else if (key is "http_proxy" or "https_proxy" or "all_proxy" or "proxy")
            {
                if (source == "codex" && key == "proxy") continue;
                if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? proxy) ||
                    proxy.Scheme != "http" || proxy.Host != IPAddress.Loopback.ToString() ||
                    proxy.Port <= 0 || proxy.UserInfo != "" || proxy.PathAndQuery != "/" || proxy.Fragment != "")
                {
                    external = true;
                    continue;
                }
                local = true;
                mismatch |= expectedPort.HasValue && proxy.Port != expectedPort.Value;
            }
        }
        if (mismatch) return new(source, "review", "different-port");
        if (external) return new(source, "review", "custom-proxy");
        if (bypass) return new(source, "review", "bypass");
        if (local) return expectedPort.HasValue
            ? new(source, "info", "same-port") : new(source, "review", "local-override");
        return new(source, "info", "no-key");
    }

    public static DoctorFinding Read(string source, string path, int? port)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || new Uri(path).IsUnc ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return new(source, "unknown", "unreadable");
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > MaxBytes) return new(source, "unknown", "unreadable");
            using var reader = new StreamReader(input, new UTF8Encoding(false, true));
            return Inspect(source, reader.ReadToEnd(), port);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return new(source, "info", "no-file"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException)
        { return new(source, "unknown", "unreadable"); }
    }
}
