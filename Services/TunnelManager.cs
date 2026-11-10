using System.Net;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class TunnelManager
{
    public const string DefaultWireGuardExePath = @"C:\Program Files\WireGuard\wireguard.exe";
    private const string ServiceName = "WireGuardTunnel$wirenordautomation";

    private readonly INordVpnApiClient _apiClient;
    private readonly IServerCatalogService _catalogService;
    private readonly SecureStore _secureStore;
    private readonly AppSettingsService _settingsService;
    private readonly WireGuardConfigWriter _configWriter;
    private readonly WireGuardConfigStorageService _configStorage;
    private readonly FirewallKillSwitchService _firewallKillSwitchService;
    private readonly ExcludedRouteService? _excludedRouteService;
    private readonly NetworkDiagnosticsService? _networkDiagnosticsService;
    private readonly IProcessRunner _processRunner;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _killSwitchStateLock = new(1, 1);
    private string _wireGuardExePath;

    public string WireGuardExecutablePath => _wireGuardExePath;
    public event EventHandler? ConnectionStateChanged;

    public void SetWireGuardExecutablePath(string? path)
    {
        _wireGuardExePath = string.IsNullOrWhiteSpace(path)
            ? DefaultWireGuardExePath
            : path.Trim();
    }

    public TunnelManager(
        INordVpnApiClient apiClient,
        IServerCatalogService catalogService,
        SecureStore secureStore,
        AppSettingsService settingsService,
        WireGuardConfigWriter configWriter,
        WireGuardConfigStorageService configStorage,
        FirewallKillSwitchService firewallKillSwitchService,
        NetworkDiagnosticsService? networkDiagnosticsService,
        IProcessRunner processRunner,
        FileLogger logger,
        string? wireGuardExePath = null)
        : this(
            apiClient,
            catalogService,
            secureStore,
            settingsService,
            configWriter,
            configStorage,
            firewallKillSwitchService,
            networkDiagnosticsService,
            null,
            processRunner,
            logger,
            wireGuardExePath)
    {
    }

    public TunnelManager(
        INordVpnApiClient apiClient,
        IServerCatalogService catalogService,
        SecureStore secureStore,
        AppSettingsService settingsService,
        WireGuardConfigWriter configWriter,
        WireGuardConfigStorageService configStorage,
        FirewallKillSwitchService firewallKillSwitchService,
        NetworkDiagnosticsService? networkDiagnosticsService,
        ExcludedRouteService? excludedRouteService,
        IProcessRunner processRunner,
        FileLogger logger,
        string? wireGuardExePath = null)
    {
        _apiClient = apiClient;
        _catalogService = catalogService;
        _secureStore = secureStore;
        _settingsService = settingsService;
        _configWriter = configWriter;
        _configStorage = configStorage;
        _firewallKillSwitchService = firewallKillSwitchService;
        _networkDiagnosticsService = networkDiagnosticsService;
        _excludedRouteService = excludedRouteService;
        _processRunner = processRunner;
        _logger = logger;
        _wireGuardExePath = string.IsNullOrWhiteSpace(wireGuardExePath) ? DefaultWireGuardExePath : wireGuardExePath;
    }

    public async Task ConnectAsync(ServerRecord server, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Access token is required.");
        }

        var settings = _settingsService.Load();
        var options = BuildConfigOptions(settings, null);
        var privateKeyTask = GetNordLynxPrivateKeyForConnectAsync(token, ct);
        var endpointIpTask = ResolveFirewallEndpointIpAsync(server, options.ConnectionMode, ct);
        await ConnectWithPrivateKeyAsync(server, privateKeyTask, endpointIpTask, null, ct).ConfigureAwait(false);
    }

    private async Task ConnectWithPrivateKeyAsync(
        ServerRecord server,
        Task<string> privateKeyTask,
        Task<string> endpointIpTask,
        ConnectionMode? modeOverride,
        CancellationToken ct)
    {
        EnsureWireGuardInstalled();
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var privateKey = await privateKeyTask.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(privateKey))
            {
                throw new InvalidOperationException("NordLynx private key is required.");
            }

            var settings = _settingsService.Load();
            var options = BuildConfigOptions(settings, modeOverride);
            var endpointIp = await endpointIpTask.ConfigureAwait(false);
            await LogNetworkSnapshotAsync("connect-before-firewall", settings, options.ExcludedIpRanges, endpointIp, ct).ConfigureAwait(false);

            await PrepareKillSwitchForConnectionAsync(endpointIp, ct).ConfigureAwait(false);

            try
            {
                await DisconnectInternalAsync(ct, preserveExcludedRoutes: true).ConfigureAwait(false);
                await LogNetworkSnapshotAsync("connect-after-disconnect", settings, options.ExcludedIpRanges, endpointIp, ct).ConfigureAwait(false);

                var configContent = _configWriter.BuildPlainConfig(server, privateKey, options);
                var configPath = _configStorage.WriteConfig(configContent);
                _logger.Info($"WireGuard config written. Path={configPath}, Server={server.Hostname}, Endpoint={endpointIp}, ConnectionMode={options.ConnectionMode}, Dns={options.DnsServer}, Excluded={options.ExcludedIpRanges}");
                var installResult = await _processRunner
                    .RunAsync(_wireGuardExePath, $"/installtunnelservice \"{configPath}\"", ct)
                    .ConfigureAwait(false);

                if (installResult.ExitCode != 0)
                {
                    throw new InvalidOperationException($"WireGuard install failed: {installResult.StandardError}{installResult.StandardOutput}");
                }

                await WaitForTunnelRunningAsync(configPath, ct).ConfigureAwait(false);
                try
                {
                await ConfigureWindowsStartupAsync(false, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error($"WireGuard tunnel is running, but its Windows startup mode could not be configured: {ex.Message}");
                }
                await LogNetworkSnapshotAsync("connect-after-running", settings, options.ExcludedIpRanges, endpointIp, ct).ConfigureAwait(false);
                await FinalizeKillSwitchForConnectedTunnelAsync(ct).ConfigureAwait(false);

                await WaitForRecentHandshakeAsync(options.DnsServer, ct).ConfigureAwait(false);

                // The tunnel is usable once WireGuard confirms a recent handshake. Publish
                // that state before slower excluded-route and diagnostic finalization.
                UpdateConnectedServer(
                    server.Hostname,
                    endpointIp,
                    settings.SelectedServerType,
                    options.ConnectionMode,
                    options.DnsServer,
                    settings.AppliedExcludedIpRanges);

                await ApplyExcludedRoutesAsync(settings.AppliedExcludedIpRanges, options.ExcludedIpRanges, ct).ConfigureAwait(false);
                await LogNetworkSnapshotAsync("connect-after-excluded-routes", settings, options.ExcludedIpRanges, endpointIp, ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    await DisconnectInternalAsync(CancellationToken.None, preserveExcludedRoutes: true).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    _logger.Error($"Failed to stop an unsuccessful WireGuard connection: {cleanupEx.Message}");
                }

                try
                {
                    await ReconcileKillSwitchForCurrentStateAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception firewallEx)
                {
                    _logger.Error($"Failed to reconcile kill-switch after connection failure: {firewallEx.Message}");
                }

                NotifyConnectionStateChanged();

                throw;
            }

            _logger.Info($"Connected to {server.Hostname}.");
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<ServerRecord> ConnectAnyAsync(IEnumerable<ServerRecord> servers, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Access token is required.");
        }

        var settings = _settingsService.Load();
        var candidates = servers
            .Where(server => !string.IsNullOrWhiteSpace(server.Hostname))
            .GroupBy(server => server.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

        if (candidates.Length == 0)
        {
            throw new InvalidOperationException("No candidate servers were provided.");
        }

        var failures = new List<string>();
        foreach (var candidate in candidates)
        {
            try
            {
                var candidateSettings = _settingsService.Load();
                var privateKeyTask = GetNordLynxPrivateKeyForConnectAsync(token, ct);
                var endpointIpTask = ResolveFirewallEndpointIpAsync(candidate, candidateSettings.PreferredConnectionMode, ct);
                await ConnectWithPrivateKeyAsync(candidate, privateKeyTask, endpointIpTask, null, ct).ConfigureAwait(false);
                return candidate;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (settings.PreferredConnectionMode == ConnectionMode.HostnameWithIpFallback &&
                    !string.IsNullOrWhiteSpace(candidate.Station))
                {
                    try
                    {
                        var privateKeyTask = GetNordLynxPrivateKeyForConnectAsync(token, ct);
                        var endpointIpTask = ResolveFirewallEndpointIpAsync(candidate, ConnectionMode.ForceIp, ct);
                        await ConnectWithPrivateKeyAsync(candidate, privateKeyTask, endpointIpTask, ConnectionMode.ForceIp, ct).ConfigureAwait(false);
                        return candidate;
                    }
                    catch (Exception fallbackEx) when (!ct.IsCancellationRequested)
                    {
                        failures.Add($"{candidate.Hostname}: {fallbackEx.Message}");
                        _logger.Error($"Hostname connect and IP fallback both failed for {candidate.Hostname}: {fallbackEx}");
                        continue;
                    }
                }

                failures.Add($"{candidate.Hostname}: {ex.Message}");
                _logger.Error($"Connection attempt failed for {candidate.Hostname}: {ex}");
            }
        }

        throw new InvalidOperationException($"Unable to connect to any candidate server. {string.Join(" | ", failures)}");
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        EnsureWireGuardInstalled();
        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisconnectInternalAsync(ct).ConfigureAwait(false);
            await ReconcileKillSwitchForCurrentStateAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task ReconnectBestAsync(string country, string city, CancellationToken ct)
    {
        var settings = _settingsService.Load();
        var targetCountry = string.IsNullOrWhiteSpace(country) ? settings.LastCountry : country;
        var targetCity = string.IsNullOrWhiteSpace(city) ? settings.LastCity : city;

        if (string.IsNullOrWhiteSpace(targetCountry) || string.IsNullOrWhiteSpace(targetCity))
        {
            throw new InvalidOperationException("Country and city must be selected for reconnect.");
        }

        var secret = _secureStore.Load();
        if (secret is null || string.IsNullOrWhiteSpace(secret.AccessToken))
        {
            throw new InvalidOperationException("Stored access token is missing.");
        }

        IReadOnlyList<ServerRecord> candidates = Array.Empty<ServerRecord>();
        try
        {
            await _catalogService.RefreshAsync(ct).ConfigureAwait(false);
            candidates = ServerCatalogService.Sort(
                _catalogService.Filter(targetCountry, targetCity, settings.SelectedServerType),
                nameof(ServerRecord.Load),
                true);
        }
        catch (Exception ex)
        {
            _logger.Info($"Server refresh failed during reconnect. Falling back to cached catalog: {ex.Message}");
        }

        if (candidates.Count == 0)
        {
            candidates = ServerCatalogService.Sort(
                _catalogService.Filter(targetCountry, targetCity, settings.SelectedServerType),
                nameof(ServerRecord.Load),
                true);
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("No server found for the selected filters in the refreshed or cached catalog.");
        }

        await LogNetworkSnapshotAsync("reconnect-before", settings, settings.ExcludedIpRanges, settings.CurrentConnectedEndpointIp, ct).ConfigureAwait(false);
        await ConnectAnyAsync(candidates, secret.AccessToken, ct).ConfigureAwait(false);
        await LogNetworkSnapshotAsync("reconnect-after", _settingsService.Load(), _settingsService.Load().ExcludedIpRanges, _settingsService.Load().CurrentConnectedEndpointIp, ct).ConfigureAwait(false);
    }

    public async Task ReconnectCurrentAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (!status.IsConnected || string.IsNullOrWhiteSpace(status.CurrentServerHostname))
        {
            throw new InvalidOperationException("There is no active server to reconnect.");
        }

        var hostname = status.CurrentServerHostname;
        var server = _catalogService.GetByHostname(hostname);
        if (server is null)
        {
            try
            {
                await _catalogService.RefreshAsync(ct).ConfigureAwait(false);
                server = _catalogService.GetByHostname(hostname);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.Info($"Server refresh failed while resolving the active server {hostname}: {ex.Message}");
            }
        }

        if (server is null)
        {
            throw new InvalidOperationException($"The active server {hostname} was not found in the NordVPN catalog.");
        }

        var secret = _secureStore.Load();
        if (string.IsNullOrWhiteSpace(secret?.AccessToken))
        {
            throw new InvalidOperationException("Stored access token is missing.");
        }

        var settings = _settingsService.Load();
        await LogNetworkSnapshotAsync("reconnect-current-before", settings, settings.ExcludedIpRanges, settings.CurrentConnectedEndpointIp, ct).ConfigureAwait(false);
        await ConnectAsync(server, secret.AccessToken, ct).ConfigureAwait(false);
        var updatedSettings = _settingsService.Load();
        await LogNetworkSnapshotAsync("reconnect-current-after", updatedSettings, updatedSettings.ExcludedIpRanges, updatedSettings.CurrentConnectedEndpointIp, ct).ConfigureAwait(false);
    }

    public async Task<ConnectionStatus> GetStatusAsync(CancellationToken ct)
    {
        EnsureWireGuardInstalled();
        var result = await _processRunner.RunAsync("sc.exe", $"query \"{ServiceName}\"", ct).ConfigureAwait(false);
        var settings = _settingsService.Load();

        if (result.ExitCode != 0)
        {
            return new ConnectionStatus
            {
                IsConnected = false,
                TunnelName = WireGuardConfigWriter.TunnelName,
                CurrentServerHostname = settings.CurrentConnectedServerHostname,
                Message = "Disconnected",
                ServiceState = "Missing",
                RawStatusOutput = result.StandardError + result.StandardOutput
            };
        }

        var connected = result.StandardOutput.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
        return new ConnectionStatus
        {
            IsConnected = connected,
            TunnelName = WireGuardConfigWriter.TunnelName,
            CurrentServerHostname = settings.CurrentConnectedServerHostname,
            Message = connected ? "Connected" : "Disconnected",
            ServiceState = ExtractServiceState(result.StandardOutput),
            RawStatusOutput = result.StandardOutput
        };
    }

    public async Task<string> GenerateWireGuardProfileAsync(string hostname, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hostname))
            throw new ArgumentException("A NordVPN server hostname is required.", nameof(hostname));

        var server = _catalogService.GetByHostname(hostname)
            ?? throw new InvalidOperationException($"Server {hostname} was not found in the cached NordVPN catalog.");
        var secret = _secureStore.Load();
        if (string.IsNullOrWhiteSpace(secret?.AccessToken))
            throw new InvalidOperationException("A stored NordVPN access token is required to generate a profile.");

        var privateKey = await GetNordLynxPrivateKeyForConnectAsync(secret.AccessToken, ct).ConfigureAwait(false);
        var settings = _settingsService.Load();
        var options = BuildConfigOptions(settings, null);
        var profile = _configWriter.BuildPlainConfig(server, privateKey, options);
        _logger.Info($"WireGuard profile generated for export. Server={server.Hostname}, ConnectionMode={options.ConnectionMode}, Dns={options.DnsServer}.");
        return profile;
    }

    public Task EnableKillSwitchAsync(string? endpointIp, CancellationToken ct)
    {
        return _firewallKillSwitchService.EnableAsync(endpointIp, ct);
    }

    public async Task SetKillSwitchEnabledAsync(bool enabled, CancellationToken ct)
    {
        await _killSwitchStateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _settingsService.Update(settings => settings.KillSwitchEnabled = enabled);
            _logger.Info($"Kill-switch preference persisted before firewall reconciliation. Enabled={enabled}.");
            await ApplyKillSwitchForCurrentStateAsync(enabled, ct).ConfigureAwait(false);
        }
        finally
        {
            _killSwitchStateLock.Release();
        }
    }

    public async Task<bool> ReconcileKillSwitchForCurrentStateAsync(CancellationToken ct)
    {
        await _killSwitchStateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var enabled = _settingsService.Load().KillSwitchEnabled;
            await ApplyKillSwitchForCurrentStateAsync(enabled, ct).ConfigureAwait(false);
            return enabled;
        }
        finally
        {
            _killSwitchStateLock.Release();
        }
    }

    public async Task EnableKillSwitchForCurrentStateAsync(CancellationToken ct)
    {
        await _killSwitchStateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnableKillSwitchForCurrentStateCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _killSwitchStateLock.Release();
        }
    }

    private async Task ApplyKillSwitchForCurrentStateAsync(bool enabled, CancellationToken ct)
    {
        if (!enabled)
        {
            await _firewallKillSwitchService.DisableAsync(ct).ConfigureAwait(false);
            return;
        }

        await EnableKillSwitchForCurrentStateCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task PrepareKillSwitchForConnectionAsync(string endpointIp, CancellationToken ct)
    {
        await _killSwitchStateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_settingsService.Load().KillSwitchEnabled)
            {
                await _firewallKillSwitchService.EnableAsync(endpointIp, ct).ConfigureAwait(false);
                return;
            }

            await _firewallKillSwitchService.DisableAsync(ct).ConfigureAwait(false);
            await _firewallKillSwitchService.EnsureApiBootstrapAllowedAsync(ct).ConfigureAwait(false);
            _logger.Info("Kill-switch is disabled; skipping global firewall policy changes during connect.");
        }
        finally
        {
            _killSwitchStateLock.Release();
        }
    }

    private async Task FinalizeKillSwitchForConnectedTunnelAsync(CancellationToken ct)
    {
        await _killSwitchStateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_settingsService.Load().KillSwitchEnabled)
            {
                await _firewallKillSwitchService.FinalizeConnectedTunnelAsync(ct).ConfigureAwait(false);
                return;
            }

            await _firewallKillSwitchService.DisableAsync(ct).ConfigureAwait(false);
            _logger.Info("Kill-switch remained disabled while the tunnel connection was finalized.");
        }
        finally
        {
            _killSwitchStateLock.Release();
        }
    }

    private async Task EnableKillSwitchForCurrentStateCoreAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (!status.IsConnected)
        {
            await _firewallKillSwitchService.EnableAsync(null, ct).ConfigureAwait(false);
            return;
        }

        var settings = _settingsService.Load();
        var endpointIp = settings.CurrentConnectedEndpointIp;
        if (string.IsNullOrWhiteSpace(endpointIp) &&
            !string.IsNullOrWhiteSpace(settings.CurrentConnectedServerHostname))
        {
            var server = _catalogService
                .Filter(null, null, settings.LastConnectedServerType)
                .FirstOrDefault(candidate => string.Equals(
                    candidate.Hostname,
                    settings.CurrentConnectedServerHostname,
                    StringComparison.OrdinalIgnoreCase));

            if (server is not null)
            {
                endpointIp = await ResolveFirewallEndpointIpAsync(server, settings.PreferredConnectionMode, ct).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(endpointIp))
        {
            throw new InvalidOperationException("Cannot enable kill-switch for the active tunnel because the current endpoint IP is unknown. Reconnect once, then enable kill-switch again.");
        }

        await _firewallKillSwitchService.EnableAsync(endpointIp, ct).ConfigureAwait(false);
        await _firewallKillSwitchService.EnsureTunnelInterfaceAllowedAsync(ct).ConfigureAwait(false);
        await SyncExcludedRoutesAsync(ct).ConfigureAwait(false);
    }

    public Task DisableKillSwitchAsync(CancellationToken ct)
    {
        return _firewallKillSwitchService.DisableAsync(ct);
    }

    public async Task ConfigureWindowsStartupAsync(bool connectOnWindowsStart, CancellationToken ct)
    {
        var status = await _processRunner
            .RunAsync("sc.exe", $"query \"{ServiceName}\"", ct)
            .ConfigureAwait(false);
        if (IsMissingServiceResult(status))
        {
            _logger.Info($"WireGuard startup mode saved for the next tunnel installation. ConnectOnWindowsStart={connectOnWindowsStart}.");
            return;
        }

        if (status.ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to query WireGuard tunnel service: {status.StandardError}{status.StandardOutput}");
        }

        var startMode = connectOnWindowsStart ? "auto" : "demand";
        var result = await _processRunner
            .RunAsync("sc.exe", $"config \"{ServiceName}\" start= {startMode}", ct)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to configure WireGuard tunnel startup: {result.StandardError}{result.StandardOutput}");
        }

        _logger.Info($"WireGuard tunnel startup configured. ConnectOnWindowsStart={connectOnWindowsStart}, StartMode={startMode}.");
    }

    private async Task<string> GetNordLynxPrivateKeyForConnectAsync(string token, CancellationToken ct)
    {
        var secret = _secureStore.Load();

        if (secret is not null &&
            string.Equals(secret.AccessToken, token, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(secret.NordLynxPrivateKey))
        {
            _logger.Info("Using cached NordLynx private key for connection.");
            return secret.NordLynxPrivateKey;
        }

        await PrepareNordVpnApiAccessAsync(ct).ConfigureAwait(false);
        var privateKey = await _apiClient.GetNordLynxPrivateKeyAsync(token, ct).ConfigureAwait(false);
        _secureStore.Save(new AuthSecret
        {
            AccessToken = token,
            NordLynxPrivateKey = privateKey
        });
        _logger.Info("NordLynx private key fetched and cached in secure store.");
        return privateKey;
    }

    public async Task PrepareNordVpnApiAccessAsync(CancellationToken ct)
    {
        var settings = _settingsService.Load();
        if (!settings.KillSwitchEnabled)
        {
            await _firewallKillSwitchService.DisableAsync(ct).ConfigureAwait(false);
            await _firewallKillSwitchService.EnsureApiBootstrapAllowedAsync(ct).ConfigureAwait(false);
            _logger.Info("Kill-switch is disabled; API bootstrap allow rules ensured for Nord API access only.");
            return;
        }

        await _firewallKillSwitchService.EnsureApiBootstrapAllowedAsync(ct).ConfigureAwait(false);
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (status.IsConnected)
        {
            return;
        }

        await _firewallKillSwitchService.EnableApiBootstrapAsync(ct).ConfigureAwait(false);
    }

    public async Task SyncExcludedRoutesAsync(CancellationToken ct)
    {
        var settings = _settingsService.Load();
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        var desiredRanges = status.IsConnected ? settings.ExcludedIpRanges : string.Empty;
        await ApplyExcludedRoutesAsync(settings.AppliedExcludedIpRanges, desiredRanges, ct).ConfigureAwait(false);
    }

    public async Task EnsureExcludedRoutesAppliedAsync(CancellationToken ct)
    {
        if (_excludedRouteService is null)
        {
            return;
        }

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var status = await GetStatusAsync(ct).ConfigureAwait(false);
            if (!status.IsConnected)
            {
                return;
            }

            var settings = _settingsService.Load();
            var repaired = await _excludedRouteService
                .EnsureAppliedAsync(settings.AppliedExcludedIpRanges, ct)
                .ConfigureAwait(false);
            if (repaired)
            {
                _logger.Info("Missing excluded IP routes were restored for the active tunnel.");
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private void EnsureWireGuardInstalled()
    {
        if (!File.Exists(_wireGuardExePath))
        {
            throw new FileNotFoundException("WireGuard executable not found.", _wireGuardExePath);
        }
    }

    private async Task DisconnectInternalAsync(CancellationToken ct, bool preserveExcludedRoutes = false)
    {
        var result = await _processRunner
            .RunAsync(_wireGuardExePath, $"/uninstalltunnelservice {WireGuardConfigWriter.TunnelName}", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 && !IsMissingServiceResult(result))
        {
            throw new InvalidOperationException($"WireGuard uninstall failed: {result.StandardError}{result.StandardOutput}");
        }

        await WaitForTunnelStoppedAsync(ct).ConfigureAwait(false);
        if (!preserveExcludedRoutes)
        {
            var settings = _settingsService.Load();
            await ApplyExcludedRoutesAsync(settings.AppliedExcludedIpRanges, string.Empty, ct).ConfigureAwait(false);
        }
        UpdateConnectedServer(
            string.Empty,
            string.Empty,
            ServerTypeOption.Any,
            ConnectionMode.ForceIp,
            null,
            null,
            notifyStateChanged: !preserveExcludedRoutes);
        _logger.Info("Disconnected active tunnel.");
    }

    private async Task ApplyExcludedRoutesAsync(string previousRanges, string desiredRanges, CancellationToken ct)
    {
        if (_excludedRouteService is null)
        {
            return;
        }

        _logger.Info($"Excluded IP route sync requested. Previous={previousRanges}, Desired={desiredRanges}");
        await _excludedRouteService.ApplyAsync(previousRanges, desiredRanges, ct).ConfigureAwait(false);
        var settings = _settingsService.Load();
        settings.AppliedExcludedIpRanges = desiredRanges.Trim();
        _settingsService.Save(settings);
        _logger.Info($"Excluded IP route sync completed. Applied={settings.AppliedExcludedIpRanges}");
    }

    private async Task LogNetworkSnapshotAsync(string stage, AppSettings settings, string? excludedRanges, string? endpointIp, CancellationToken ct)
    {
        if (_networkDiagnosticsService is null)
        {
            return;
        }

        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(excludedRanges))
        {
            targets.AddRange(excludedRanges.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (!string.IsNullOrWhiteSpace(endpointIp))
        {
            targets.Add(endpointIp.Trim());
        }

        await _networkDiagnosticsService.LogReconnectContextAsync(stage, settings, targets, ct).ConfigureAwait(false);
    }

    private async Task WaitForTunnelRunningAsync(string configPath, CancellationToken ct)
    {
        ProcessResult? lastStatus = null;

        for (var attempt = 0; attempt < 24; attempt++)
        {
            lastStatus = await _processRunner.RunAsync("sc.exe", $"query \"{ServiceName}\"", ct).ConfigureAwait(false);
            if (lastStatus.ExitCode == 0 && lastStatus.StandardOutput.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        var qc = await _processRunner.RunAsync("sc.exe", $"qc \"{ServiceName}\"", ct).ConfigureAwait(false);
        var pathExists = File.Exists(configPath);
        var diagnostic = string.Join(
            Environment.NewLine,
            [
                "WireGuard tunnel service did not reach RUNNING state.",
                $"Config path: {configPath}",
                $"Config exists: {pathExists}",
                $"Last service query exit code: {lastStatus?.ExitCode}",
                $"Last service query output: {lastStatus?.StandardOutput}",
                $"Last service query error: {lastStatus?.StandardError}",
                $"Service configuration output: {qc.StandardOutput}",
                $"Service configuration error: {qc.StandardError}"
            ]);

        throw new InvalidOperationException(diagnostic);
    }

    private async Task WaitForTunnelStoppedAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var status = await _processRunner.RunAsync("sc.exe", $"query \"{ServiceName}\"", ct).ConfigureAwait(false);
            if (status.ExitCode != 0 ||
                status.StandardOutput.Contains("STOPPED", StringComparison.OrdinalIgnoreCase) ||
                status.StandardOutput.Contains("1060", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    private async Task WaitForRecentHandshakeAsync(string dnsServers, CancellationToken ct)
    {
        var wireGuardDirectory = Path.GetDirectoryName(_wireGuardExePath);
        var wireGuardCliPath = Path.Combine(wireGuardDirectory ?? string.Empty, "wg.exe");
        if (!File.Exists(wireGuardCliPath))
        {
            throw new FileNotFoundException("WireGuard CLI required to verify the tunnel handshake was not found.", wireGuardCliPath);
        }

        var probeIp = dnsServers
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(value => IPAddress.TryParse(value, out _));
        if (!string.IsNullOrWhiteSpace(probeIp))
        {
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                await ping.SendPingAsync(probeIp, 250).WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A reply is not required; sending traffic is enough to initiate a WireGuard handshake.
            }
        }

        ProcessResult? lastResult = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            lastResult = await _processRunner
                .RunAsync(wireGuardCliPath, $"show {WireGuardConfigWriter.TunnelName} latest-handshakes", ct)
                .ConfigureAwait(false);

            if (lastResult.ExitCode == 0 && HasRecentHandshake(lastResult.StandardOutput))
            {
                _logger.Info("WireGuard handshake verified.");
                return;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"WireGuard service is running, but no recent handshake was established. {lastResult?.StandardError}{lastResult?.StandardOutput}".Trim());
    }

    private static bool HasRecentHandshake(string output)
    {
        var newestHandshake = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields.Length >= 2 && long.TryParse(fields[1], out _))
            .Select(fields => long.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();

        return newestHandshake > 0 &&
               DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(newestHandshake) < TimeSpan.FromMinutes(2);
    }

    private void UpdateConnectedServer(
        string hostname,
        string endpointIp,
        ServerTypeOption serverType,
        ConnectionMode connectionMode,
        string? appliedDnsServer,
        string? appliedExcludedIpRanges,
        bool notifyStateChanged = true)
    {
        var settings = _settingsService.Load();
        settings.CurrentConnectedServerHostname = hostname;
        settings.CurrentConnectedEndpointIp = endpointIp;
        if (!string.IsNullOrWhiteSpace(hostname))
        {
            settings.LastServerHostname = hostname;
            settings.LastConnectedServerType = serverType;
            settings.LastConnectedConnectionMode = connectionMode;
            settings.AppliedDnsServer = string.IsNullOrWhiteSpace(appliedDnsServer)
                ? WireGuardConfigWriter.DefaultDns
                : appliedDnsServer.Trim();
            settings.AppliedExcludedIpRanges = appliedExcludedIpRanges?.Trim() ?? string.Empty;
        }
        else
        {
            settings.AppliedDnsServer = string.Empty;
            settings.AppliedExcludedIpRanges = string.Empty;
        }

        _settingsService.Save(settings);
        if (notifyStateChanged)
        {
            NotifyConnectionStateChanged();
        }
    }

    private void NotifyConnectionStateChanged()
    {
        try
        {
            ConnectionStateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.Error($"Connection state notification failed: {ex.Message}");
        }
    }

    private WireGuardConfigOptions BuildConfigOptions(AppSettings settings, ConnectionMode? modeOverride = null)
    {
        return new WireGuardConfigOptions
        {
            ConnectionMode = modeOverride ?? settings.PreferredConnectionMode,
            DnsServer = settings.DnsServer,
            ExcludedIpRanges = settings.ExcludedIpRanges
        };
    }

    private async Task<string> ResolveFirewallEndpointIpAsync(ServerRecord server, ConnectionMode mode, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(server.Station) && IPAddress.TryParse(server.Station, out _))
        {
            return server.Station;
        }

        if (mode == ConnectionMode.ForceIp)
        {
            throw new InvalidOperationException($"Server {server.Hostname} does not expose a station IP required by Force IP mode.");
        }

        var addresses = await Dns.GetHostAddressesAsync(server.Hostname, ct).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(ip => ip.AddressFamily is System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6);
        return address?.ToString() ?? throw new InvalidOperationException($"Unable to resolve endpoint IP for {server.Hostname}.");
    }

    private static string ExtractServiceState(string output)
    {
        foreach (var line in output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Contains("STATE", StringComparison.OrdinalIgnoreCase))
            {
                return line;
            }
        }

        return string.Empty;
    }

    private static bool IsMissingServiceResult(ProcessResult result)
    {
        return result.StandardError.Contains("1060", StringComparison.OrdinalIgnoreCase) ||
               result.StandardOutput.Contains("1060", StringComparison.OrdinalIgnoreCase) ||
               result.StandardError.Contains("specified service does not exist", StringComparison.OrdinalIgnoreCase) ||
               result.StandardOutput.Contains("specified service does not exist", StringComparison.OrdinalIgnoreCase);
    }
}
