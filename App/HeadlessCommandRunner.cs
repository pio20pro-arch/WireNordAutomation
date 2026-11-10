using System.Text.Json;
using WireNordAutomation.Models;
using WireNordAutomation.Services;

namespace WireNordAutomation.App;

internal sealed class HeadlessCommandRunner
{
    private readonly LaunchOptions _options;
    private readonly SecureStore _secureStore;
    private readonly AppSettingsService _settingsService;
    private readonly IServerCatalogService _catalogService;
    private readonly TunnelManager _tunnelManager;
    private readonly NetworkDiagnosticsService _networkDiagnosticsService;
    private readonly FileLogger _logger;

    public HeadlessCommandRunner(
        LaunchOptions options,
        SecureStore secureStore,
        AppSettingsService settingsService,
        IServerCatalogService catalogService,
        TunnelManager tunnelManager,
        NetworkDiagnosticsService networkDiagnosticsService,
        FileLogger logger)
    {
        _options = options;
        _secureStore = secureStore;
        _settingsService = settingsService;
        _catalogService = catalogService;
        _tunnelManager = tunnelManager;
        _networkDiagnosticsService = networkDiagnosticsService;
        _logger = logger;
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        HeadlessResult result;

        try
        {
            result = _options.HeadlessOperation switch
            {
                HeadlessOperation.Refresh => await RunRefreshAsync(ct),
                HeadlessOperation.ConnectBest => await RunConnectBestAsync(ct),
                HeadlessOperation.Disconnect => await RunDisconnectAsync(ct),
                HeadlessOperation.Status => await RunStatusAsync(ct),
                HeadlessOperation.DiagnoseNetwork => await RunNetworkDiagnosticAsync(ct),
                _ => HeadlessResult.Fail("No headless operation was selected.")
            };
        }
        catch (Exception ex)
        {
            _logger.Error(ex.ToString());
            result = HeadlessResult.Fail(ex.Message);
        }

        WriteResult(result);
        return result.Success ? 0 : 1;
    }

    private async Task<HeadlessResult> RunRefreshAsync(CancellationToken ct)
    {
        SaveTokenIfProvided();
        var servers = await _catalogService.RefreshAsync(ct).ConfigureAwait(false);
        return HeadlessResult.Ok("Refresh completed.", new Dictionary<string, object?>
        {
            ["serverCount"] = servers.Count
        });
    }

    private async Task<HeadlessResult> RunConnectBestAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_options.Token))
        {
            throw new InvalidOperationException("Headless connect requires --token=...");
        }

        if (string.IsNullOrWhiteSpace(_options.Country) || string.IsNullOrWhiteSpace(_options.City))
        {
            throw new InvalidOperationException("Headless connect requires --country=... and --city=...");
        }

        SaveTokenIfProvided();
        await _catalogService.RefreshAsync(ct).ConfigureAwait(false);
        var server = _catalogService.GetBestServer(_options.Country, _options.City)
            ?? throw new InvalidOperationException("No server found for the selected country and city.");

        await _tunnelManager.ConnectAsync(server, _options.Token, ct).ConfigureAwait(false);
        var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
        return HeadlessResult.Ok("Connect completed.", new Dictionary<string, object?>
        {
            ["hostname"] = server.Hostname,
            ["country"] = server.Country,
            ["city"] = server.City,
            ["connected"] = status.IsConnected
        });
    }

    private async Task<HeadlessResult> RunDisconnectAsync(CancellationToken ct)
    {
        await _tunnelManager.DisconnectAsync(ct).ConfigureAwait(false);
        var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
        return HeadlessResult.Ok("Disconnect completed.", new Dictionary<string, object?>
        {
            ["connected"] = status.IsConnected
        });
    }

    private async Task<HeadlessResult> RunStatusAsync(CancellationToken ct)
    {
        var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
        return HeadlessResult.Ok("Status collected.", new Dictionary<string, object?>
        {
            ["connected"] = status.IsConnected,
            ["currentServer"] = status.CurrentServerHostname,
            ["message"] = status.Message
        });
    }

    private async Task<HeadlessResult> RunNetworkDiagnosticAsync(CancellationToken ct)
    {
        SaveTokenIfProvided();
        var settings = _settingsService.Load();
        var targets = ParseDiagnosticTargets(settings);

        await _networkDiagnosticsService.LogReconnectContextAsync("before", settings, targets, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(settings.LastCountry) || string.IsNullOrWhiteSpace(settings.LastCity))
        {
            throw new InvalidOperationException("Network diagnostics require saved country and city so reconnect can be reproduced.");
        }

        await _tunnelManager.ReconnectBestAsync(settings.LastCountry, settings.LastCity, ct).ConfigureAwait(false);

        var afterSettings = _settingsService.Load();
        await _networkDiagnosticsService.LogReconnectContextAsync("after", afterSettings, targets, ct).ConfigureAwait(false);

        var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
        return HeadlessResult.Ok("Network diagnostics completed.", new Dictionary<string, object?>
        {
            ["connected"] = status.IsConnected,
            ["currentServer"] = status.CurrentServerHostname,
            ["targets"] = targets,
            ["country"] = afterSettings.LastCountry,
            ["city"] = afterSettings.LastCity,
            ["excluded"] = afterSettings.ExcludedIpRanges,
            ["appliedExcluded"] = afterSettings.AppliedExcludedIpRanges
        });
    }

    private static string[] ParseDiagnosticTargets(AppSettings settings)
    {
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.ExcludedIpRanges))
        {
            targets.AddRange(settings.ExcludedIpRanges.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (!string.IsNullOrWhiteSpace(settings.CurrentConnectedEndpointIp))
        {
            targets.Add(settings.CurrentConnectedEndpointIp.Trim());
        }

        if (!string.IsNullOrWhiteSpace(settings.CurrentConnectedServerHostname))
        {
            targets.Add(settings.CurrentConnectedServerHostname.Trim());
        }

        return targets
            .Where(target => !string.IsNullOrWhiteSpace(target))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void SaveTokenIfProvided()
    {
        if (string.IsNullOrWhiteSpace(_options.Token))
        {
            return;
        }

        _secureStore.Save(new AuthSecret { AccessToken = _options.Token });
        _logger.SetSecrets(_options.Token);
    }

    private void WriteResult(HeadlessResult result)
    {
        if (string.IsNullOrWhiteSpace(_options.ResultFilePath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(_options.ResultFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(_options.ResultFilePath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record HeadlessResult(bool Success, string Message, Dictionary<string, object?> Data)
    {
        public static HeadlessResult Ok(string message, Dictionary<string, object?>? data = null)
            => new(true, message, data ?? []);

        public static HeadlessResult Fail(string message)
            => new(false, message, []);
    }
}
