using WireNordAutomation.Models;
using WireNordAutomation.Native;
using WireNordAutomation.Services;
using WireNordAutomation.UI;

namespace WireNordAutomation.App;

internal sealed class WireNordApplicationContext : ApplicationContext
{
    private readonly MainForm _mainForm;
    private readonly ReactUiForm _reactUiForm;
    private readonly NativeTrayIcon _trayIcon;
    private readonly TunnelManager _tunnelManager;
    private readonly AlwaysConnectMonitor _alwaysConnectMonitor;
    private readonly AutomationEngine _automationEngine;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _showHideItem;
    private readonly ToolStripMenuItem _reactUiItem;
    private readonly FileLogger _logger;
    private readonly AppSettings _settings;
    private readonly AppSettingsService _settingsService;
    private readonly System.Windows.Forms.Timer _catalogRefreshTimer;
    private readonly System.Windows.Forms.Timer _statusRefreshTimer;
    private readonly System.Windows.Forms.Timer? _smokeTestTimer;
    private readonly string? _smokeTestMarkerPath;
    private readonly object _networkChangeSync = new();
    private CancellationTokenSource? _networkChangeReconcileCts;
    private int _disposing;

    public WireNordApplicationContext(
        AppSettings settings,
        AppSettingsService settingsService,
        SecureStore secureStore,
        ServerCatalogService catalogService,
        TunnelManager tunnelManager,
        AutoStartService autoStartService,
        AlwaysConnectMonitor alwaysConnectMonitor,
        AutomationEngine automationEngine,
        FileLogger logger,
        bool startHidden,
        bool smokeTestMode,
        string? smokeTestMarkerPath)
    {
        _settings = settings;
        _settingsService = settingsService;
        _smokeTestMarkerPath = smokeTestMarkerPath;
        _tunnelManager = tunnelManager;
        _alwaysConnectMonitor = alwaysConnectMonitor;
        _automationEngine = automationEngine;
        _logger = logger;
        _menu = new ContextMenuStrip();
        _mainForm = new MainForm(settings, settingsService, secureStore, catalogService, tunnelManager, autoStartService, logger);
        _reactUiForm = new ReactUiForm(settings, settingsService, secureStore, catalogService, tunnelManager, alwaysConnectMonitor, automationEngine, autoStartService, _mainForm, logger);
        _mainForm.VisibleChanged += (_, _) => UpdateShowHideText();
        _reactUiForm.VisibleChanged += (_, _) => UpdateShowHideText();

        _logger.Info($"UI event: application context created. StartHidden={startHidden}, SmokeTestMode={smokeTestMode}");

        _showHideItem = new ToolStripMenuItem("Hide", null, (_, _) => ToggleMainWindow("tray menu show/hide"));
        _menu.Items.Add(_showHideItem);
        _reactUiItem = new ToolStripMenuItem("React UI (beta)")
        {
            CheckOnClick = true,
            Checked = settings.UseReactUi,
            ToolTipText = "Use the React/WebView2 interface."
        };
        _reactUiItem.Click += (_, _) => SwitchUi(_reactUiItem.Checked);
        _menu.Items.Add(_reactUiItem);
        _menu.Items.Add(new ToolStripMenuItem("Refresh", null, async (_, _) =>
        {
            _logger.Info("UI event: tray menu Refresh clicked.");
            if (_settings.UseReactUi)
                await _reactUiForm.RefreshServersAsync();
            else
                await _mainForm.RefreshServersAsync();
        }));
        _menu.Items.Add(new ToolStripMenuItem("Reconnect", null, async (_, _) =>
        {
            _logger.Info("UI event: tray menu Reconnect clicked.");
            if (_settings.UseReactUi)
                await _reactUiForm.ReconnectBestAsync();
            else
                await _mainForm.ReconnectBestAsync();
        }));
        _menu.Items.Add(new ToolStripMenuItem("Disconnect", null, async (_, _) =>
        {
            _logger.Info("UI event: tray menu Disconnect clicked.");
            if (_settings.UseReactUi)
                await _reactUiForm.DisconnectAsync();
            else
                await _mainForm.DisconnectAsync();
        }));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitApplication("tray menu Exit")));

        _trayIcon = new NativeTrayIcon(
            AppIdentity.TrayIconGuid,
            SystemIcons.Shield,
            BuildInitialTrayToolTip(settings),
            _menu,
            () =>
            {
                _logger.Info("UI event: tray icon activated.");
                ToggleMainWindow("tray icon");
            },
            message => _logger.Info(message));
        _mainForm.ConnectionStatusChanged += (_, status) => _trayIcon.UpdateToolTip(status);
        if (_settings.ConnectVpnOnWindowsStart)
        {
            _settings.ConnectVpnOnWindowsStart = false;
            _settingsService.SavePreservingConnectionState(_settings);
        }
        _ = DisableLegacyTunnelAutoStartAsync(tunnelManager);
        _alwaysConnectMonitor.Start();
        _automationEngine.Start();
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _statusRefreshTimer = new System.Windows.Forms.Timer { Interval = (int)TimeSpan.FromSeconds(10).TotalMilliseconds };
        _statusRefreshTimer.Tick += async (_, _) => await RefreshTrayStatusAsync();
        _statusRefreshTimer.Start();
        _catalogRefreshTimer = new System.Windows.Forms.Timer { Interval = (int)TimeSpan.FromHours(12).TotalMilliseconds };
        _catalogRefreshTimer.Tick += async (_, _) => await RefreshCatalogSilentlyAsync();
        _catalogRefreshTimer.Start();

        if (startHidden)
        {
            _logger.Info("UI event: startup hidden to tray.");
            _ = _mainForm.InitializeBackgroundAsync();
        }
        else
        {
            _logger.Info("UI event: startup showing main window.");
            _ = ShowActiveMainWindowAsync("startup");
        }

        _logger.Info("UI event: connect-on-app-start initial reconcile requested.");
        _ = RefreshTrayStatusAsync();
        _ = _alwaysConnectMonitor.ReconcileNowAsync(CancellationToken.None, connectOnAppStart: true);
        if (smokeTestMode)
        {
            _smokeTestTimer = new System.Windows.Forms.Timer { Interval = 5000 };
            _smokeTestTimer.Tick += (_, _) =>
            {
                _smokeTestTimer.Stop();
                ExitApplication("smoke test timer");
            };
            _smokeTestTimer.Start();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Exchange(ref _disposing, 1);
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            lock (_networkChangeSync)
            {
                _networkChangeReconcileCts?.Cancel();
                _networkChangeReconcileCts = null;
            }

            WriteSmokeTestMarker();
            _smokeTestTimer?.Dispose();
            _statusRefreshTimer.Dispose();
            _catalogRefreshTimer.Dispose();
            _trayIcon.Dispose();
            _menu.Dispose();
            _alwaysConnectMonitor.Dispose();
            _mainForm.Dispose();
            _reactUiForm.Dispose();
        }

        base.Dispose(disposing);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        CancellationTokenSource reconcileCts;
        lock (_networkChangeSync)
        {
            if (Volatile.Read(ref _disposing) != 0)
            {
                return;
            }

            _networkChangeReconcileCts?.Cancel();
            reconcileCts = new CancellationTokenSource();
            _networkChangeReconcileCts = reconcileCts;
        }

        _ = ReconcileExcludedRoutesAfterNetworkChangeAsync(reconcileCts);
    }

    private async Task ReconcileExcludedRoutesAfterNetworkChangeAsync(CancellationTokenSource reconcileCts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), reconcileCts.Token).ConfigureAwait(false);
            _logger.Info("Network address change settled; validating excluded IP routes once.");
            await _tunnelManager.EnsureExcludedRoutesAppliedAsync(reconcileCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error($"Excluded IP route validation after network change failed: {ex}");
        }
        finally
        {
            lock (_networkChangeSync)
            {
                if (ReferenceEquals(_networkChangeReconcileCts, reconcileCts))
                {
                    _networkChangeReconcileCts = null;
                }
            }

            reconcileCts.Dispose();
        }
    }

    private async Task ShowMainWindowAsync()
    {
        await ShowMainWindowAsync("unknown");
    }

    private async Task ShowMainWindowAsync(string source)
    {
        _logger.Info($"UI event: show main window requested. Source={source}");
        await ShowActiveMainWindowAsync(source);
        UpdateShowHideText();
    }

    private async Task ShowActiveMainWindowAsync(string source)
    {
        if (_settings.UseReactUi)
        {
            _mainForm.Hide();
            await _reactUiForm.ShowAndRefreshAsync(source);
        }
        else
        {
            _reactUiForm.HideToTray();
            await _mainForm.ShowAndRefreshAsync(source);
        }
    }

    private void ToggleMainWindow(string source)
    {
        Form activeForm = _settings.UseReactUi ? _reactUiForm : _mainForm;
        if (activeForm.Visible)
        {
            _logger.Info($"UI event: hide main window requested. Source={source}");
            if (activeForm == _reactUiForm)
                _reactUiForm.HideToTray();
            else
                activeForm.Hide();
        }
        else
        {
            _logger.Info($"UI event: show main window from hidden state requested. Source={source}");
            _ = ShowMainWindowAsync(source);
        }

        UpdateShowHideText();
    }

    private void SwitchUi(bool useReactUi)
    {
        _settings.UseReactUi = useReactUi;
        _settingsService.SavePreservingConnectionState(_settings);
        _logger.Info($"UI event: interface switched. ReactUi={useReactUi}");
        _ = ShowActiveMainWindowAsync("tray menu React UI");
        UpdateShowHideText();
    }

    private void ExitApplication(string source)
    {
        _logger.Info($"UI event: application exit requested. Source={source}");
        _mainForm.AllowClose = true;
        _reactUiForm.AllowClose = true;
        _mainForm.Close();
        _reactUiForm.Close();
        ExitThread();
    }

    private void UpdateShowHideText()
    {
        var visible = _settings.UseReactUi ? _reactUiForm.Visible : _mainForm.Visible;
        _showHideItem.Text = visible ? "Hide" : "Show";
        _logger.Info($"UI event: main window visibility changed. Visible={visible}, ReactUi={_settings.UseReactUi}");
    }

    private async Task RefreshTrayStatusAsync()
    {
        try
        {
            _logger.Info("UI event: tray status refresh requested.");
            await _mainForm.RefreshConnectionStatusAsync();
        }
        catch (Exception ex)
        {
            _logger.Error($"Tray status refresh failed: {ex}");
            _trayIcon.UpdateToolTip("WireNordAutomation: status unavailable");
        }
    }

    private async Task DisableLegacyTunnelAutoStartAsync(TunnelManager tunnelManager)
    {
        try
        {
            await tunnelManager.ConfigureWindowsStartupAsync(false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error($"Unable to disable legacy WireGuard boot startup mode: {ex.Message}");
        }
    }

    private static string BuildInitialTrayToolTip(AppSettings settings)
    {
        return string.IsNullOrWhiteSpace(settings.CurrentConnectedServerHostname)
            ? "WireNordAutomation: checking status"
            : $"WireNordAutomation: last server {settings.CurrentConnectedServerHostname}, checking status";
    }

    private void WriteSmokeTestMarker()
    {
        if (string.IsNullOrWhiteSpace(_smokeTestMarkerPath))
        {
            return;
        }

        var directory = Path.GetDirectoryName(_smokeTestMarkerPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(_smokeTestMarkerPath, "disposed");
    }

    private async Task RefreshCatalogSilentlyAsync()
    {
        try
        {
            _logger.Info("UI event: scheduled 12-hour catalog refresh started.");
            await _mainForm.RefreshServersSilentlyAsync();
        }
        catch
        {
        }
    }
}
