using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class AlwaysConnectMonitor : IDisposable
{
    private readonly TunnelManager _tunnelManager;
    private readonly SecureStore _secureStore;
    private readonly AppSettingsService _settingsService;
    private readonly FileLogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private readonly object _reconnectSync = new();
    private Task? _loopTask;
    private CancellationTokenSource? _activeReconnectCts;
    private bool _disconnectKillSwitchApplied;
    private bool _killSwitchStateReconciled;
    private int _reconnectCancellationVersion;
    private int _disposed;

    public AlwaysConnectMonitor(
        TunnelManager tunnelManager,
        SecureStore secureStore,
        AppSettingsService settingsService,
        FileLogger logger)
    {
        _tunnelManager = tunnelManager;
        _secureStore = secureStore;
        _settingsService = settingsService;
        _logger = logger;
    }

    public void Start()
    {
        _loopTask ??= Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task ReconcileNowAsync(CancellationToken ct, bool connectOnAppStart = false)
    {
        await _reconcileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = _settingsService.Load();
            var status = await _tunnelManager.GetStatusAsync(ct).ConfigureAwait(false);
            if (status.IsConnected)
            {
                _disconnectKillSwitchApplied = false;
                _killSwitchStateReconciled = false;
                if (connectOnAppStart)
                {
                    await _tunnelManager.EnsureExcludedRoutesAppliedAsync(ct).ConfigureAwait(false);
                }
                return;
            }

            if (settings.KillSwitchEnabled)
            {
                if (!_disconnectKillSwitchApplied)
                {
                    _disconnectKillSwitchApplied = await _tunnelManager
                        .ReconcileKillSwitchForCurrentStateAsync(ct)
                        .ConfigureAwait(false);
                    _killSwitchStateReconciled = true;
                }
            }
            else
            {
                if (_disconnectKillSwitchApplied || !_killSwitchStateReconciled)
                {
                    _disconnectKillSwitchApplied = await _tunnelManager
                        .ReconcileKillSwitchForCurrentStateAsync(ct)
                        .ConfigureAwait(false);
                    _killSwitchStateReconciled = true;
                }

                _disconnectKillSwitchApplied = false;
            }

            if (!connectOnAppStart || !settings.AlwaysConnectEnabled)
            {
                return;
            }
            var reconnectCancellationVersion = Volatile.Read(ref _reconnectCancellationVersion);

            var secret = _secureStore.Load();
            if (secret is null || string.IsNullOrWhiteSpace(secret.AccessToken))
            {
                _logger.Info("Always-connect skipped because no stored access token is available.");
                return;
            }

            using var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_reconnectSync)
            {
                if (reconnectCancellationVersion != Volatile.Read(ref _reconnectCancellationVersion))
                {
                    return;
                }

                _activeReconnectCts = reconnectCts;
            }

            try
            {
                await _tunnelManager.ReconnectBestAsync(
                    settings.LastCountry,
                    settings.LastCity,
                    reconnectCts.Token).ConfigureAwait(false);
                _disconnectKillSwitchApplied = false;
                _killSwitchStateReconciled = false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.Info("Always-connect reconnect cancelled because the option was disabled.");
            }
            finally
            {
                lock (_reconnectSync)
                {
                    if (ReferenceEquals(_activeReconnectCts, reconnectCts))
                    {
                        _activeReconnectCts = null;
                    }
                }
            }
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    public void CancelPendingReconnect()
    {
        Interlocked.Increment(ref _reconnectCancellationVersion);
        lock (_reconnectSync)
        {
            _activeReconnectCts?.Cancel();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        CancelPendingReconnect();
        try
        {
            _loopTask?.GetAwaiter().GetResult();
        }
        catch
        {
        }

        _cts.Dispose();
        _reconcileLock.Dispose();
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ReconcileNowAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.Error($"Always-connect reconcile failed: {ex}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
