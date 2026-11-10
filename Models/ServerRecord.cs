namespace WireNordAutomation.Models;

public sealed class ServerRecord
{
    public string Hostname { get; set; } = string.Empty;
    public string Station { get; set; } = string.Empty;
    public int Load { get; set; }
    public string Country { get; set; } = string.Empty;
    public string CountryCode { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public double DistanceKm { get; set; }
    public long? PingMs { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public IReadOnlyList<string> GroupAliases { get; set; } = Array.Empty<string>();
    public string Name => Hostname.Split('.', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Hostname;
    public string GroupAliasesDisplay => string.Join(", ", GroupAliases);

    public bool ContainsServerType(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        return GroupAliases.Contains(alias.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    public bool MatchesServerType(ServerTypeOption serverType)
    {
        return serverType switch
        {
            ServerTypeOption.Any => true,
            ServerTypeOption.Standard => ContainsServerType("standard"),
            ServerTypeOption.P2P => ContainsServerType("p2p"),
            ServerTypeOption.Dedicated => ContainsServerType("dedicated"),
            ServerTypeOption.Onion => ContainsServerType("onion"),
            ServerTypeOption.Double => ContainsServerType("double"),
            _ => true
        };
    }
}
