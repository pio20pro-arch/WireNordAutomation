using System.Diagnostics;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class AutomationEngine : IDisposable
{
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "csrss", "dwm", "lsass", "services", "smss", "system", "wininit", "winlogon"
    };

    private readonly AutomationRuleStore _store;
    private readonly TunnelManager _tunnelManager;
    private readonly SecureStore _secureStore;
    private readonly IServerCatalogService _catalogService;
    private readonly AppSettingsService _settingsService;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _actionLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, bool> _processStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateOnly> _lastScheduleRuns = new(StringComparer.Ordinal);
    private Task? _loopTask;
    private string? _lastSsid;
    private bool _wifiStateInitialized;
    private bool _tunnelStateInitialized;
    private bool _lastTunnelConnected;
    private DateTimeOffset _nextWifiCheck = DateTimeOffset.MinValue;
    private DateTimeOffset _nextTunnelCheck = DateTimeOffset.MinValue;

    public AutomationEngine(
        AutomationRuleStore store,
        TunnelManager tunnelManager,
        SecureStore secureStore,
        IServerCatalogService catalogService,
        AppSettingsService settingsService,
        FileLogger logger)
    {
        _store = store;
        _tunnelManager = tunnelManager;
        _secureStore = secureStore;
        _catalogService = catalogService;
        _settingsService = settingsService;
        _logger = logger;
        _store.RulesChanged += OnStoreRulesChanged;
    }

    public event EventHandler? RulesChanged;

    public IReadOnlyList<AutomationRule> GetRules() => _store.Load();

    public AutomationRule SaveRule(AutomationRule rule)
    {
        var saved = _store.Upsert(rule);
        _logger.Info($"Automation rule saved. Id={saved.Id}, Type={saved.Type}, Action={saved.Action}, Enabled={saved.Enabled}.");
        return saved;
    }

    public bool SetRuleEnabled(string id, bool enabled)
    {
        var changed = _store.SetEnabled(id, enabled);
        if (changed)
            _logger.Info($"Automation rule enabled state changed. Id={id}, Enabled={enabled}.");
        return changed;
    }

    public bool DeleteRule(string id)
    {
        var deleted = _store.Delete(id);
        if (deleted)
            _logger.Info($"Automation rule deleted. Id={id}.");
        return deleted;
    }

    public void Start()
    {
        _loopTask ??= Task.Run(() => RunLoopAsync(_cts.Token));
        _logger.Info("Automation engine started.");
    }

    public Task TestRuleAsync(string id, CancellationToken ct)
    {
        var rule = _store.Load().FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (rule is null)
            throw new ArgumentException("Automation rule was not found.", nameof(id));
        return ExecuteRuleAsync(rule, "manual test", ct);
    }

    public void Dispose()
    {
        _store.RulesChanged -= OnStoreRulesChanged;
        _cts.Cancel();
        try
        {
            _loopTask?.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error($"Automation engine shutdown failed: {ex}");
        }

        _actionLock.Dispose();
        _cts.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var rules = _store.Load().Where(rule => rule.Enabled).ToArray();
                await CheckProcessRulesAsync(rules, ct).ConfigureAwait(false);
                await CheckScheduleRulesAsync(rules, ct).ConfigureAwait(false);

                var now = DateTimeOffset.Now;
                if (now >= _nextWifiCheck)
                {
                    _nextWifiCheck = now.AddSeconds(5);
                    await CheckWifiRulesAsync(rules, ct).ConfigureAwait(false);
                }

                if (now >= _nextTunnelCheck)
                {
                    _nextTunnelCheck = now.AddSeconds(10);
                    await CheckTunnelRulesAsync(rules, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error($"Automation monitor iteration failed: {ex}");
            }
        }
    }

    private async Task CheckProcessRulesAsync(IReadOnlyList<AutomationRule> rules, CancellationToken ct)
    {
        foreach (var rule in rules.Where(rule => rule.Type == "process" && !string.IsNullOrWhiteSpace(rule.TargetProcessName)))
        {
            var processName = NormalizeProcessName(rule.TargetProcessName!);
            var running = IsProcessRunning(processName);
            if (!_processStates.TryGetValue(rule.Id, out var wasRunning))
            {
                _processStates[rule.Id] = running;
                continue;
            }

            _processStates[rule.Id] = running;
            if (!wasRunning && running)
                await ExecuteRuleAsync(rule, $"process {processName}.exe started", ct).ConfigureAwait(false);
        }
    }

    private async Task CheckWifiRulesAsync(IReadOnlyList<AutomationRule> rules, CancellationToken ct)
    {
        var wifiRules = rules.Where(rule => rule.Type == "wifi" && !string.IsNullOrWhiteSpace(rule.TrustedWifiSsids)).ToArray();
        if (wifiRules.Length == 0)
            return;

        var ssid = await WifiSsidReader.GetConnectedSsidAsync(ct).ConfigureAwait(false);
        if (!_wifiStateInitialized)
        {
            _lastSsid = ssid;
            _wifiStateInitialized = true;
            return;
        }

        if (string.Equals(ssid, _lastSsid, StringComparison.Ordinal))
            return;

        _lastSsid = ssid;
        if (string.IsNullOrWhiteSpace(ssid))
            return;

        foreach (var rule in wifiRules.Where(rule => !ParseSsids(rule.TrustedWifiSsids).Contains(ssid, StringComparer.OrdinalIgnoreCase)))
            await ExecuteRuleAsync(rule, $"connected to Wi-Fi SSID {ssid}", ct).ConfigureAwait(false);
    }

    private async Task CheckTunnelRulesAsync(IReadOnlyList<AutomationRule> rules, CancellationToken ct)
    {
        var tunnelRules = rules.Where(rule =>
            rule.Type == "killswitch" ||
            rule.Type == "failover" ||
            (rule.Type == "process" && rule.TerminateProcessOnTunnelDrop)).ToArray();
        if (tunnelRules.Length == 0)
            return;

        var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
        if (!_tunnelStateInitialized)
        {
            _lastTunnelConnected = status.IsConnected;
            _tunnelStateInitialized = true;
            return;
        }

        var tunnelDropped = _lastTunnelConnected && !status.IsConnected;
        _lastTunnelConnected = status.IsConnected;
        if (!tunnelDropped)
            return;

        foreach (var rule in tunnelRules)
        {
            var effectiveRule = rule.Type == "process" && rule.TerminateProcessOnTunnelDrop
                ? rule with { Action = "terminate_process" }
                : rule;
            await ExecuteRuleAsync(effectiveRule, "WireGuard tunnel disconnected", ct).ConfigureAwait(false);
        }
    }

    private async Task CheckScheduleRulesAsync(IReadOnlyList<AutomationRule> rules, CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.DateTime);
        foreach (var rule in rules.Where(rule => rule.Type == "schedule" && TimeOnly.TryParse(rule.ScheduleTime, out _)))
        {
            if (_lastScheduleRuns.TryGetValue(rule.Id, out var lastRun) && lastRun == today)
                continue;
            if (DateTimeOffset.TryParse(rule.LastTriggered, out var lastTriggered) &&
                DateOnly.FromDateTime(lastTriggered.LocalDateTime) == today)
            {
                _lastScheduleRuns[rule.Id] = today;
                continue;
            }
            if (!TimeOnly.TryParse(rule.ScheduleTime, out var scheduledAt) || TimeOnly.FromDateTime(now.DateTime) < scheduledAt)
                continue;

            _lastScheduleRuns[rule.Id] = today;
            await ExecuteRuleAsync(rule, $"daily schedule {scheduledAt:HH:mm}", ct).ConfigureAwait(false);
        }
    }

    private async Task ExecuteRuleAsync(AutomationRule rule, string reason, CancellationToken ct)
    {
        await _actionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _logger.Info($"Automation rule executing. Id={rule.Id}, Action={rule.Action}, Reason={reason}.");
            await ExecuteActionAsync(rule, ct).ConfigureAwait(false);
            _store.RecordResult(rule.Id, true, null);
            _logger.Info($"Automation rule succeeded. Id={rule.Id}.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _store.RecordResult(rule.Id, false, ex.Message);
            _logger.Error($"Automation rule failed. Id={rule.Id}, Error={ex}");
            if (reason == "manual test")
                throw;
        }
        finally
        {
            _actionLock.Release();
        }
    }

    private async Task ExecuteActionAsync(AutomationRule rule, CancellationToken ct)
    {
        switch (rule.Action)
        {
            case "connect":
                await ConnectAsync(rule.TargetServerId, ct).ConfigureAwait(false);
                break;
            case "disconnect":
                await _tunnelManager.DisconnectAsync(ct).ConfigureAwait(false);
                break;
            case "reconnect_fastest":
                var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
                if (status.IsConnected)
                    break;
                var settings = _settingsService.Load();
                await _tunnelManager.ReconnectBestAsync(settings.LastCountry, settings.LastCity, ct).ConfigureAwait(false);
                break;
            case "terminate_process":
                TerminateProcesses(rule.TargetProcessName!);
                break;
            default:
                throw new InvalidOperationException($"Unsupported automation action: {rule.Action}");
        }
    }

    private async Task ConnectAsync(string? targetServerId, CancellationToken ct)
    {
        var secret = _secureStore.Load();
        if (string.IsNullOrWhiteSpace(secret?.AccessToken))
            throw new InvalidOperationException("A stored NordVPN access token is required.");

        if (!string.IsNullOrWhiteSpace(targetServerId))
        {
            var server = _catalogService.GetByHostname(targetServerId);
            if (server is null)
                throw new InvalidOperationException($"The target server is not available in the cached catalog: {targetServerId}");
            await _tunnelManager.ConnectAsync(server, secret.AccessToken, ct).ConfigureAwait(false);
            return;
        }

        var settings = _settingsService.Load();
        await _tunnelManager.ReconnectBestAsync(settings.LastCountry, settings.LastCity, ct).ConfigureAwait(false);
    }

    private static void TerminateProcesses(string configuredName)
    {
        var processName = NormalizeProcessName(configuredName);
        if (ProtectedProcesses.Contains(processName))
            throw new InvalidOperationException("The selected Windows process is protected and cannot be terminated by automation.");

        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
                process.Kill(entireProcessTree: true);
        }
    }

    private static string NormalizeProcessName(string processName)
    {
        var fileName = Path.GetFileName(processName.Trim());
        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;
    }

    private static bool IsProcessRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static string[] ParseSsids(string? value) => (value ?? string.Empty)
        .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void OnStoreRulesChanged(object? sender, EventArgs e) => RulesChanged?.Invoke(this, EventArgs.Empty);
}
