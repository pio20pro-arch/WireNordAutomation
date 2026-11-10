using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class NetworkDiagnosticsService
{
    private static readonly string[] FirewallRuleNames =
    [
        "WireNordAutomation Allow WireGuard Endpoint",
        "WireNordAutomation Allow Tunnel Out",
        "WireNordAutomation Allow App HTTPS",
        "WireNordAutomation Allow DHCP Out",
        "WireNordAutomation Allow DHCP In",
        "WireNordAutomation Block Outbound",
        "WireNordAutomation Block Inbound",
        "WireNordAutomation Allow Excluded IPs",
        "WireNordAutomation Allow Excluded IPs In",
        "WireNordAutomation Allow Excluded Tailscale",
        "WireNordAutomation Allow Excluded Tailscale In",
        "WireNordAutomation Allow Tailscale Transport",
        "WireNordAutomation Allow Tailscale Service",
        "WireNordAutomation Allow Tailscale IPN HTTPS"
    ];

    private readonly IProcessRunner _processRunner;
    private readonly FileLogger _logger;

    public NetworkDiagnosticsService(IProcessRunner processRunner, FileLogger logger)
    {
        _processRunner = processRunner;
        _logger = logger;
    }

    public async Task LogSnapshotAsync(string stage, IEnumerable<string>? targets, CancellationToken ct)
    {
        var targetList = targets?
            .Where(target => !string.IsNullOrWhiteSpace(target))
            .Select(target => target.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? Array.Empty<string>();

        _logger.Info($"Network diagnostic snapshot started. Stage={stage}, Targets={string.Join(",", targetList)}");

        await LogServiceStateAsync(ct).ConfigureAwait(false);
        await LogInterfaceStateAsync(ct).ConfigureAwait(false);
        await LogTargetRoutesAsync(targetList, ct).ConfigureAwait(false);
        await LogRoutePrintAndTraceAsync(targetList, ct).ConfigureAwait(false);
        await LogTcpConnectivityAsync(targetList, ct).ConfigureAwait(false);
        await LogFirewallStateAsync(ct).ConfigureAwait(false);

        _logger.Info($"Network diagnostic snapshot completed. Stage={stage}");
    }

    public async Task LogReconnectContextAsync(string stage, AppSettings settings, IEnumerable<string>? targets, CancellationToken ct)
    {
        _logger.Info(
            $"Reconnect diagnostic context. Stage={stage}, Country={settings.LastCountry}, City={settings.LastCity}, ServerType={settings.SelectedServerType}, EndpointMode={settings.PreferredConnectionMode}, Excluded={settings.ExcludedIpRanges}, AppliedExcluded={settings.AppliedExcludedIpRanges}, ConnectedHost={settings.CurrentConnectedServerHostname}, ConnectedEndpoint={settings.CurrentConnectedEndpointIp}, KillSwitch={settings.KillSwitchEnabled}, AlwaysConnect={settings.AlwaysConnectEnabled}, Fastest={settings.AlwaysChooseFastestServer}");

        await LogSnapshotAsync(stage, targets, ct).ConfigureAwait(false);
    }

    private async Task LogServiceStateAsync(CancellationToken ct)
    {
        var result = await _processRunner.RunAsync("sc.exe", "query \"WireGuardTunnel$wirenordautomation\"", ct).ConfigureAwait(false);
        _logger.Info($"Network diagnostic service query. ExitCode={result.ExitCode}, Output={Sanitize(result.StandardOutput)}, Error={Sanitize(result.StandardError)}");
    }

    private async Task LogInterfaceStateAsync(CancellationToken ct)
    {
        const string command = "Get-NetIPInterface -AddressFamily IPv4 | Sort-Object InterfaceMetric,InterfaceIndex | Select-Object InterfaceIndex,InterfaceAlias,ConnectionState,InterfaceMetric | Format-Table -AutoSize | Out-String -Width 400";
        var result = await _processRunner.RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct).ConfigureAwait(false);
        _logger.Info($"Network diagnostic IPv4 interfaces. ExitCode={result.ExitCode}, Output={Sanitize(result.StandardOutput)}, Error={Sanitize(result.StandardError)}");
    }

    private async Task LogTargetRoutesAsync(IReadOnlyList<string> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            _logger.Info("Network diagnostic target routes skipped because no targets were provided.");
            return;
        }

        var targetLiteral = string.Join("','", targets.Select(EscapePowerShellLiteral));
        var command = $$"""
$targets = @('{{targetLiteral}}')
Get-NetRoute -AddressFamily IPv4 |
  Where-Object {
    $prefix = $_.DestinationPrefix
    foreach ($target in $targets) {
      if ($prefix -eq ($target + '/32') -or $prefix -like ($target + '/*') -or $_.NextHop -eq $target) { return $true }
    }
    return $false
  } |
  Sort-Object DestinationPrefix, InterfaceIndex |
  Select-Object DestinationPrefix,NextHop,InterfaceIndex,RouteMetric,InterfaceMetric |
  Format-Table -AutoSize | Out-String -Width 400
""";

        var result = await _processRunner.RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command.Replace("\"", "\\\"", StringComparison.Ordinal)}\"", ct).ConfigureAwait(false);
        _logger.Info($"Network diagnostic target routes. Targets={string.Join(",", targets)}, ExitCode={result.ExitCode}, Output={Sanitize(result.StandardOutput)}, Error={Sanitize(result.StandardError)}");
    }

    private async Task LogFirewallStateAsync(CancellationToken ct)
    {
        foreach (var ruleName in FirewallRuleNames)
        {
            var result = await _processRunner.RunAsync("netsh.exe", $"advfirewall firewall show rule name=\"{ruleName}\"", ct).ConfigureAwait(false);
            _logger.Info($"Network diagnostic firewall rule. Rule={ruleName}, ExitCode={result.ExitCode}, Output={Sanitize(result.StandardOutput)}, Error={Sanitize(result.StandardError)}");
        }
    }

    private async Task LogRoutePrintAndTraceAsync(IReadOnlyList<string> targets, CancellationToken ct)
    {
        var ipv4Targets = targets
            .Where(IsIpv4Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ipv4Targets.Length == 0)
        {
            _logger.Info("Network diagnostic route print/tracert skipped because no IPv4 targets were provided.");
            return;
        }

        foreach (var target in ipv4Targets)
        {
            var routeResult = await _processRunner.RunAsync("route.exe", $"print {target}", ct).ConfigureAwait(false);
            _logger.Info($"Network diagnostic route print. Target={target}, ExitCode={routeResult.ExitCode}, Output={Sanitize(routeResult.StandardOutput)}, Error={Sanitize(routeResult.StandardError)}");

            var traceResult = await _processRunner.RunAsync("tracert.exe", $"-d -h 12 -w 1000 {target}", ct).ConfigureAwait(false);
            _logger.Info($"Network diagnostic tracert. Target={target}, ExitCode={traceResult.ExitCode}, Output={Sanitize(traceResult.StandardOutput)}, Error={Sanitize(traceResult.StandardError)}");
        }
    }

    private async Task LogTcpConnectivityAsync(IReadOnlyList<string> targets, CancellationToken ct)
    {
        var ipv4Targets = targets
            .Where(IsIpv4Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ipv4Targets.Length == 0)
        {
            return;
        }

        foreach (var target in ipv4Targets)
        {
            foreach (var port in new[] { 80, 443 })
            {
                var command = $"Test-NetConnection -ComputerName {target} -Port {port} -InformationLevel Detailed | Select-Object ComputerName,RemoteAddress,InterfaceAlias,SourceAddress,SelectedNetRoute,TcpTestSucceeded,PingSucceeded | Format-List | Out-String -Width 400";
                var result = await _processRunner
                    .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct)
                    .ConfigureAwait(false);
                _logger.Info($"Network diagnostic tcp probe. Target={target}, Port={port}, ExitCode={result.ExitCode}, Output={Sanitize(result.StandardOutput)}, Error={Sanitize(result.StandardError)}");
            }
        }
    }

    private static string EscapePowerShellLiteral(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    private static bool IsIpv4Address(string value)
    {
        return System.Net.IPAddress.TryParse(value, out var address) &&
               address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
    }

    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "<empty>";
        }

        var text = value.Replace(Environment.NewLine, " | ", StringComparison.Ordinal).Trim();
        return text.Length > 3500 ? text[..3500] + "..." : text;
    }
}
