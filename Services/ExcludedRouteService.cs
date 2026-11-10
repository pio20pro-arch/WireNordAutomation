using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace WireNordAutomation.Services;

public sealed class ExcludedRouteService
{
    private const string ExcludedFirewallRuleName = "WireNordAutomation Allow Excluded IPs";
    private const string ExcludedFirewallInboundRuleName = "WireNordAutomation Allow Excluded IPs In";
    private const string TunnelInterfaceAlias = "wirenordautomation";

    private readonly IProcessRunner _processRunner;
    private readonly FileLogger _logger;

    public ExcludedRouteService(IProcessRunner processRunner, FileLogger logger)
    {
        _processRunner = processRunner;
        _logger = logger;
    }

    public async Task ApplyAsync(string previousRanges, string desiredRanges, CancellationToken ct)
    {
        var previous = Parse(previousRanges);
        var desired = Parse(desiredRanges);

        foreach (var route in previous.Concat(desired).Distinct())
        {
            await DeleteRouteAsync(route, ct).ConfigureAwait(false);
        }

        if (desired.Count == 0)
        {
            await UpdateFirewallAllowRuleAsync(Array.Empty<ExcludedIpv4Route>(), ct).ConfigureAwait(false);
            _logger.Info("Excluded IP routes cleared.");
            return;
        }

        foreach (var route in desired)
        {
            await AddRouteAsync(route, ct).ConfigureAwait(false);
        }

        await UpdateFirewallAllowRuleAsync(desired, ct).ConfigureAwait(false);
        _logger.Info($"Excluded IP routes applied with system routes. Count={desired.Count}.");
    }

