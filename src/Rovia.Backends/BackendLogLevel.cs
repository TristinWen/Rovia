using System.Text.RegularExpressions;

namespace Rovia.Backends;

/// <summary>Infers backend log severity when a core writes all messages to one stream.</summary>
public static class BackendLogLevel
{
    private static readonly Regex TerminalCodes = new(
        @"(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]|[\x1b\x9b]", RegexOptions.NonBacktracking);

    public static (string Level, string Text) Normalize(string fallback, string message)
    {
        string text = message.AsSpan().IndexOfAny('\x1b', '\x9b') < 0
            ? message : TerminalCodes.Replace(message, "");
        return (Classify(fallback, text), text);
    }

    public static string Classify(string fallback, string message)
    {
        if (message.StartsWith("ERROR ", StringComparison.Ordinal) || message.StartsWith("FATAL ", StringComparison.Ordinal))
            return "ERROR";
        if (message.Contains(" FATAL ", StringComparison.OrdinalIgnoreCase) || message.Contains("[FATAL]", StringComparison.OrdinalIgnoreCase))
            return "ERROR";
        if (message.Contains(" ERROR ", StringComparison.OrdinalIgnoreCase) || message.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase))
            return "ERROR";
        if (message.Contains(" WARN ", StringComparison.OrdinalIgnoreCase) || message.Contains("[WARNING]", StringComparison.OrdinalIgnoreCase))
            return "WARN";
        if (message.Contains(" INFO ", StringComparison.OrdinalIgnoreCase) || message.Contains("[INFO]", StringComparison.OrdinalIgnoreCase))
            return "INFO";
        if (message.Contains(" DEBUG ", StringComparison.OrdinalIgnoreCase) || message.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase))
            return "DEBUG";
        return fallback;
    }
}
