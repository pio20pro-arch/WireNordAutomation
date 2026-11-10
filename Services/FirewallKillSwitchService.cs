namespace WireNordAutomation.Services;

public sealed class FirewallKillSwitchService
{
    private const string RulePrefix = "WireNordAutomation";
    private const string TunnelInterfaceAlias = "wirenordautomation";
    private const string TailscaleServiceRuleName = $"{RulePrefix} Allow Tailscale Service";
    private const string TailscaleIpnHttpsRuleName = $"{RulePrefix} Allow Tailscale IPN HTTPS";
    private readonly IProcessRunner _processRunner;
    private readonly FileLogger _logger;
    private readonly string? _applicationPath;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    public FirewallKillSwitchService(IProcessRunner processRunner, FileLogger logger)
    {
        _processRunner = processRunner;
        _logger = logger;
        _applicationPath = Environment.ProcessPath;
    }

    public async Task EnableAsync(string? endpointIp, CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var command in BuildRuleCommands(endpointIp, includeApiBootstrap: false))
            {
                await RunNetshAsync(command, ct).ConfigureAwait(false);
            }

            await AddDnsBootstrapAllowRulesAsync(ct).ConfigureAwait(false);
            await EnsureTailscaleOutgoingRuleAsync(ct).ConfigureAwait(false);

