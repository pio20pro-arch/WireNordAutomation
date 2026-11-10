using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using WireNordAutomation.Models;
using WireNordAutomation.Services;

namespace WireNordAutomation.UI;

internal sealed class ReactUiForm : Form
{
    private static readonly IReadOnlyDictionary<string, string> CountryCodesByName = BuildCountryCodeLookup();
    private static readonly string WireGuardCliPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "WireGuard",
        "wg.exe");
    private const int WmNcHitTest = 0x0084;
    private const int WmNcCalcSize = 0x0083;
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int ResizeBorder = 8;
    private const int WsThickFrame = 0x00040000;
    private const int WsCaption = 0x00C00000;
    private const int WsBorder = 0x00800000;
    private const int WsDlgFrame = 0x00400000;
    private const int WsSysMenu = 0x00080000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hWnd, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo monitorInfo);

    private readonly AppSettings _settings;
    private readonly AppSettingsService _settingsService;
    private readonly SecureStore _secureStore;
    private readonly ServerCatalogService _catalogService;
    private readonly TunnelManager _tunnelManager;
    private readonly AlwaysConnectMonitor _alwaysConnectMonitor;
    private readonly AutomationEngine _automationEngine;
    private readonly AutoStartService _autoStartService;
    private readonly FileLogger _logger;
    private readonly System.Windows.Forms.Timer _connectedServerPingTimer;
    private WebView2 _webView;
    private readonly SemaphoreSlim _webViewActivityLock = new(1, 1);
    private readonly SemaphoreSlim _showLock = new(1, 1);
    private readonly MainForm _classicForm;
    private bool _webViewReady;
    private bool _webViewInitializing;
    private bool _isPreparingToShow;
    private long? _lastBytesReceived;
    private long? _lastBytesSent;
    private DateTimeOffset? _lastMetricsSampleAt;
    private DateTimeOffset? _latestHandshakeAt;
    private DateTimeOffset? _lastHandshakeCheckAt;
    private string? _lastHandshakeError;
    private int _metricsRefreshActive;
    private int _connectedServerPingActive;
    private string? _connectedServerPingHostname;
    private long? _connectedServerPingMs;
    private bool _connectedServerPingTimedOut;
    private volatile bool _isDisposing;

    public ReactUiForm(
        AppSettings settings,
        AppSettingsService settingsService,
        SecureStore secureStore,
        ServerCatalogService catalogService,
        TunnelManager tunnelManager,
        AlwaysConnectMonitor alwaysConnectMonitor,
        AutomationEngine automationEngine,
        AutoStartService autoStartService,
        MainForm classicForm,
        FileLogger logger)
    {
        _settings = settings;
        _webView = CreateWebView();
        _settingsService = settingsService;
        _secureStore = secureStore;
        _catalogService = catalogService;
        _tunnelManager = tunnelManager;
        _alwaysConnectMonitor = alwaysConnectMonitor;
        _automationEngine = automationEngine;
        _autoStartService = autoStartService;
        _classicForm = classicForm;
        _logger = logger;

        Text = "WireNordAutomation";
        Icon = SystemIcons.Shield;
        BackColor = GetWebViewBackgroundColor();
        FormBorderStyle = FormBorderStyle.None;
        MinimumSize = new Size(980, 640);
        ClientSize = new Size(
            _settings.WindowWidth > 0 ? _settings.WindowWidth : 1220,
            _settings.WindowHeight > 0 ? _settings.WindowHeight : 760);
        StartPosition = FormStartPosition.Manual;
        if (_settings.WindowLeft >= 0 && _settings.WindowTop >= 0)
        {
            Location = new Point(_settings.WindowLeft, _settings.WindowTop);
        }

        Controls.Add(_webView);
        Load += async (_, _) => await InitializeWebViewAsync();
        VisibleChanged += async (_, _) => await HandleWebViewActivityChangeAsync();
        Resize += async (_, _) => await HandleWebViewActivityChangeAsync();
        ResizeEnd += (_, _) => PersistBounds();
        Move += (_, _) => PersistBounds();
        _automationEngine.RulesChanged += OnAutomationRulesChanged;
        _tunnelManager.ConnectionStateChanged += OnConnectionStateChanged;
        _catalogService.PingMeasurementsChanged += OnPingMeasurementsChanged;
        _connectedServerPingTimer = new System.Windows.Forms.Timer
        {
            Interval = (int)TimeSpan.FromMinutes(10).TotalMilliseconds
        };
        _connectedServerPingTimer.Tick += async (_, _) =>
            await RefreshConnectedServerPingAsync(force: true, CancellationToken.None);
        _connectedServerPingTimer.Start();
    }

    public bool AllowClose { get; set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _ = SetWindowPos(
            Handle,
            0,
            0,
            0,
            0,
            0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.Style &= ~(WsCaption | WsBorder | WsDlgFrame);
            parameters.Style |= WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox;
            return parameters;
        }
    }

    public async Task ShowAndRefreshAsync(string source)
    {
        await _showLock.WaitAsync();
        try
        {
            if (_isDisposing || IsDisposed)
            {
                return;
            }

            _logger.Info($"UI event: React UI show requested. Source={source}");

            var openingFromHidden = !Visible;
            await _webViewActivityLock.WaitAsync();
            try
            {
                if (openingFromHidden)
                {
                    Opacity = 0;
                }

                if (!_webViewReady)
                {
                    _isPreparingToShow = true;
                    try
                    {
                        CreateControl();
                        await InitializeWebViewAsync();
                    }
                    finally
                    {
                        _isPreparingToShow = false;
                    }
                }

                Show();
                WindowState = FormWindowState.Normal;
            }
            finally
            {
                _webViewActivityLock.Release();
            }

            if (_webViewReady)
            {
                await SendStateAsync();
                _ = RefreshConnectedServerPingAsync(force: false, CancellationToken.None);
                _ = RefreshPingsAndPublishAsync();
            }

            if (openingFromHidden)
            {
                await WaitForWebViewPaintAsync();
                Opacity = 1;
            }

            Activate();
        }
        finally
        {
            _showLock.Release();
        }
    }

    public void HideToTray()
    {
        if (!Visible)
        {
            return;
        }

        Opacity = 0;
        Hide();
    }

    public async Task RefreshPingsAsync()
    {
        _logger.Info("UI event: React UI ping refresh requested.");
        await _classicForm.RefreshPingsForReactUiAsync(_settings.LastCountry, _settings.LastCity, _settings.SelectedServerType);
        await SendStateAsync();
    }

    public async Task RefreshServersAsync()
    {
        await _tunnelManager.PrepareNordVpnApiAccessAsync(CancellationToken.None);
        await _catalogService.RefreshAsync(CancellationToken.None);
        await RefreshPingsAsync();
    }

    public async Task ReconnectBestAsync()
    {
        SendOperationState("reconnectToBest", true);
        try
        {
            await _tunnelManager.ReconnectBestAsync(_settings.LastCountry, _settings.LastCity, CancellationToken.None);
        }
        finally
        {
            try
            {
                await SendStateAsync();
            }
            finally
            {
                SendOperationState("reconnectToBest", false);
            }
        }
    }

    public async Task ReconnectCurrentAsync()
    {
        SendOperationState("reconnectCurrent", true);
        try
        {
            await _tunnelManager.ReconnectCurrentAsync(CancellationToken.None);
        }
        finally
        {
            try
            {
                await SendStateAsync();
            }
            finally
            {
                SendOperationState("reconnectCurrent", false);
            }
        }
    }

    public async Task DisconnectAsync()
    {
        await _tunnelManager.DisconnectAsync(CancellationToken.None);
        await SendStateAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        PersistBounds();
        if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnFormClosing(e);
    }

    private async Task InitializeWebViewAsync()
    {
        if (_isDisposing || _webViewReady || _webViewInitializing)
        {
            return;
        }

        _webViewInitializing = true;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync();
            await _webView.EnsureCoreWebView2Async(environment);
            var distPath = Path.Combine(AppContext.BaseDirectory, "dist");
            if (!File.Exists(Path.Combine(distPath, "index.html")))
            {
                throw new FileNotFoundException("React UI build is missing.", Path.Combine(distPath, "index.html"));
            }

            _webView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "wirenord.app",
                distPath,
                CoreWebView2HostResourceAccessKind.Allow);
            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            await NavigateToReactUiAsync();
            _webViewReady = true;
            _logger.Info($"React UI WebView2 initialized. Path={distPath}, HostInputProcessing=True");
            _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            _webView.Visible = true;
            SendWebViewVisibility(true);
            await SendStateAsync();
            _ = RefreshPingsAndPublishAsync();
        }
        catch (Exception ex)
        {
            _webViewReady = false;
            _logger.Error($"React UI WebView2 initialization failed: {ex}");
            Controls.Clear();
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                Text = "React UI could not be loaded. Check WebView2 Runtime and the React dist folder.\r\n\r\n" + ex.Message,
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(40),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(18, 18, 22)
            });
        }
        finally
        {
            _webViewInitializing = false;
        }
    }

    private async Task HandleWebViewActivityChangeAsync()
    {
        if (_isDisposing)
        {
            return;
        }

        if (Visible && WindowState != FormWindowState.Minimized && !_webViewReady)
        {
            await _webViewActivityLock.WaitAsync();
            try
            {
                if (Visible && WindowState != FormWindowState.Minimized && !_webViewReady)
                {
                    await InitializeWebViewAsync();
                }
            }
            finally
            {
                _webViewActivityLock.Release();
            }
            return;
        }

        await UpdateWebViewActivityAsync();
    }

    private async Task UpdateWebViewActivityAsync()
    {
        if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        await _webViewActivityLock.WaitAsync();
        try
        {
            if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
            {
                return;
            }

            var shouldRender = _isPreparingToShow || (Visible && WindowState != FormWindowState.Minimized);
            if (shouldRender)
            {
                if (_webView.CoreWebView2.IsSuspended)
                {
                    _webView.CoreWebView2.Resume();
                }

                _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
                _webView.Visible = true;
                SendWebViewVisibility(true);
                return;
            }

            if (Visible && WindowState == FormWindowState.Minimized)
            {
                SendWebViewVisibility(false);
                _webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                _webView.Visible = false;
                return;
            }

            _webView.Visible = false;
            // Closing the controller does not require suspending it first.
            ReleaseWebViewForTray();
        }
        catch (COMException ex)
        {
            _logger.Error($"React UI WebView2 visibility transition failed: {ex.Message}");
        }
        catch (InvalidOperationException ex) when (_isDisposing || IsDisposed)
        {
            _logger.Info($"React UI WebView2 visibility transition stopped during disposal: {ex.Message}");
        }
        finally
        {
            _webViewActivityLock.Release();
        }
    }

    private void SendWebViewVisibility(bool visible)
    {
        if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_VISIBILITY_CHANGED",
            visible
        }));
    }

    private void ReleaseWebViewForTray()
    {
        if (_isDisposing || _webView.IsDisposed)
        {
            return;
        }

        _webViewReady = false;
        if (_webView.CoreWebView2 is not null)
        {
            _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
        }

        Controls.Remove(_webView);
        _webView.Dispose();
        _webView = CreateWebView();
        _webView.Visible = false;
        Controls.Add(_webView);
        _logger.Info("React UI WebView2 controller released while application is in the system tray.");
    }

    private WebView2 CreateWebView()
    {
        var backgroundColor = GetWebViewBackgroundColor();

        return new WebView2
        {
            Dock = DockStyle.Fill,
            BackColor = backgroundColor,
            DefaultBackgroundColor = backgroundColor
        };
    }

    private Color GetWebViewBackgroundColor()
    {
        return string.Equals(_settings.ReactThemeMode, "light", StringComparison.OrdinalIgnoreCase)
            ? Color.White
            : Color.FromArgb(15, 17, 23);
    }

    private async Task NavigateToReactUiAsync()
    {
        var navigationCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            navigationCompleted.TrySetResult(args.IsSuccess);
        }

        _webView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
        try
        {
            _webView.CoreWebView2.Navigate("https://wirenord.app/index.html");
            var succeeded = await navigationCompleted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (!succeeded)
            {
                throw new InvalidOperationException("React UI navigation did not complete successfully.");
            }
        }
        finally
        {
            if (_webView.CoreWebView2 is not null)
            {
                _webView.CoreWebView2.NavigationCompleted -= OnNavigationCompleted;
            }
        }
    }

    private async Task WaitForWebViewPaintAsync()
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            await _webView.CoreWebView2.ExecuteScriptAsync(
                "new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))");
        }
        catch (COMException ex)
        {
            _logger.Info($"React UI first-paint wait was skipped: {ex.Message}");
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var action = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var root = document.RootElement;
            action = root.TryGetProperty("action", out var actionElement)
                ? actionElement.GetString() ?? string.Empty
                : string.Empty;

            if (!string.Equals(action, "GET_TUNNEL_METRICS", StringComparison.Ordinal) &&
                !string.Equals(action, "GET_LOGS", StringComparison.Ordinal))
            {
                _logger.Info($"UI event: React UI bridge action. Action={action}");
            }
            switch (action)
            {
                case "GET_INITIAL_STATE":
                    await SendStateAsync();
                    break;
                case "CONNECT":
                    await ConnectAsync(root.TryGetProperty("hostname", out var hostname) ? hostname.GetString() : null);
                    break;
                case "DISCONNECT":
                    await _tunnelManager.DisconnectAsync(CancellationToken.None);
                    await SendStateAsync();
                    break;
                case "RECONNECT_BEST":
                    await ReconnectBestAsync();
                    break;
                case "RECONNECT_CURRENT":
                    await ReconnectCurrentAsync();
                    break;
                case "REFRESH_SERVERS":
                    await RefreshServersAsync();
                    break;
                case "REFRESH_PINGS":
                    SendOperationState("refreshPings", true);
                    try
                    {
                        await RefreshPingsAsync();
                    }
                    finally
                    {
                        SendOperationState("refreshPings", false);
                    }
                    break;
                case "GET_TUNNEL_METRICS":
                    await SendTunnelMetricsAsync();
                    break;
                case "GET_LOGS":
                    SendLogs();
                    break;
                case "GET_SERVER_CATALOG_PAGE":
                    SendServerCatalogPage(
                        root.TryGetProperty("query", out var catalogQuery) ? catalogQuery.GetString() : null,
                        root.TryGetProperty("lowLoadOnly", out var lowLoadOnly) && lowLoadOnly.GetBoolean(),
                        root.TryGetProperty("offset", out var catalogOffset) ? catalogOffset.GetInt32() : 0);
                    break;
                case "PING_SERVER_HOSTS":
                    var pingHostnames = root.TryGetProperty("hostnames", out var pingHostsElement) &&
                        pingHostsElement.ValueKind == JsonValueKind.Array
                        ? pingHostsElement
                            .EnumerateArray()
                            .Where(item => item.ValueKind == JsonValueKind.String)
                            .Select(item => item.GetString())
                            .Where(hostname => !string.IsNullOrWhiteSpace(hostname))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(120)
                            .ToArray()
                        : [];
                    var pingServers = pingHostnames
                        .Select(hostname => _catalogService.GetByHostname(hostname))
                        .Where(server => server is not null)
                        .Cast<ServerRecord>()
                        .ToArray();
                    SendOperationState("refreshPings", true);
                    try
                    {
                        await _classicForm.RefreshPingsForReactUiAsync(pingServers, TimeSpan.FromMinutes(3));
                    }
                    finally
                    {
                        SendOperationState("refreshPings", false);
                    }
                    break;
                case "PING_CONNECTED_SERVER":
                    await RefreshConnectedServerPingAsync(force: true, CancellationToken.None);
                    break;
                case "COPY_LOGS":
                    var clipboardText = ReadTextPayload(root);
                    if (!string.IsNullOrEmpty(clipboardText))
                    {
                        Clipboard.SetText(clipboardText);
                    }
                    SendLogActionResult("copy", true, null);
                    break;
                case "EXPORT_LOGS":
                    await ExportLogsAsync(ReadTextPayload(root));
                    break;
                case "GENERATE_WIREGUARD_PROFILE":
                    var profileHostname = root.TryGetProperty("hostname", out var profileHostnameElement)
                        ? profileHostnameElement.GetString() ?? string.Empty
                        : string.Empty;
                    var profileText = await _tunnelManager.GenerateWireGuardProfileAsync(profileHostname, CancellationToken.None);
                    SendProfileResult(true, profileHostname, profileText, null);
                    break;
                case "SAVE_TOKEN":
                    SaveToken(root.TryGetProperty("token", out var token) ? token.GetString() ?? string.Empty : string.Empty);
                    break;
                case "SAVE_SETTINGS":
                    if (root.TryGetProperty("settings", out var settings))
                    {
                        var previousCountry = _settings.LastCountry;
                        var previousCity = _settings.LastCity;
                        var previousServerType = _settings.SelectedServerType;
                        var previousStartMinimized = _settings.ReactStartMinimized;
                        ApplySettings(settings);
                        if (previousStartMinimized != _settings.ReactStartMinimized && _settings.AutoStartEnabled)
                        {
                            try
                            {
                                await _autoStartService.SetEnabledAsync(
                                    true,
                                    CancellationToken.None,
                                    _settings.ReactStartMinimized);
                            }
                            catch
                            {
                                _settings.ReactStartMinimized = previousStartMinimized;
                                _settingsService.SavePreservingConnectionState(_settings);
                                throw;
                            }
                        }
                        await SendStateAsync();
                        if (!string.Equals(previousCountry, _settings.LastCountry, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(previousCity, _settings.LastCity, StringComparison.OrdinalIgnoreCase) ||
                            previousServerType != _settings.SelectedServerType)
                        {
                            _ = RefreshPingsAndPublishAsync();
                        }
                    }
                    break;
                case "TOGGLE_KILL_SWITCH":
                    await SetKillSwitchAsync(root.TryGetProperty("enabled", out var killSwitch) && killSwitch.GetBoolean());
                    break;
                case "TOGGLE_ALWAYS_CONNECT":
                    await SetAlwaysConnectAsync(root.TryGetProperty("enabled", out var alwaysConnect) && alwaysConnect.GetBoolean());
                    break;
                case "TOGGLE_AUTO_START":
                    var autoStart = root.TryGetProperty("enabled", out var autoStartElement) && autoStartElement.GetBoolean();
                    await _autoStartService.SetEnabledAsync(
                        autoStart,
                        CancellationToken.None,
                        _settings.ReactStartMinimized);
                    _settings.AutoStartEnabled = autoStart;
                    _settingsService.SavePreservingConnectionState(_settings);
                    await SendStateAsync();
                    break;
                case "SAVE_AUTOMATION_RULE":
                    if (!root.TryGetProperty("rule", out var automationRuleElement))
                        throw new ArgumentException("Automation rule payload is missing.");
                    var automationRule = JsonSerializer.Deserialize<AutomationRule>(
                        automationRuleElement.GetRawText(),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (automationRule is null)
                        throw new ArgumentException("Automation rule payload is invalid.");
                    _automationEngine.SaveRule(automationRule);
                    await SendStateAsync();
                    SendAutomationResult(true, "Automation rule saved.");
                    break;
                case "SET_AUTOMATION_RULE_ENABLED":
                    _automationEngine.SetRuleEnabled(
                        root.GetProperty("id").GetString() ?? string.Empty,
                        root.GetProperty("enabled").GetBoolean());
                    await SendStateAsync();
                    SendAutomationResult(true, "Automation rule state updated.");
                    break;
                case "DELETE_AUTOMATION_RULE":
                    _automationEngine.DeleteRule(root.GetProperty("id").GetString() ?? string.Empty);
                    await SendStateAsync();
                    SendAutomationResult(true, "Automation rule deleted.");
                    break;
                case "TEST_AUTOMATION_RULE":
                    await _automationEngine.TestRuleAsync(
                        root.GetProperty("id").GetString() ?? string.Empty,
                        CancellationToken.None);
                    await SendStateAsync();
                    SendAutomationResult(true, "Automation rule test completed.");
                    break;
                case "WINDOW_MINIMIZE":
                    WindowState = FormWindowState.Minimized;
                    break;
                case "WINDOW_MAXIMIZE":
                    WindowState = WindowState == FormWindowState.Maximized
                        ? FormWindowState.Normal
                        : FormWindowState.Maximized;
                    break;
                case "WINDOW_CLOSE":
                    HideToTray();
                    break;
                case "WINDOW_DRAG":
                    BeginWindowDrag();
                    break;
                case "WINDOW_RESIZE_START":
                    BeginWindowResize(root.TryGetProperty("edge", out var edge) ? edge.GetString() : null);
                    break;
            }
        }
        catch (ObjectDisposedException) when (_isDisposing || IsDisposed)
        {
            // A WebView message may finish after the form has started closing.
        }
        catch (Exception ex)
        {
            _logger.Error($"React UI bridge action failed: {ex}");
            if (action.Contains("AUTOMATION_RULE", StringComparison.Ordinal))
                SendAutomationResult(false, ex.Message);
            if (string.Equals(action, "GENERATE_WIREGUARD_PROFILE", StringComparison.Ordinal))
                SendProfileResult(false, null, null, ex.Message);
            await SendStateAsync();
        }
    }

    private async Task RefreshPingsAndPublishAsync()
    {
        try
        {
            await RefreshPingsAsync();
        }
        catch (Exception ex)
        {
            _logger.Error($"React UI background ping refresh failed: {ex}");
        }
    }

    private async Task PingConnectedServerAsync(ServerRecord server, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        foreach (var target in new[] { server.Station, server.Hostname }
                     .Where(value => !string.IsNullOrWhiteSpace(value))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(target, 1400).WaitAsync(timeout.Token);
                if (reply.Status == IPStatus.Success)
                {
                    _connectedServerPingHostname = server.Hostname;
                    _connectedServerPingMs = reply.RoundtripTime;
                    _connectedServerPingTimedOut = false;
                    SendConnectedServerPingResult();
                    _logger.Info($"Connected server ping completed. Host={server.Hostname}, Target={target}, PingMs={reply.RoundtripTime}");
                    return;
                }
            }
            catch (Exception ex) when (ex is PingException or TimeoutException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }
            }
        }

        _connectedServerPingHostname = server.Hostname;
        _connectedServerPingMs = null;
        _connectedServerPingTimedOut = true;
        SendConnectedServerPingResult();
        _logger.Info($"Connected server ping timed out. Host={server.Hostname}");
    }

    private async Task RefreshConnectedServerPingAsync(bool force, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _connectedServerPingActive, 1) != 0)
        {
            return;
        }

        try
        {
            var status = await _tunnelManager.GetStatusAsync(ct);
            if (!status.IsConnected || string.IsNullOrWhiteSpace(status.CurrentServerHostname))
            {
                _connectedServerPingHostname = null;
                _connectedServerPingMs = null;
                _connectedServerPingTimedOut = false;
                SendConnectedServerPingResult();
                return;
            }

            if (!force &&
                string.Equals(_connectedServerPingHostname, status.CurrentServerHostname, StringComparison.OrdinalIgnoreCase) &&
                (_connectedServerPingMs is not null || _connectedServerPingTimedOut))
            {
                return;
            }

            var server = _catalogService.GetByHostname(status.CurrentServerHostname);
            if (server is not null)
            {
                await PingConnectedServerAsync(server, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error($"Connected server ping refresh failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _connectedServerPingActive, 0);
        }
    }

    private void SendConnectedServerPingResult()
    {
        if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_CONNECTED_SERVER_PING",
            hostname = _connectedServerPingHostname,
            latencyMs = _connectedServerPingMs,
            timedOut = _connectedServerPingTimedOut
        }));
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmGetMinMaxInfo)
        {
            ApplyMonitorWorkingArea(m.LParam);
            m.Result = 0;
            return;
        }

        if (m.Msg == WmNcCalcSize)
        {
            // Keep the whole window as client area. WS_THICKFRAME remains only
            // for native resize behavior and is not painted by Windows.
            m.Result = 0;
            return;
        }

        if (m.Msg == WmNcHitTest && WindowState == FormWindowState.Normal)
        {
            var point = PointToClient(Cursor.Position);
            var left = point.X <= ResizeBorder;
            var right = point.X >= ClientSize.Width - ResizeBorder;
            var top = point.Y <= ResizeBorder;
            var bottom = point.Y >= ClientSize.Height - ResizeBorder;

            m.Result = (left, top, right, bottom) switch
            {
                (true, true, _, _) => HtTopLeft,
                (_, true, true, _) => HtTopRight,
                (true, _, _, true) => HtBottomLeft,
                (_, _, true, true) => HtBottomRight,
                (true, _, _, _) => HtLeft,
                (_, _, true, _) => HtRight,
                (_, true, _, _) => HtTop,
                (_, _, _, true) => HtBottom,
                _ => 0
            };

            if (m.Result != 0)
                return;
        }

        base.WndProc(ref m);
    }

    private void ApplyMonitorWorkingArea(nint minMaxInfoPointer)
    {
        var monitor = MonitorFromWindow(Handle, MonitorDefaultToNearest);
        if (monitor == 0)
            return;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return;

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);
        minMaxInfo.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.Monitor.Left;
        minMaxInfo.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.Monitor.Top;
        minMaxInfo.MaxSize.X = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
        minMaxInfo.MaxSize.Y = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        Marshal.StructureToPtr(minMaxInfo, minMaxInfoPointer, false);
    }

    private void BeginWindowDrag()
    {
        if (WindowState != FormWindowState.Normal)
            return;

        ReleaseCapture();
        SendMessage(Handle, WmNcLButtonDown, HtCaption, 0);
    }

    private void BeginWindowResize(string? edge)
    {
        if (WindowState != FormWindowState.Normal)
            return;

        var hitTest = edge?.ToLowerInvariant() switch
        {
            "left" => HtLeft,
            "right" => HtRight,
            "top" => HtTop,
            "top-left" => HtTopLeft,
            "top-right" => HtTopRight,
            "bottom" => HtBottom,
            "bottom-left" => HtBottomLeft,
            "bottom-right" => HtBottomRight,
            _ => 0
        };

        if (hitTest == 0)
            return;

        ReleaseCapture();
        SendMessage(Handle, WmNcLButtonDown, hitTest, 0);
    }

    private async Task ConnectAsync(string? hostname)
    {
        SendOperationState("connect", true);
        try
        {
            var servers = _catalogService.Filter(_settings.LastCountry, _settings.LastCity, _settings.SelectedServerType);
            var server = string.IsNullOrWhiteSpace(hostname)
                ? servers.FirstOrDefault()
                : _catalogService.GetByHostname(hostname);
            if (server is null)
            {
                throw new InvalidOperationException("The selected server is not available in the cached catalog.");
            }

            var secret = _secureStore.Load();
            if (secret is null || string.IsNullOrWhiteSpace(secret.AccessToken))
            {
                throw new InvalidOperationException("NordVPN access token is missing.");
            }

            await _tunnelManager.ConnectAsync(server, secret.AccessToken, CancellationToken.None);
            _settings.LastServerHostname = server.Hostname;
            _settings.LastCountry = server.Country;
            _settings.LastCity = server.City;
            _settings.LastConnectedServerType = _settings.SelectedServerType;
            _settingsService.SavePreservingConnectionState(_settings);
        }
        finally
        {
            try
            {
                await SendStateAsync();
            }
            finally
            {
                SendOperationState("connect", false);
            }
        }
    }

    private async Task SetKillSwitchAsync(bool enabled)
    {
        _settings.KillSwitchEnabled = enabled;
        await _tunnelManager.SetKillSwitchEnabledAsync(enabled, CancellationToken.None);
        await SendStateAsync();
    }

    private async Task SetAlwaysConnectAsync(bool enabled)
    {
        _settings.AlwaysConnectEnabled = enabled;
        _settings.ConnectVpnOnWindowsStart = false;
        _settingsService.SavePreservingConnectionState(_settings);
        await _tunnelManager.ConfigureWindowsStartupAsync(false, CancellationToken.None);
        if (!enabled)
        {
            _alwaysConnectMonitor.CancelPendingReconnect();
        }

        await SendStateAsync();
    }

    private void SaveToken(string token)
    {
        var existing = _secureStore.Load();
        _secureStore.Save(new AuthSecret
        {
            AccessToken = token,
            NordLynxPrivateKey = existing is not null && string.Equals(existing.AccessToken, token, StringComparison.Ordinal)
                ? existing.NordLynxPrivateKey
                : string.Empty
        });
        _logger.SetSecrets(token);
    }

    private void ApplySettings(JsonElement source)
    {
        if (source.TryGetProperty("lastCountry", out var country) && country.ValueKind == JsonValueKind.String)
            _settings.LastCountry = country.GetString() ?? string.Empty;
        if (source.TryGetProperty("lastCity", out var city) && city.ValueKind == JsonValueKind.String)
            _settings.LastCity = city.GetString() ?? string.Empty;
        if (source.TryGetProperty("selectedServerType", out var type) && Enum.TryParse<ServerTypeOption>(type.GetString(), true, out var parsedType))
            _settings.SelectedServerType = parsedType;
        if (source.TryGetProperty("preferredConnectionMode", out var mode) && Enum.TryParse<ConnectionMode>(mode.GetString(), true, out var parsedMode))
            _settings.PreferredConnectionMode = parsedMode;
        if (source.TryGetProperty("dnsServers", out var dns) && dns.ValueKind == JsonValueKind.String)
            _settings.DnsServer = dns.GetString() ?? WireGuardConfigWriter.DefaultDns;
        if (source.TryGetProperty("excludedIpRanges", out var excluded) && excluded.ValueKind == JsonValueKind.String)
            _settings.ExcludedIpRanges = excluded.GetString() ?? string.Empty;
        if (source.TryGetProperty("alwaysChooseFastestServer", out var fastest) && fastest.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _settings.AlwaysChooseFastestServer = fastest.GetBoolean();
        if (source.TryGetProperty("themeMode", out var theme) && theme.ValueKind == JsonValueKind.String)
            _settings.ReactThemeMode = string.Equals(theme.GetString(), "light", StringComparison.OrdinalIgnoreCase)
                ? "light"
                : "dark";
        if (source.TryGetProperty("startMinimized", out var startMinimized) && startMinimized.ValueKind is JsonValueKind.True or JsonValueKind.False)
            _settings.ReactStartMinimized = startMinimized.GetBoolean();
        _settings.ConnectVpnOnWindowsStart = false;
        if (source.TryGetProperty("wireGuardExePath", out var wireGuardPath) && wireGuardPath.ValueKind == JsonValueKind.String)
        {
            _settings.WireGuardExePath = string.IsNullOrWhiteSpace(wireGuardPath.GetString())
                ? TunnelManager.DefaultWireGuardExePath
                : wireGuardPath.GetString()!.Trim();
            _tunnelManager.SetWireGuardExecutablePath(_settings.WireGuardExePath);
        }
        _settingsService.SavePreservingConnectionState(_settings);
    }

    private async Task SendStateAsync()
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
            return;

        var persistedSettings = _settingsService.Load();
        _settings.AppliedDnsServer = persistedSettings.AppliedDnsServer;
        _settings.AppliedExcludedIpRanges = persistedSettings.AppliedExcludedIpRanges;
        _settings.CurrentConnectedServerHostname = persistedSettings.CurrentConnectedServerHostname;
        _settings.CurrentConnectedEndpointIp = persistedSettings.CurrentConnectedEndpointIp;
        _settings.LastConnectedConnectionMode = persistedSettings.LastConnectedConnectionMode;
        var status = await _tunnelManager.GetStatusAsync(CancellationToken.None);
        var servers = _catalogService.Filter(_settings.LastCountry, _settings.LastCity, _settings.SelectedServerType);
        var connectedServer = status.IsConnected
            ? _catalogService.GetByHostname(status.CurrentServerHostname)
            : null;
        var payload = new
        {
            type = "NATIVE_STATE_UPDATE",
            isConnected = status.IsConnected,
            connectedHostname = status.CurrentServerHostname,
            connectedServer = connectedServer is null ? null : ToUiServer(connectedServer),
            connectedLatencyMs = string.Equals(
                _connectedServerPingHostname,
                status.CurrentServerHostname,
                StringComparison.OrdinalIgnoreCase)
                ? _connectedServerPingMs
                : null,
            connectedPingTimedOut = string.Equals(
                _connectedServerPingHostname,
                status.CurrentServerHostname,
                StringComparison.OrdinalIgnoreCase) && _connectedServerPingTimedOut,
            settings = new
            {
                hasAccessToken = !string.IsNullOrWhiteSpace(_secureStore.Load()?.AccessToken),
                lastCountry = _settings.LastCountry,
                lastCity = _settings.LastCity,
                selectedServerType = _settings.SelectedServerType.ToString(),
                preferredConnectionMode = _settings.PreferredConnectionMode.ToString(),
                lastConnectedConnectionMode = _settings.LastConnectedConnectionMode.ToString(),
                dnsServers = _settings.DnsServer,
                appliedDnsServers = _settings.AppliedDnsServer,
                excludedIpRanges = _settings.ExcludedIpRanges,
                appliedExcludedIpRanges = _settings.AppliedExcludedIpRanges,
                enableKillSwitch = _settings.KillSwitchEnabled,
                alwaysConnectEnabled = _settings.AlwaysConnectEnabled,
                alwaysChooseFastestServer = _settings.AlwaysChooseFastestServer,
                autoStartWithWindows = _settings.AutoStartEnabled,
                wireGuardExePath = _tunnelManager.WireGuardExecutablePath,
                themeMode = _settings.ReactThemeMode,
                startMinimized = _settings.ReactStartMinimized,
                connectVpnOnWindowsStart = _settings.ConnectVpnOnWindowsStart,
                preferredProtocol = "NordLynx (WireGuard)"
            },
            countries = _catalogService.GetCountries(_settings.SelectedServerType),
            cities = string.IsNullOrWhiteSpace(_settings.LastCountry)
                ? Array.Empty<string>()
                : _catalogService.GetCities(_settings.LastCountry, _settings.SelectedServerType),
            servers = servers.Select(ToUiServer).ToArray(),
            automationRules = _automationEngine.GetRules().Select(ToUiAutomationRule).ToArray()
        };

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
    }

    private void OnAutomationRulesChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        BeginInvoke(async () => await SendStateAsync());
    }

    private void OnConnectionStateChanged(object? sender, EventArgs e)
    {
        if (_isDisposing || IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(async () =>
            {
                if (!_isDisposing && !IsDisposed)
                {
                    await RefreshConnectedServerPingAsync(force: false, CancellationToken.None);
                    await SendStateAsync();
                }
            });
        }
        catch (InvalidOperationException) when (_isDisposing || IsDisposed)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _isDisposing = true;
            _webViewReady = false;
            _connectedServerPingTimer.Stop();
            _connectedServerPingTimer.Dispose();
            _automationEngine.RulesChanged -= OnAutomationRulesChanged;
            _tunnelManager.ConnectionStateChanged -= OnConnectionStateChanged;
            _catalogService.PingMeasurementsChanged -= OnPingMeasurementsChanged;
            if (_webView.CoreWebView2 is not null)
            {
                _webView.CoreWebView2.WebMessageReceived -= OnWebMessageReceived;
            }
        }

        base.Dispose(disposing);
    }

    private void SendOperationState(string operation, bool isBusy)
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_OPERATION_STATE",
            operation,
            isBusy
        }));
    }

    private void SendLogs()
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        var entries = ParseLogEntries(_logger.ReadRecentLines());
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_LOGS",
            logs = entries
        }));
    }

    private void SendServerCatalogPage(string? query, bool lowLoadOnly, int offset)
    {
        if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        const int pageSize = 120;
        var result = _catalogService.Search(query, lowLoadOnly, offset, pageSize);
        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_SERVER_CATALOG_PAGE",
            query = query?.Trim() ?? string.Empty,
            lowLoadOnly,
            offset,
            totalCount = result.TotalCount,
            hasMore = offset + result.Servers.Count < result.TotalCount,
            servers = result.Servers.Select(ToUiServer).ToArray()
        }));
    }

    private void OnPingMeasurementsChanged(object? sender, EventArgs e)
    {
        if (_isDisposing || IsDisposed || !IsHandleCreated)
            return;

        try
        {
            // Read the latest snapshot on the UI thread, even if events were queued out of order.
            BeginInvoke(SendServerPingResults);
        }
        catch (InvalidOperationException) when (_isDisposing || IsDisposed)
        {
        }
    }

    private void SendServerPingResults()
    {
        if (_isDisposing || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_SERVER_PING_RESULTS",
            replaceAll = true,
            servers = _catalogService.GetPingMeasurements().Select(ToUiServer).ToArray()
        }));
    }

    private async Task ExportLogsAsync(string text)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Export WireNordAutomation log",
            Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = "log",
            AddExtension = true,
            FileName = $"wirenord-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.log"
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            SendLogActionResult("export", false, "Export cancelled.");
            return;
        }

        await File.WriteAllTextAsync(dialog.FileName, text, Encoding.UTF8);
        SendLogActionResult("export", true, null);
    }

    private void SendLogActionResult(string operation, bool succeeded, string? error)
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_LOG_ACTION_RESULT",
            operation,
            succeeded,
            error
        }));
    }

    private static string ReadTextPayload(JsonElement root) =>
        root.TryGetProperty("text", out var textElement)
            ? textElement.GetString() ?? string.Empty
            : string.Empty;

    private static object[] ParseLogEntries(IReadOnlyList<string> lines)
    {
        var entries = new List<(string Timestamp, string Level, string Category, string Message)>();
        var expression = new Regex(
            @"^\d{4}-\d{2}-\d{2} (?<time>\d{2}:\d{2}:\d{2}\.\d{3}) [+-]\d{2}:\d{2} \[(?<level>[^\]]+)\] (?<message>.*)$",
            RegexOptions.CultureInvariant);

        foreach (var line in lines)
        {
            var match = expression.Match(line);
            if (match.Success)
            {
                var message = match.Groups["message"].Value;
                entries.Add((
                    match.Groups["time"].Value,
                    ResolveUiLogLevel(match.Groups["level"].Value, message),
                    ResolveUiLogCategory(message),
                    message));
            }
            else if (entries.Count > 0 && !string.IsNullOrWhiteSpace(line))
            {
                var previous = entries[^1];
                entries[^1] = previous with { Message = previous.Message + Environment.NewLine + line };
            }
        }

        return entries
            .Select((entry, index) => (object)new
            {
                id = $"native-log-{index}-{entry.Timestamp}-{entry.Message.GetHashCode(StringComparison.Ordinal)}",
                timestamp = entry.Timestamp,
                level = entry.Level,
                category = entry.Category,
                message = entry.Message
            })
            .Reverse()
            .ToArray();
    }

    private static string ResolveUiLogLevel(string level, string message)
    {
        if (string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            return "ERROR";
        }

        if (message.StartsWith("Process start:", StringComparison.OrdinalIgnoreCase))
        {
            return "EXEC";
        }

        if (message.Contains("Connected to ", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Process succeeded", StringComparison.OrdinalIgnoreCase))
        {
            return "SUCCESS";
        }

        if (message.Contains("tunnel", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("WireGuard", StringComparison.OrdinalIgnoreCase))
        {
            return "TUNNEL";
        }

        return "INFO";
    }

    private static string ResolveUiLogCategory(string message)
    {
        if (message.Contains("firewall", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("kill-switch", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("kill switch", StringComparison.OrdinalIgnoreCase))
        {
            return "KillSwitch";
        }

        if (message.Contains("NordVPN", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("server catalog", StringComparison.OrdinalIgnoreCase))
        {
            return "NordVPN API";
        }

        if (message.Contains("automation", StringComparison.OrdinalIgnoreCase))
        {
            return "Automation";
        }

        if (message.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("tunnel", StringComparison.OrdinalIgnoreCase))
        {
            return "WireSock";
        }

        return "System";
    }

    private void SendAutomationResult(bool succeeded, string message)
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
            return;

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_AUTOMATION_RESULT",
            succeeded,
            message
        }));
    }

    private void SendProfileResult(bool succeeded, string? hostname, string? configText, string? error)
    {
        if (!_webViewReady || _webView.CoreWebView2 is null)
            return;

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_PROFILE_RESULT",
            succeeded,
            hostname,
            fileName = "wirenordautomation.conf",
            configText,
            error
        }));
    }

    private async Task SendTunnelMetricsAsync()
    {
        if (_isDisposing || IsDisposed || !Visible || !_webViewReady || _webView.CoreWebView2 is null)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _metricsRefreshActive, 1, 0) != 0)
        {
            return;
        }

        try
        {
            await SendTunnelMetricsCoreAsync();
        }
        finally
        {
            Volatile.Write(ref _metricsRefreshActive, 0);
        }
    }

    private async Task SendTunnelMetricsCoreAsync()
    {
        if (_isDisposing || IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, WireGuardConfigWriter.TunnelName, StringComparison.OrdinalIgnoreCase));
        if (adapter is null || adapter.OperationalStatus != OperationalStatus.Up)
        {
            ResetMetricsSample();
            if (_isDisposing || IsDisposed || _webView.CoreWebView2 is null)
            {
                return;
            }

            _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "NATIVE_TUNNEL_METRICS",
                available = false
            }));
            return;
        }

        var sampledAt = DateTimeOffset.UtcNow;
        if (_lastHandshakeCheckAt is null || sampledAt - _lastHandshakeCheckAt.Value >= TimeSpan.FromSeconds(5))
        {
            _lastHandshakeCheckAt = sampledAt;
            _latestHandshakeAt = await ReadLatestHandshakeAsync();
        }

        if (_isDisposing || IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        var statistics = adapter.GetIPStatistics();
        var elapsedSeconds = _lastMetricsSampleAt is null
            ? 0
            : (sampledAt - _lastMetricsSampleAt.Value).TotalSeconds;
        var downloadMbps = CalculateMbps(statistics.BytesReceived, _lastBytesReceived, elapsedSeconds);
        var uploadMbps = CalculateMbps(statistics.BytesSent, _lastBytesSent, elapsedSeconds);

        _lastBytesReceived = statistics.BytesReceived;
        _lastBytesSent = statistics.BytesSent;
        _lastMetricsSampleAt = sampledAt;

        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            type = "NATIVE_TUNNEL_METRICS",
            available = true,
            interfaceName = adapter.Name,
            bytesReceived = statistics.BytesReceived,
            bytesSent = statistics.BytesSent,
            downloadMbps,
            uploadMbps,
            mtu = adapter.GetIPProperties().GetIPv4Properties()?.Mtu,
            handshakeAgeSec = _latestHandshakeAt is null
                ? (long?)null
                : Math.Max(0, (long)(sampledAt - _latestHandshakeAt.Value).TotalSeconds)
        }));
    }

    private async Task<DateTimeOffset?> ReadLatestHandshakeAsync()
    {
        if (!File.Exists(WireGuardCliPath))
        {
            LogHandshakeError($"WireGuard CLI was not found at {WireGuardCliPath}.");
            return null;
        }

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = WireGuardCliPath,
                    Arguments = $"show {WireGuardConfigWriter.TunnelName} latest-handshakes",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await standardOutput;
            var error = await standardError;
            if (process.ExitCode != 0)
            {
                LogHandshakeError($"WireGuard handshake query failed ({process.ExitCode}): {error.Trim()}");
                return null;
            }

            _lastHandshakeError = null;

            var latestTimestamp = output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(fields => fields.Length >= 2 && long.TryParse(fields[1], out _))
                .Select(fields => long.Parse(fields[1], CultureInfo.InvariantCulture))
                .DefaultIfEmpty(0)
                .Max();

            return latestTimestamp > 0
                ? DateTimeOffset.FromUnixTimeSeconds(latestTimestamp)
                : null;
        }
        catch (Exception ex)
        {
            LogHandshakeError($"WireGuard handshake query failed: {ex.Message}");
            return null;
        }
    }

    private void LogHandshakeError(string message)
    {
        if (string.Equals(_lastHandshakeError, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastHandshakeError = message;
        _logger.Error(message);
    }

    private static double CalculateMbps(long currentBytes, long? previousBytes, double elapsedSeconds)
    {
        if (previousBytes is null || currentBytes < previousBytes.Value || elapsedSeconds <= 0)
        {
            return 0;
        }

        return (currentBytes - previousBytes.Value) * 8d / elapsedSeconds / 1_000_000d;
    }

    private void ResetMetricsSample()
    {
        _lastBytesReceived = null;
        _lastBytesSent = null;
        _lastMetricsSampleAt = null;
        _latestHandshakeAt = null;
        _lastHandshakeCheckAt = null;
    }

    private static object ToUiServer(ServerRecord server) => new
    {
        id = server.Hostname,
        hostname = server.Hostname,
        country = server.Country,
        countryCode = ResolveCountryCode(server),
        city = server.City,
        ip = server.Station,
        load = server.Load,
        latencyMs = server.PingMs is >= 9_999 ? (long?)null : server.PingMs,
        pingTimedOut = server.PingMs is >= 9_999,
        recommended = server.Load < 40,
        protocol = "NordLynx (WireGuard)",
        publicKey = server.PublicKey,
        endpointPort = 51820,
        serverType = server.GroupAliases.FirstOrDefault() ?? "Standard",
        distanceKm = (int)Math.Round(server.DistanceKm),
        groups = server.GroupAliases
    };

    private static object ToUiAutomationRule(AutomationRule rule) => new
    {
        id = rule.Id,
        name = rule.Name,
        description = rule.Description,
        enabled = rule.Enabled,
        type = rule.Type,
        condition = rule.Condition,
        targetServerId = rule.TargetServerId,
        targetProcessName = rule.TargetProcessName,
        targetWifiSsid = rule.TargetWifiSsid,
        trustedWifiSsids = rule.TrustedWifiSsids,
        terminateProcessOnTunnelDrop = rule.TerminateProcessOnTunnelDrop,
        scheduleTime = rule.ScheduleTime,
        action = rule.Action,
        lastTriggered = rule.LastTriggered,
        triggerCount = rule.TriggerCount,
        lastError = rule.LastError
    };

    private static string ResolveCountryCode(ServerRecord server)
    {
        if (!string.IsNullOrWhiteSpace(server.CountryCode))
        {
            return server.CountryCode.Trim().ToUpperInvariant();
        }

        return CountryCodesByName.TryGetValue(server.Country, out var code) ? code : string.Empty;
    }

    private static IReadOnlyDictionary<string, string> BuildCountryCodeLookup()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var region = new RegionInfo(culture.Name);
                result.TryAdd(region.EnglishName, region.TwoLetterISORegionName.ToUpperInvariant());
            }
            catch (ArgumentException)
            {
            }
        }

        return result;
    }

    private void PersistBounds()
    {
        if (WindowState != FormWindowState.Normal)
            return;

        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        _settingsService.SavePreservingConnectionState(_settings);
    }
}
