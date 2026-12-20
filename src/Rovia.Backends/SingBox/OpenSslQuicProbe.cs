using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Rovia.Backends.SingBox;

/// <summary>Alternative QUIC handshake when Windows TLS closes before presenting a certificate.</summary>
internal static class OpenSslQuicProbe
{
    internal static string? Executable()
    {
        string? path = Environment.GetEnvironmentVariable("ROVIA_OPENSSL");
        if (path == null && OperatingSystem.IsWindows())
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "openssl.exe");
        return path != null && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    internal static async Task<string> CheckAsync(string executable, IPEndPoint endpoint,
        string host, string[] alpn, string hash, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
        };
        start.Environment.Clear();
        foreach (string name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(name) is string value) start.Environment[name] = value;
        foreach (var arg in new[] { "s_client", "-quic", "-alpn", string.Join(',', alpn), "-connect", endpoint.ToString(),
            "-servername", host, "-showcerts", "-no_ign_eof" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("QUIC probe unavailable.");
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.WaitForExitAsync(token);
            await errors;
            string text = await output;
            if (process.ExitCode != 0 || !text.Contains("New, TLSv1.3, Cipher is TLS_", StringComparison.Ordinal) ||
                !text.Contains("Protocol: QUIC", StringComparison.Ordinal))
                throw new AuthenticationException("No completed QUIC handshake.");
            using var certificate = X509Certificate2.CreateFromPem(text);
            if (!certificate.GetCertHashString(HashAlgorithmName.SHA256).Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new AuthenticationException("QUIC certificate mismatch.");
            return Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
        }
    }
}