            _logger.Info(endpointIp is null
                ? "Firewall kill-switch enabled in block-only mode."
                : $"Firewall kill-switch enabled for endpoint {endpointIp}.");
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task EnableApiBootstrapAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var command in BuildRuleCommands(null, includeApiBootstrap: true))
            {
                await RunNetshAsync(command, ct).ConfigureAwait(false);
            }

            await AddDnsBootstrapAllowRulesAsync(ct).ConfigureAwait(false);
            await EnsureTailscaleOutgoingRuleAsync(ct).ConfigureAwait(false);
            _logger.Info("Firewall kill-switch enabled with NordVPN API bootstrap exceptions.");
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task EnsureTunnelInterfaceAllowedAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AddTunnelInterfaceAllowRuleAsync(required: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task FinalizeConnectedTunnelAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow App HTTPS", ct).ConfigureAwait(false);
            await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow DNS UDP", ct).ConfigureAwait(false);
            await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow DNS TCP", ct).ConfigureAwait(false);
            await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow DHCP Out", ct).ConfigureAwait(false);
            await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow DHCP In", ct).ConfigureAwait(false);
            await AddTunnelInterfaceAllowRuleAsync(required: true, ct).ConfigureAwait(false);
            _logger.Info("Firewall kill-switch finalized for active tunnel; endpoint UDP and tunnel interface rules remain enabled.");
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task EnsureAppHttpsAllowedAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AddAppHttpsAllowRuleAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task EnsureApiBootstrapAllowedAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AddAppHttpsAllowRuleAsync(ct).ConfigureAwait(false);
            await AddDnsBootstrapAllowRulesAsync(ct).ConfigureAwait(false);
            _logger.Info("Firewall API bootstrap allow rules ensured for WireNordAutomation.");
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public async Task DisableAsync(CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var ruleName in RuleNames)
            {
                await _processRunner.RunAsync("netsh.exe", $"advfirewall firewall delete rule name=\"{ruleName}\"", ct).ConfigureAwait(false);
            }

            await RunNetshAsync("advfirewall set allprofiles firewallpolicy blockinbound,allowoutbound", ct).ConfigureAwait(false);
            _logger.Info("Firewall kill-switch disabled.");
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    public IReadOnlyList<string> BuildRuleCommands(string? endpointIp)
    {
        return BuildRuleCommands(endpointIp, includeApiBootstrap: true);
    }

    public IReadOnlyList<string> BuildRuleCommands(string? endpointIp, bool includeApiBootstrap)
    {
        var commands = new List<string>();

        commands.Add("advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound");

        foreach (var ruleName in RebuildRuleNames)
        {
            commands.Add($"advfirewall firewall delete rule name=\"{ruleName}\"");
        }

        if (!string.IsNullOrWhiteSpace(endpointIp))
        {
            commands.Add($"advfirewall firewall add rule name=\"{RulePrefix} Allow WireGuard Endpoint\" dir=out action=allow protocol=UDP remoteip={endpointIp} remoteport=51820 profile=any");
        }

        if (includeApiBootstrap)
        {
            commands.Add(BuildAppHttpsAllowArguments());
        }

        commands.Add($"advfirewall firewall add rule name=\"{RulePrefix} Allow DHCP Out\" dir=out action=allow protocol=UDP remoteport=67,68 profile=any");
        commands.Add($"advfirewall firewall add rule name=\"{RulePrefix} Allow DHCP In\" dir=in action=allow protocol=UDP localport=67,68 profile=any");

        return commands;
    }

    private static IReadOnlyList<string> RuleNames =>
    [
        $"{RulePrefix} Allow WireGuard Endpoint",
        $"{RulePrefix} Allow Tunnel Out",
        $"{RulePrefix} Allow App HTTPS",
        $"{RulePrefix} Allow DNS UDP",
        $"{RulePrefix} Allow DNS TCP",
        $"{RulePrefix} Allow DHCP Out",
        $"{RulePrefix} Allow DHCP In",
        TailscaleServiceRuleName,
        TailscaleIpnHttpsRuleName
    ];

    private static IReadOnlyList<string> RebuildRuleNames =>
    [
        $"{RulePrefix} Allow WireGuard Endpoint",
        $"{RulePrefix} Allow Tunnel Out",
        $"{RulePrefix} Allow App HTTPS",
        $"{RulePrefix} Allow DNS UDP",
        $"{RulePrefix} Allow DNS TCP",
        $"{RulePrefix} Allow DHCP Out",
        $"{RulePrefix} Allow DHCP In",
        TailscaleServiceRuleName,
        TailscaleIpnHttpsRuleName
    ];

    private async Task RunNetshAsync(string arguments, CancellationToken ct)
    {
        var result = await _processRunner.RunAsync("netsh.exe", arguments, ct).ConfigureAwait(false);
        if (result.ExitCode != 0 &&
            !result.StandardOutput.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase) &&
            !result.StandardError.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Firewall rule command failed: {arguments} | {result.StandardError}{result.StandardOutput}");
        }
    }

    private async Task AddTunnelInterfaceAllowRuleAsync(bool required, CancellationToken ct)
    {
        await DeleteFirewallRuleByNameAsync($"{RulePrefix} Allow Tunnel Out", ct).ConfigureAwait(false);

        var command = $"New-NetFirewallRule -DisplayName '{RulePrefix} Allow Tunnel Out' -Direction Outbound -Action Allow -InterfaceAlias '{TunnelInterfaceAlias}' -Profile Any | Out-Null";
        var result = await _processRunner
            .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            if (!required)
            {
                _logger.Info($"Firewall tunnel interface rule deferred: {result.StandardError}{result.StandardOutput}");
                return;
            }

            throw new InvalidOperationException($"Firewall tunnel interface rule command failed: {result.StandardError}{result.StandardOutput}");
        }
    }

    private async Task AddAppHttpsAllowRuleAsync(CancellationToken ct)
    {
        await RunNetshAsync($"advfirewall firewall delete rule name=\"{RulePrefix} Allow App HTTPS\"", ct).ConfigureAwait(false);
        await RunNetshAsync(BuildAppHttpsAllowArguments(), ct).ConfigureAwait(false);
        _logger.Info("Firewall app HTTPS allow rule ensured for WireNordAutomation.");
    }

    private async Task AddDnsBootstrapAllowRulesAsync(CancellationToken ct)
    {
        var dnsServers = await GetDnsBootstrapServersAsync(ct).ConfigureAwait(false);
        if (dnsServers.Count == 0)
        {
            _logger.Info("Firewall DNS bootstrap allow rules skipped because no DNS servers were detected.");
            return;
        }

        var remoteIps = string.Join(",", dnsServers);
        await RunNetshAsync($"advfirewall firewall delete rule name=\"{RulePrefix} Allow DNS UDP\"", ct).ConfigureAwait(false);
        await RunNetshAsync($"advfirewall firewall delete rule name=\"{RulePrefix} Allow DNS TCP\"", ct).ConfigureAwait(false);
        await Task.WhenAll(
            RunNetshAsync($"advfirewall firewall add rule name=\"{RulePrefix} Allow DNS UDP\" dir=out action=allow protocol=UDP remoteip={remoteIps} remoteport=53 profile=any", ct),
            RunNetshAsync($"advfirewall firewall add rule name=\"{RulePrefix} Allow DNS TCP\" dir=out action=allow protocol=TCP remoteip={remoteIps} remoteport=53 profile=any", ct)).ConfigureAwait(false);
        _logger.Info($"Firewall DNS bootstrap allow rules ensured. RemoteIPs={remoteIps}.");
    }

    private async Task EnsureTailscaleOutgoingRuleAsync(CancellationToken ct)
    {
        if (!await IsTailscaleInstalledAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        var tailscaleDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Tailscale");
        var servicePath = Path.Combine(tailscaleDirectory, "tailscaled.exe");
        var ipnPath = Path.Combine(tailscaleDirectory, "tailscale-ipn.exe");

        if (!File.Exists(servicePath) || !File.Exists(ipnPath))
        {
            throw new FileNotFoundException(
                $"Tailscale is installed, but its executables were not found in '{tailscaleDirectory}'. " +
                "Kill-switch cannot safely preserve Tailscale connectivity.");
        }

        await DeleteFirewallRuleByNameAsync(TailscaleServiceRuleName, ct).ConfigureAwait(false);
        await DeleteFirewallRuleByNameAsync(TailscaleIpnHttpsRuleName, ct).ConfigureAwait(false);
        await RunNetshAsync(
            $"advfirewall firewall add rule name=\"{TailscaleServiceRuleName}\" dir=out action=allow program=\"{servicePath}\" profile=any enable=yes",
            ct).ConfigureAwait(false);
        await RunNetshAsync(
            $"advfirewall firewall add rule name=\"{TailscaleIpnHttpsRuleName}\" dir=out action=allow program=\"{ipnPath}\" protocol=TCP remoteport=443 profile=any enable=yes",
            ct).ConfigureAwait(false);

        _logger.Info(
            $"Tailscale kill-switch exceptions ensured. Service={servicePath}, IPN={ipnPath}, IPNRemotePort=443.");
    }

    private async Task<bool> IsTailscaleInstalledAsync(CancellationToken ct)
    {
        const string command = "Get-Service -Name 'Tailscale' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Name";
        var result = await _processRunner
            .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(result.StandardOutput);
    }

    private async Task<IReadOnlyList<string>> GetDnsBootstrapServersAsync(CancellationToken ct)
    {
        const string command = "$dns = Get-DnsClientServerAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Select-Object -ExpandProperty ServerAddresses; $dns + @('49.12.222.213') | Where-Object { $_ } | Select-Object -Unique";
        var result = await _processRunner
            .RunAsync("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            _logger.Info($"DNS bootstrap server detection failed: {result.StandardError}{result.StandardOutput}");
            return ["49.12.222.213"];
        }

        var servers = result.StandardOutput
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsIpv4Address)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return servers.Length == 0 ? ["49.12.222.213"] : servers;
    }

    private static bool IsIpv4Address(string value)
    {
        return System.Net.IPAddress.TryParse(value, out var address) &&
               address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
    }

    private string BuildAppHttpsAllowArguments()
    {
        return !string.IsNullOrWhiteSpace(_applicationPath)
            ? $"advfirewall firewall add rule name=\"{RulePrefix} Allow App HTTPS\" dir=out action=allow program=\"{_applicationPath}\" protocol=TCP remoteport=443 profile=any"
            : $"advfirewall firewall add rule name=\"{RulePrefix} Allow App HTTPS\" dir=out action=allow protocol=TCP remoteport=443 profile=any";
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
}
