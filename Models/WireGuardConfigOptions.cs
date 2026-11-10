namespace WireNordAutomation.Models;

public sealed class WireGuardConfigOptions
{
    public ConnectionMode ConnectionMode { get; init; } = ConnectionMode.ForceIp;
    public string DnsServer { get; init; } = "49.12.222.213";
    public string ExcludedIpRanges { get; init; } = string.Empty;
}