    public async Task<bool> EnsureAppliedAsync(string ranges, CancellationToken ct)
    {
        var desired = Parse(ranges);
        if (desired.Count == 0)
        {
            return false;
        }

        var expectedPrefixes = string.Join(", ", desired.Select(route => $"'{route.DestinationPrefix}'"));
        var command = $$"""
$expected = @({{expectedPrefixes}})
$actual = @(Get-NetRoute -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
  Where-Object { $_.InterfaceAlias -ne '{{TunnelInterfaceAlias}}' } |
  Select-Object -ExpandProperty DestinationPrefix)
@($expected | Where-Object { $_ -notin $actual }) -join ','
""";

        var result = await _processRunner
            .RunAsync(
                "powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -Command \"{command.Replace("\"", "\\\"", StringComparison.Ordinal)}\"",
                ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Unable to verify excluded IP routes: {result.StandardError}{result.StandardOutput}");
        }

        var missing = result.StandardOutput.Trim();
        if (string.IsNullOrWhiteSpace(missing))
        {
            return false;
        }

        _logger.Info($"Excluded IP route repair required. Missing={missing}.");
        await ApplyAsync(ranges, ranges, ct).ConfigureAwait(false);
        return true;
    }

    private static IReadOnlyList<ExcludedIpv4Route> Parse(string ranges)
    {
        if (string.IsNullOrWhiteSpace(ranges))
        {
            return Array.Empty<ExcludedIpv4Route>();
        }

        return ranges
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseRoute)
            .Distinct()
            .ToArray();
    }

    private async Task DeleteRouteAsync(ExcludedIpv4Route route, CancellationToken ct)
    {
        var result = await _processRunner
            .RunAsync("route.exe", $"delete {route.Network} mask {route.Mask}", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 && !IsMissingRouteResult(result))
        {
            throw new InvalidOperationException($"Unable to delete excluded route {route.Network}/{route.PrefixLength}: {result.StandardError}{result.StandardOutput}");
        }
    }

    private async Task AddRouteAsync(ExcludedIpv4Route route, CancellationToken ct)
    {
        var resolvedRoute = await ResolvePreferredRouteAsync(route, ct).ConfigureAwait(false);
        var nextHop = string.IsNullOrWhiteSpace(resolvedRoute.NextHop) ? "0.0.0.0" : resolvedRoute.NextHop;
        var command =
            $"New-NetRoute -DestinationPrefix '{route.DestinationPrefix}' -InterfaceIndex {resolvedRoute.InterfaceIndex} -NextHop '{nextHop}' -RouteMetric 1 -PolicyStore ActiveStore -Confirm:$false";

        var result = await _processRunner
            .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Unable to add excluded route {route.DestinationPrefix} via {nextHop} on interface {resolvedRoute.InterfaceIndex}: {result.StandardError}{result.StandardOutput}");
        }

        _logger.Info(
            $"Excluded IP route added. Destination={route.DestinationPrefix}, InterfaceIndex={resolvedRoute.InterfaceIndex}, InterfaceAlias={resolvedRoute.InterfaceAlias}, NextHop={nextHop}, SourcePrefix={resolvedRoute.SourcePrefix}.");
    }

    private async Task UpdateFirewallAllowRuleAsync(IReadOnlyList<ExcludedIpv4Route> desired, CancellationToken ct)
    {
        await DeleteFirewallAllowRuleAsync(ct).ConfigureAwait(false);
        if (desired.Count == 0)
        {
            _logger.Info("Excluded IP firewall allow rule cleared.");
            return;
        }

        var remoteAddresses = string.Join(",", desired.Select(route => route.FirewallRemoteAddress));
        var outboundTask = _processRunner.RunAsync(
            "netsh.exe",
            $"advfirewall firewall add rule name=\"{ExcludedFirewallRuleName}\" dir=out action=allow remoteip={remoteAddresses} profile=any",
            ct);
        var inboundTask = _processRunner.RunAsync(
            "netsh.exe",
            $"advfirewall firewall add rule name=\"{ExcludedFirewallInboundRuleName}\" dir=in action=allow remoteip={remoteAddresses} profile=any",
            ct);

        var results = await Task.WhenAll(outboundTask, inboundTask).ConfigureAwait(false);
        if (results[0].ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to add excluded IP firewall allow rule for {remoteAddresses}: {results[0].StandardError}{results[0].StandardOutput}");
        }

        if (results[1].ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to add inbound excluded IP firewall allow rule for {remoteAddresses}: {results[1].StandardError}{results[1].StandardOutput}");
        }

        _logger.Info($"Excluded IP firewall allow rules applied. RemoteAddress={remoteAddresses}.");

    }

    private async Task DeleteFirewallAllowRuleAsync(CancellationToken ct)
    {
        await DeleteFirewallRuleByNameAsync(ExcludedFirewallRuleName, ct).ConfigureAwait(false);
        await DeleteFirewallRuleByNameAsync(ExcludedFirewallInboundRuleName, ct).ConfigureAwait(false);
    }

    private async Task<ResolvedRoute> ResolvePreferredRouteAsync(ExcludedIpv4Route route, CancellationToken ct)
    {
        var command = $$"""
$target = '{{route.Network}}'
$routes = Get-NetRoute -AddressFamily IPv4 -ErrorAction SilentlyContinue |
  Where-Object { $_.InterfaceAlias -ne '{{TunnelInterfaceAlias}}' }

$candidates = foreach ($entry in $routes) {
  $prefix = $entry.DestinationPrefix
  $parts = $prefix -split '/'
  if ($parts.Length -ne 2) { continue }
  $network = $parts[0]
  $prefixLength = [int]$parts[1]
  try {
    $mask = if ($prefixLength -eq 0) { [uint32]0 } else { [uint32]::MaxValue -shl (32 - $prefixLength) }
    $targetBytes = [System.Net.IPAddress]::Parse($target).GetAddressBytes()
    [array]::Reverse($targetBytes)
    $targetUInt = [BitConverter]::ToUInt32($targetBytes, 0)
    $networkBytes = [System.Net.IPAddress]::Parse($network).GetAddressBytes()
    [array]::Reverse($networkBytes)
    $networkUInt = [BitConverter]::ToUInt32($networkBytes, 0)
    if (($targetUInt -band $mask) -ne $networkUInt) { continue }
  } catch {
    continue
  }

  [pscustomobject]@{
    DestinationPrefix = $entry.DestinationPrefix
    PrefixLength = $prefixLength
    NextHop = $entry.NextHop
    InterfaceIndex = $entry.InterfaceIndex
    InterfaceAlias = $entry.InterfaceAlias
    EffectiveMetric = ($entry.RouteMetric + $entry.InterfaceMetric)
  }
}

$best = $candidates |
  Sort-Object @{Expression='PrefixLength';Descending=$true}, @{Expression='EffectiveMetric';Descending=$false}, @{Expression='InterfaceIndex';Descending=$false} |
  Select-Object -First 1

if ($null -eq $best) {
  throw "No non-tunnel route found for $target"
}

'{0}|{1}|{2}|{3}' -f $best.InterfaceIndex, $best.InterfaceAlias, $best.NextHop, $best.DestinationPrefix
""";

        var result = await _processRunner
            .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command.Replace("\"", "\\\"", StringComparison.Ordinal)}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to resolve excluded route path for {route.DestinationPrefix}: {result.StandardError}{result.StandardOutput}");
        }

        var line = result.StandardOutput
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault();

        if (string.IsNullOrWhiteSpace(line))
        {
            throw new InvalidOperationException($"No route resolution output produced for excluded route {route.DestinationPrefix}.");
        }

        var parts = line.Split('|');
        if (parts.Length < 4 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var interfaceIndex))
        {
            throw new InvalidOperationException($"Unexpected route resolution output for excluded route {route.DestinationPrefix}: {line}");
        }

        return new ResolvedRoute(interfaceIndex, parts[1], parts[2], parts[3]);
    }

    private async Task DeleteFirewallRuleByNameAsync(string ruleName, CancellationToken ct)
    {
        var result = await _processRunner
            .RunAsync("netsh.exe", $"advfirewall firewall delete rule name=\"{ruleName}\"", ct)
            .ConfigureAwait(false);
        if (result.ExitCode != 0 &&
            !result.StandardOutput.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase) &&
            !result.StandardError.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unable to delete firewall rule {ruleName}: {result.StandardError}{result.StandardOutput}");
        }
    }

    private static bool IsMissingRouteResult(ProcessResult result)
    {
        return result.StandardOutput.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               result.StandardError.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
               result.StandardOutput.Contains("Nie", StringComparison.OrdinalIgnoreCase) ||
               result.StandardError.Contains("Nie", StringComparison.OrdinalIgnoreCase);
    }

    private static ExcludedIpv4Route ParseRoute(string token)
    {
        var parts = token.Split('/', 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new InvalidOperationException($"Excluded routes support IPv4 only. Invalid value: {token}");
        }

        var prefixLength = parts.Length == 2
            ? int.Parse(parts[1], CultureInfo.InvariantCulture)
            : 32;

        if (prefixLength < 0 || prefixLength > 32)
        {
            throw new InvalidOperationException($"Invalid IPv4 prefix length in excluded route: {token}");
        }

        var mask = PrefixToMask(prefixLength);
        var network = ToUInt32(address) & ToUInt32(mask);
        return new ExcludedIpv4Route(ToIpAddress(network).ToString(), mask.ToString(), prefixLength);
    }

    private static IPAddress PrefixToMask(int prefixLength)
    {
        var mask = prefixLength == 0 ? 0u : uint.MaxValue << (32 - prefixLength);
        return ToIpAddress(mask);
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress ToIpAddress(uint value)
    {
        return new IPAddress([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
    }
}

internal sealed record ExcludedIpv4Route(string Network, string Mask, int PrefixLength)
{
    public string DestinationPrefix => $"{Network}/{PrefixLength}";

    public string FirewallRemoteAddress => PrefixLength == 32 ? Network : DestinationPrefix;
}

internal sealed record ResolvedRoute(int InterfaceIndex, string InterfaceAlias, string NextHop, string SourcePrefix);
