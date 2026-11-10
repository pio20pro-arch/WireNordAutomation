using System.Text;
using System.Net;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class WireGuardConfigWriter
{
    public const string TunnelName = "wirenordautomation";
    public const string DefaultDns = "49.12.222.213";
    private const string SplitTunnelAllowedIps = "0.0.0.0/1, 128.0.0.0/1, ::/1, 8000::/1";
    private const string TunnelAddress = "10.5.0.2/16";
    private const int Port = 51820;
    private const int KeepAliveSeconds = 25;

    public WireGuardConfigWriter(FileLogger? logger = null)
    {
    }

    public string BuildPlainConfig(ServerRecord server, string privateKey, WireGuardConfigOptions options)
    {
        var endpointHost = ResolveEndpointHost(server, options.ConnectionMode);
        var dnsValue = string.IsNullOrWhiteSpace(options.DnsServer) ? DefaultDns : options.DnsServer.Trim();
        var builder = new StringBuilder();
        builder.AppendLine("[Interface]");
        builder.AppendLine($"PrivateKey = {privateKey}");
        builder.AppendLine($"Address = {TunnelAddress}");
        builder.AppendLine($"DNS = {dnsValue}");
        builder.AppendLine();
        builder.AppendLine("[Peer]");
        builder.AppendLine($"PublicKey = {server.PublicKey}");
        builder.AppendLine($"AllowedIPs = {SplitTunnelAllowedIps}");
        builder.AppendLine($"Endpoint = {endpointHost}:{Port}");
        builder.AppendLine($"PersistentKeepalive = {KeepAliveSeconds}");
        return builder.ToString();
    }

    public string ResolveEndpointHost(ServerRecord server, ConnectionMode connectionMode)
    {
        return connectionMode switch
        {
            ConnectionMode.ForceIp => ResolveEndpointIp(server),
            ConnectionMode.ForceHostname => RequireValue(server.Hostname, "Server hostname is missing."),
            _ => !string.IsNullOrWhiteSpace(server.Hostname)
                ? RequireValue(server.Hostname, "Server hostname is missing.")
                : ResolveEndpointIp(server)
        };
    }

    public string ResolveEndpointIp(ServerRecord server)
    {
        if (!string.IsNullOrWhiteSpace(server.Station) && IPAddress.TryParse(server.Station, out _))
        {
            return server.Station;
        }

        if (IPAddress.TryParse(server.Hostname, out _))
        {
            return server.Hostname;
        }

        throw new InvalidOperationException($"Server {server.Hostname} does not expose a station IP for Force IP mode.");
    }

    private static string RequireValue(string value, string errorMessage)
    {
        return string.IsNullOrWhiteSpace(value) ? throw new InvalidOperationException(errorMessage) : value.Trim();
    }
}
