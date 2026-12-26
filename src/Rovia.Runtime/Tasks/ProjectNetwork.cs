using System.Text;

namespace Rovia.Runtime.Tasks;

/// <summary>Restricted, declarative YAML. Projects may select local aliases, never URLs or commands.</summary>
public static class ProjectNetwork
{
    public const string Template = """
        version: 1
        workspace: development
        requirements:
          - service: model
            firstByteMs: 5000
          - service: github
            firstByteMs: 3000
        routing:
          preference: stability
        recovery:
          mode: conservative
        privacy:
          recordPayload: false
        """;

    public static WorkloadPlan Read(string directory)
    {
        string folder = Path.GetFullPath(directory);
        string file = Path.Combine(folder, ".rovia.yaml");
        if (folder.StartsWith(@"\\", StringComparison.Ordinal) ||
            (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException();
        using var stream = File.OpenRead(file);
        if (stream.Length > 16384) throw new InvalidDataException();
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Parse(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
    }

    public static WorkloadPlan Parse(string content)
    {
        var top = new HashSet<string>();
        string section = "";
        var needs = new List<WorkloadNeed>();
        var children = new HashSet<string>();
        foreach (string line in content.Split('\n'))
        {
            string value = line.TrimEnd();
            if (value.Length == 0 || value.TrimStart().StartsWith('#')) continue;
            if (value.Contains('\t')) throw new InvalidDataException();
            var pair = value.Split(':', 2);
            if (pair.Length != 2 || pair[1].Length > 0 && !pair[1].StartsWith(' ')) throw new InvalidDataException();
            string key = pair[0], item = pair[1].Trim();
            if (!key.StartsWith(' '))
            {
                if (!top.Add(key)) throw new InvalidDataException();
                section = key;
                bool valid = key switch
                {
                    "version" => item == "1",
                    "workspace" => item.Length is > 0 and <= 40 && item.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
                    "requirements" or "recovery" or "routing" or "privacy" => item == "",
                    _ => false
                };
                if (!valid) throw new InvalidDataException();
                continue;
            }
            if (section == "requirements")
            {
                if (key == "  - service" && needs.Count < 6)
                    needs.Add(new(item, 0));
                else if (needs.Count > 0 && item.All(char.IsAsciiDigit) && int.TryParse(item, out int ms) && ms > 0)
                {
                    var need = needs[^1];
                    needs[^1] = key switch
                    {
                        "    firstByteMs" when need.FirstByteMs == 0 => need with { FirstByteMs = ms },
                        "    maxGapMs" when need.MaxGapMs == null => need with { MaxGapMs = ms },
                        _ => throw new InvalidDataException()
                    };
                }
                else throw new InvalidDataException();
            }
            else if (!children.Add(section) || (section, key, item) is not
                (("routing", "  preference", "stability") or ("recovery", "  mode", "conservative") or
                 ("privacy", "  recordPayload", "false"))) throw new InvalidDataException();
        }
        if (!top.Contains("version") || top.Any(k => k is "routing" or "privacy" or "recovery" && !children.Contains(k)))
            throw new InvalidDataException();
        var plan = new WorkloadPlan(1, needs.ToArray());
        plan.Validate();
        return plan;
    }
}
