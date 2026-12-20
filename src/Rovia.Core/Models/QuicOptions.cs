namespace Rovia.Core.Models;

public sealed record QuicOptions
{
    public string[] Alpn { get; init; } = [];
    public bool Insecure { get; init; }
    public string? CertificateHash { get; init; }
    public string[] Ports { get; init; } = [];
    public int? HopSeconds { get; init; }
    public int? UpMbps { get; init; }
    public int? DownMbps { get; init; }
    public string Congestion { get; init; } = "cubic";
    public string Relay { get; init; } = "native";
}
