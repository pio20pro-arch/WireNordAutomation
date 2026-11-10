using WireNordAutomation.Models;
using WireNordAutomation.Services;
using Microsoft.Win32;

namespace WireNordAutomation.UI;

internal sealed class MainForm : Form
{
    private const int WmClose = 0x0010;
    private const int WmQueryEndSession = 0x0011;
    private const int WmEndSession = 0x0016;
    private const int WmPowerBroadcast = 0x0218;
    private const long TimedOutPingMs = 9_999;
    private const int MaxConcurrentPingMeasurements = 4;
    private readonly AppSettingsService _settingsService;
    private readonly SecureStore _secureStore;
    private readonly ServerCatalogService _catalogService;
    private readonly TunnelManager _tunnelManager;
    private readonly AutoStartService _autoStartService;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _busyLock = new(1, 1);
    private readonly SemaphoreSlim _pingRefreshLock = new(1, 1);
    private readonly ToolTip _toolTip = new();
    private readonly System.Windows.Forms.Timer _reconnectBlinkTimer = new() { Interval = 450 };

    private AppSettings _settings;
    private bool _loadingState;
    private bool _isTunnelConnected;
    private bool _pendingExcludedIpsReapply;
    private bool _reconnectBlinkHighlight;
    private bool _excludedIpsCommitInProgress;
    private bool _suppressSelectionEvents;
    private bool _handlingHideToTrayClose;
    private int _pingRefreshVersion;
    private CancellationTokenSource? _pingRefreshCts;
    private TextBox _tokenTextBox = null!;
    private ComboBox _countryComboBox = null!;
    private ComboBox _cityComboBox = null!;
    private ComboBox _serverTypeComboBox = null!;
    private ComboBox _connectionModeComboBox = null!;
    private TextBox _dnsTextBox = null!;
    private TextBox _excludedIpsTextBox = null!;
    private CheckBox _alwaysConnectCheckBox = null!;
    private CheckBox _alwaysChooseFastestCheckBox = null!;
    private CheckBox _killSwitchCheckBox = null!;
    private CheckBox _autoStartCheckBox = null!;
    private Label _advancedWarningLabel = null!;
    private Button _refreshButton = null!;
    private Button _connectButton = null!;
    private Button _reconnectButton = null!;
    private Button _disconnectButton = null!;
    private DataGridView _serverGrid = null!;
    private StatusStrip _statusStrip = null!;
    private ToolStripStatusLabel _statusLabel = null!;
    private ToolStripStatusLabel _connectionLabel = null!;
    private IReadOnlyList<ServerRecord> _filteredServers = Array.Empty<ServerRecord>();

    public MainForm(
        AppSettings settings,
        AppSettingsService settingsService,
        SecureStore secureStore,
        ServerCatalogService catalogService,
        TunnelManager tunnelManager,
        AutoStartService autoStartService,
        FileLogger logger)
    {
        _settings = settings;
        _settingsService = settingsService;
        _secureStore = secureStore;
        _catalogService = catalogService;
        _tunnelManager = tunnelManager;
        _autoStartService = autoStartService;
        _logger = logger;
        _reconnectBlinkTimer.Tick += (_, _) => ToggleReconnectBlink();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _logger.Info("UI event: main form constructed.");
        Resize += (_, _) =>
        {
            if (_loadingState || WindowState != FormWindowState.Normal)
            {
                return;
            }

            PersistWindowBounds();
            _settingsService.SavePreservingConnectionState(_settings);
        };
        ResizeEnd += (_, _) =>
        {
            _logger.Info($"UI event: window resized. Bounds={Bounds}");
            PersistSettings();
        };
        Move += (_, _) =>
        {
            if (WindowState == FormWindowState.Normal)
            {
                _logger.Info($"UI event: window moved. Bounds={Bounds}");
                PersistSettings();
            }
        };

        _loadingState = true;
        try
        {
            BuildUi();
            LoadPersistedState();
        }
        finally
        {
            _loadingState = false;
        }
    }

    public bool AllowClose { get; set; }

    public event EventHandler<string>? ConnectionStatusChanged;

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _logger.Info($"UI event: form closing. Reason={e.CloseReason}, AllowClose={AllowClose}");

        if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (_handlingHideToTrayClose)
            {
                _logger.Info("UI event: repeated user close ignored while hide-to-tray is already in progress.");
                return;
            }

            _handlingHideToTrayClose = true;
            try
            {
                SaveToken();
                SaveControlState();
                PersistWindowBounds();
                _settingsService.SavePreservingConnectionState(_settings);
                Hide();
                _logger.Info("UI event: user close converted to hide-to-tray.");
            }
            catch (Exception ex)
            {
                _logger.Error($"UI event: hide-to-tray failed: {ex}");
            }
            finally
            {
                _handlingHideToTrayClose = false;
            }

            return;
        }

        SaveToken();
        SaveControlState();
        PersistWindowBounds();
        _settingsService.SavePreservingConnectionState(_settings);

        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _logger.Info($"UI event: form closed. Reason={e.CloseReason}");
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        CancelPendingPingRefresh();
        _reconnectBlinkTimer.Stop();
        _reconnectBlinkTimer.Dispose();
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is WmPowerBroadcast or WmClose or WmQueryEndSession or WmEndSession)
        {
            _logger.Info($"Window message received. Message=0x{m.Msg:X4}, WParam=0x{m.WParam.ToInt64():X}, LParam=0x{m.LParam.ToInt64():X}");
        }

        base.WndProc(ref m);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        _logger.Info($"Windows power mode changed. Mode={e.Mode}");
    }

    public async Task ShowAndRefreshAsync(string source = "unknown")
    {
        _logger.Info($"UI event: ShowAndRefresh requested. Source={source}, WasVisible={Visible}, RefreshOnWindowShow={_settings.RefreshOnWindowShow}");
        if (!Visible)
        {
            Show();
        }

        WindowState = FormWindowState.Normal;
        Activate();

        await RefreshServersSilentlyAsync();
    }

    public async Task RefreshServersAsync()
    {
        _logger.Info($"UI event: Refresh requested. Country={CurrentCountry}, City={CurrentCity}, ServerType={CurrentServerType}");
        await RunBusyAsync(
            "Refreshing server catalog...",
            async ct =>
            {
                SaveToken();
                SaveControlState();
                await _tunnelManager.PrepareNordVpnApiAccessAsync(ct);
                await _catalogService.RefreshAsync(ct);
                await InvokeAsync(() =>
                {
                    PopulateLocationFilters();
                    BindServers();
                });
                await Task.WhenAll(
                    RefreshPingMeasurementsAsync(ct),
                    RefreshStatusAsync());
            });
    }

    public async Task RefreshServersSilentlyAsync()
    {
        _logger.Info($"UI event: silent refresh requested. Visible={Visible}, Country={CurrentCountry}, City={CurrentCity}, ServerType={CurrentServerType}");
        SaveControlState();
        try
        {
            var cacheIsFresh = _catalogService.HasFreshCache();
            if (!cacheIsFresh)
            {
                _logger.Info("Server cache is missing or older than 12 hours; refreshing catalog from NordVPN.");
                await _tunnelManager.PrepareNordVpnApiAccessAsync(CancellationToken.None);
                await _catalogService.RefreshAsync(CancellationToken.None);
            }
            else
            {
                _logger.Info("Server catalog refresh skipped; disk cache is newer than 12 hours.");
            }

            await InvokeAsync(() =>
            {
                PopulateLocationFilters();
                BindServers();
            });
            await Task.WhenAll(
                RefreshPingMeasurementsAsync(CancellationToken.None),
                RefreshStatusAsync());
        }
        catch
        {
            _logger.Info("UI event: silent refresh ignored failure.");
        }
    }

    public async Task RefreshPingsForReactUiAsync(string country, string city, ServerTypeOption serverType)
    {
        var servers = _catalogService.Filter(country, city, serverType);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await RefreshPingMeasurementsAsync(cts.Token, requestedServers: servers);
    }

    public async Task RefreshPingsForReactUiAsync(
        IReadOnlyList<ServerRecord> servers,
        TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        await RefreshPingMeasurementsAsync(cts.Token, servers.Count, servers);
    }

    public async Task InitializeBackgroundAsync()
    {
        _logger.Info($"UI event: background initialization requested. RefreshOnWindowShow={_settings.RefreshOnWindowShow}");
        await RefreshServersSilentlyAsync();
    }

    public async Task ReconnectBestAsync()
    {
        _logger.Info($"UI event: Reconnect requested. Country={CurrentCountry}, City={CurrentCity}, ServerType={CurrentServerType}, EndpointMode={CurrentConnectionMode}");
        await RunBusyAsync(
            "Reconnecting to best server...",
            async ct =>
            {
                SaveToken();
                SaveControlState();
                await _tunnelManager.ReconnectBestAsync(CurrentCountry, CurrentCity, ct);
                await Task.WhenAll(
                    RefreshStatusAsync(),
                    InvokeAsync(() => ClearExcludedIpsPendingIndicator("reconnect succeeded")),
                    RefreshPingMeasurementsAsync(ct));
            });
    }

    public async Task DisconnectAsync()
    {
        _logger.Info("UI event: Disconnect requested.");
        await RunBusyAsync(
            "Disconnecting tunnel...",
            async ct =>
            {
                await _tunnelManager.DisconnectAsync(ct);
                _settings.CurrentConnectedServerHostname = string.Empty;
                _settings.CurrentConnectedEndpointIp = string.Empty;
                PersistSettings();
                await RefreshStatusAsync();
            });
    }

    private void BuildUi()
    {
        SuspendLayout();

        Text = "WireNordAutomation";
        MinimumSize = new Size(1080, 700);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(243, 246, 251);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 12,
            Padding = new Padding(12)
        };
        for (var i = 0; i < 11; i++)
        {
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var tokenPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            AutoSize = true
        };
        tokenPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190f));
        tokenPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

        tokenPanel.Controls.Add(new Label
        {
            Text = "Access token",
            Anchor = AnchorStyles.Left,
            AutoSize = true,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold)
        }, 0, 0);

        _tokenTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            UseSystemPasswordChar = true,
            PlaceholderText = "Paste NordVPN access token"
        };
        _tokenTextBox.Enter += (_, _) => _logger.Info("UI event: Access token field focused.");
        _tokenTextBox.Leave += (_, _) =>
        {
            _logger.Info($"UI event: Access token field changed. HasToken={!string.IsNullOrWhiteSpace(_tokenTextBox.Text)}");
            SaveToken();
        };
        tokenPanel.Controls.Add(_tokenTextBox, 1, 0);

        _countryComboBox = CreateSearchableDropDown();
        _countryComboBox.Name = "Country";
        _countryComboBox.SelectedIndexChanged += (_, _) => OnCountryChanged();
        _countryComboBox.Leave += (_, _) => OnCountryChanged();
        _cityComboBox = CreateSearchableDropDown();
        _cityComboBox.Name = "City";
        _cityComboBox.SelectedIndexChanged += (_, _) => OnCityChanged();
        _cityComboBox.Leave += (_, _) => OnCityChanged();
        _serverTypeComboBox = CreateEnumDropDown();
        _serverTypeComboBox.SelectedIndexChanged += (_, _) => OnServerTypeChanged();
        _serverTypeComboBox.SelectionChangeCommitted += (_, _) => PersistControlStateIfReady("Server type committed");
        _serverTypeComboBox.Leave += (_, _) => PersistControlStateIfReady("Server type left");
        _connectionModeComboBox = CreateEnumDropDown();
        _connectionModeComboBox.SelectedIndexChanged += (_, _) => OnConnectionModeChanged();
        _connectionModeComboBox.SelectionChangeCommitted += (_, _) => PersistControlStateIfReady("Endpoint mode committed");
        _connectionModeComboBox.Leave += (_, _) => PersistControlStateIfReady("Endpoint mode left");
        _dnsTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            PlaceholderText = WireGuardConfigWriter.DefaultDns
        };
        _dnsTextBox.Enter += (_, _) => _logger.Info("UI event: DNS field focused.");
        _dnsTextBox.Leave += (_, _) => OnDnsChanged();
        _excludedIpsTextBox = new TextBox
        {
            Dock = DockStyle.Top,
            PlaceholderText = "Example: 1.1.1.1, 10.0.0.0/8, 2001:db8::/32"
        };
        _excludedIpsTextBox.Enter += (_, _) => _logger.Info("UI event: Exclude IPs field focused.");
        _excludedIpsTextBox.TextChanged += (_, _) => OnExcludedIpsChanged();
        _excludedIpsTextBox.Leave += async (_, _) => await OnExcludedIpsCommittedAsync();

        var countryRow = CreateFieldRow("Country", _countryComboBox, new Padding(0, 12, 0, 8));
        var cityRow = CreateFieldRow("City", _cityComboBox, new Padding(0, 0, 0, 8));
        var serverTypeRow = CreateFieldRow("Server type", _serverTypeComboBox, new Padding(0, 0, 0, 8));
        var connectionModeRow = CreateFieldRow("Endpoint mode", _connectionModeComboBox, new Padding(0, 0, 0, 8));
        var dnsRow = CreateFieldRow("DNS", _dnsTextBox, new Padding(0, 0, 0, 8));
        var excludedIpsRow = CreateFieldRow("Exclude IPs", _excludedIpsTextBox, new Padding(0, 0, 0, 10));

        var optionsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 10)
        };

        _killSwitchCheckBox = new CheckBox
        {
            Text = "Kill switch",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 16, 0)
        };
        _killSwitchCheckBox.CheckedChanged += async (_, _) => await OnKillSwitchChangedAsync();
        optionsPanel.Controls.Add(_killSwitchCheckBox);

        _alwaysConnectCheckBox = new CheckBox
        {
            Text = "Connect VPN at app start",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 16, 0)
        };
        _alwaysConnectCheckBox.CheckedChanged += (_, _) => OnAlwaysConnectChanged();
        optionsPanel.Controls.Add(_alwaysConnectCheckBox);

        _alwaysChooseFastestCheckBox = new CheckBox
        {
            Text = "Always choose fastest server",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 16, 0)
        };
        _alwaysChooseFastestCheckBox.CheckedChanged += (_, _) => OnAlwaysChooseFastestServerChanged();
        optionsPanel.Controls.Add(_alwaysChooseFastestCheckBox);

        _autoStartCheckBox = new CheckBox
        {
            Text = "Start with Windows",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 4, 0, 0)
        };
        _autoStartCheckBox.CheckedChanged += async (_, _) => await OnAutoStartChangedAsync();
        optionsPanel.Controls.Add(_autoStartCheckBox);

        _advancedWarningLabel = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ForeColor = Color.FromArgb(140, 72, 0),
            Margin = new Padding(0, 0, 0, 8),
            Text = "Dedicated, Onion and Double routes may require subscription support or special routing behavior."
        };

        var hintLabel = new Label
        {
            Text = "Single-click a server row to switch immediately. Endpoint mode supports IP only, hostname only, or hostname with IP fallback.",
            Dock = DockStyle.Top,
            AutoSize = true,
            ForeColor = Color.FromArgb(70, 78, 92),
            Margin = new Padding(0, 0, 0, 12)
        };

        var buttonPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.LeftToRight,
            AutoSize = true,
            WrapContents = false,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 0, 0, 12)
        };

        _refreshButton = CreateActionButton("Refresh", async () =>
        {
            _logger.Info("UI event: Refresh button clicked.");
            await RefreshServersAsync();
        });
        _connectButton = CreateActionButton("Connect", async () =>
        {
            _logger.Info($"UI event: Connect button clicked. SelectedServer={GetSelectedServer()?.Hostname ?? "<none>"}");
            if (GetSelectedServer() is { } server)
            {
                await ConnectAsync(server);
            }
        });
        _reconnectButton = CreateActionButton("Reconnect", async () =>
        {
            _logger.Info("UI event: Reconnect button clicked.");
            await ReconnectBestAsync();
        });
        _disconnectButton = CreateActionButton("Disconnect", async () =>
        {
            _logger.Info("UI event: Disconnect button clicked.");
            await DisconnectAsync();
        });
        ApplyReconnectButtonStyle(false);
        buttonPanel.Controls.AddRange([_refreshButton, _connectButton, _reconnectButton, _disconnectButton]);

        _serverGrid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoGenerateColumns = false,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        _serverGrid.ColumnHeaderMouseClick += (_, eventArgs) => OnSortChanged(eventArgs.ColumnIndex);
        _serverGrid.CellClick += async (_, eventArgs) =>
        {
            if (eventArgs.RowIndex >= 0 && _serverGrid.Rows[eventArgs.RowIndex].DataBoundItem is ServerRecord server)
            {
                _logger.Info($"UI event: server grid row clicked. Hostname={server.Hostname}, Country={server.Country}, City={server.City}, Load={server.Load}, PingMs={server.PingMs?.ToString() ?? "<none>"}");
                await ConnectAsync(server);
            }
        };
        _serverGrid.CellFormatting += OnServerGridCellFormatting;
        _serverGrid.SelectionChanged += (_, _) => OnServerSelectionChanged();

        _serverGrid.Columns.Add(CreateTextColumn("Name", nameof(ServerRecord.Name), 110));
        _serverGrid.Columns.Add(CreateTextColumn("Hostname", nameof(ServerRecord.Hostname), 190));
        _serverGrid.Columns.Add(CreateTextColumn("Country", nameof(ServerRecord.Country), 150));
        _serverGrid.Columns.Add(CreateTextColumn("City", nameof(ServerRecord.City), 140));
        _serverGrid.Columns.Add(CreateNumberColumn("Load", nameof(ServerRecord.Load), 80));
        _serverGrid.Columns.Add(CreateNumberColumn("Ping (ms)", nameof(ServerRecord.PingMs), 90));
        _serverGrid.Columns.Add(CreateNumberColumn("Distance (km)", nameof(ServerRecord.DistanceKm), 110, "N0"));
        _serverGrid.Columns.Add(CreateTextColumn("Groups", nameof(ServerRecord.GroupAliasesDisplay), 170));

        _statusStrip = new StatusStrip();
        _statusLabel = new ToolStripStatusLabel("Ready");
        _connectionLabel = new ToolStripStatusLabel("Disconnected");
        _statusStrip.Items.Add(_statusLabel);
        _statusStrip.Items.Add(new ToolStripStatusLabel { Spring = true });
        _statusStrip.Items.Add(_connectionLabel);

        root.Controls.Add(tokenPanel, 0, 0);
        root.Controls.Add(countryRow, 0, 1);
        root.Controls.Add(cityRow, 0, 2);
        root.Controls.Add(serverTypeRow, 0, 3);
        root.Controls.Add(connectionModeRow, 0, 4);
        root.Controls.Add(dnsRow, 0, 5);
        root.Controls.Add(excludedIpsRow, 0, 6);
        root.Controls.Add(optionsPanel, 0, 7);
        root.Controls.Add(_advancedWarningLabel, 0, 8);
        root.Controls.Add(hintLabel, 0, 9);
        root.Controls.Add(buttonPanel, 0, 10);
        root.Controls.Add(_serverGrid, 0, 11);

        Controls.Add(root);
        Controls.Add(_statusStrip);

        RefreshServerTypeChoices();
        RefreshConnectionModeChoices();
        ResumeLayout();
    }

    private void LoadPersistedState()
    {
        _logger.Info("UI event: loading persisted UI state.");
        _settings = _settingsService.Load();
        var secret = _secureStore.Load();
        if (secret is not null)
        {
            _tokenTextBox.Text = secret.AccessToken;
        }

        if (_settings.WindowWidth > 0 && _settings.WindowHeight > 0)
        {
            Size = new Size(_settings.WindowWidth, _settings.WindowHeight);
        }

        if (_settings.WindowLeft >= 0 && _settings.WindowTop >= 0)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(_settings.WindowLeft, _settings.WindowTop);
        }

        SelectEnumValue(_serverTypeComboBox, _settings.SelectedServerType);
        SelectEnumValue(_connectionModeComboBox, _settings.PreferredConnectionMode);
        _dnsTextBox.Text = string.IsNullOrWhiteSpace(_settings.DnsServer) ? WireGuardConfigWriter.DefaultDns : _settings.DnsServer;
        _excludedIpsTextBox.Text = _settings.ExcludedIpRanges;
        _alwaysConnectCheckBox.Checked = _settings.AlwaysConnectEnabled;
        _alwaysChooseFastestCheckBox.Checked = _settings.AlwaysChooseFastestServer;
        _killSwitchCheckBox.Checked = _settings.KillSwitchEnabled;
        _autoStartCheckBox.Checked = _settings.AutoStartEnabled;
        if (_catalogService.GetCountries().Count > 0)
        {
            PopulateLocationFilters();
            BindServers();
        }

        UpdateAdvancedControls();
        UpdateExcludedIpsPendingIndicator(false);
        _logger.Info($"UI event: persisted UI state loaded. Country={_settings.LastCountry}, City={_settings.LastCity}, ServerType={_settings.SelectedServerType}, EndpointMode={_settings.PreferredConnectionMode}, LastServer={_settings.LastServerHostname}, KillSwitch={_settings.KillSwitchEnabled}, AlwaysConnect={_settings.AlwaysConnectEnabled}, AutoStart={_settings.AutoStartEnabled}");
    }

    private async Task ConnectAsync(ServerRecord server)
    {
        _logger.Info($"UI event: connect workflow started. RequestedServer={server.Hostname}, Country={server.Country}, City={server.City}, Load={server.Load}, EndpointMode={CurrentConnectionMode}, CandidateCount={GetConnectionCandidates(server).Count}");
        await RunBusyAsync(
            $"Connecting to {server.Hostname}...",
            async ct =>
            {
                SaveToken();
                SaveControlState();
                var token = _tokenTextBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new InvalidOperationException("Access token is required.");
                }

                var connectedServer = await _tunnelManager.ConnectAnyAsync(GetConnectionCandidates(server), token, ct);
                _logger.Info($"UI event: connect workflow succeeded. ConnectedServer={connectedServer.Hostname}");
                _settings.LastServerHostname = connectedServer.Hostname;
                _settings.LastCountry = connectedServer.Country;
                _settings.LastCity = connectedServer.City;
                _settings.LastConnectedServerType = CurrentServerType;
                _settings.CurrentConnectedServerHostname = connectedServer.Hostname;
                ReloadRouteStateFromSettings();
                PersistSettings();
                await Task.WhenAll(
                    RefreshStatusAsync(),
                    InvokeAsync(() => _connectionLabel.Text = $"Connected: {connectedServer.Hostname}"),
                    InvokeAsync(() =>
                    {
                        ClearExcludedIpsPendingIndicator("connect succeeded");
                        SelectServerByHostname();
                    }));
                await RefreshPingMeasurementsAsync(ct);
            });
    }

    private async Task RunBusyAsync(string statusText, Func<CancellationToken, Task> action)
    {
        if (!await _busyLock.WaitAsync(0))
        {
            _logger.Info($"UI event: busy operation skipped because another operation is active. RequestedStatus={statusText}");
            return;
        }

        using var cts = new CancellationTokenSource();

        try
        {
            _logger.Info($"UI event: busy operation started. Status={statusText}");
            SetBusy(true, statusText);
            await action(cts.Token);
            _logger.Info($"UI event: busy operation completed. Status={statusText}");
            SetStatus(statusText.Replace("...", string.Empty));
        }
        catch (Exception ex)
        {
            _logger.Error($"UI event: busy operation failed. Status={statusText}. Error={ex}");
            _logger.Error(ex.ToString());
            try
            {
                await RefreshStatusAsync();
            }
            catch
            {
            }

            MessageBox.Show(this, ex.Message, "WireNordAutomation", MessageBoxButtons.OK, MessageBoxIcon.Error);
            SetStatus("Operation failed");
        }
        finally
        {
            SetBusy(false, "Ready");
            _busyLock.Release();
        }
    }

    private async Task RefreshStatusAsync()
    {
        var status = await _tunnelManager.GetStatusAsync(CancellationToken.None);
        var persistedSettings = _settingsService.Load();
        await InvokeAsync(() =>
        {
            _settings.AppliedExcludedIpRanges = persistedSettings.AppliedExcludedIpRanges;
            _settings.CurrentConnectedServerHostname = persistedSettings.CurrentConnectedServerHostname;
            _settings.CurrentConnectedEndpointIp = persistedSettings.CurrentConnectedEndpointIp;
            _isTunnelConnected = status.IsConnected;
              var currentHostname = string.IsNullOrWhiteSpace(persistedSettings.CurrentConnectedServerHostname)
                  ? status.CurrentServerHostname
                  : persistedSettings.CurrentConnectedServerHostname;
              _connectionLabel.Text = status.IsConnected
                  ? $"Connected: {currentHostname}"
                  : $"Disconnected ({status.ServiceState.Replace("              ", " ")}";
              UpdateExcludedIpsPendingIndicator(status.IsConnected, "status refresh");
            var trayStatus = status.IsConnected
                ? $"Connected to: {currentHostname}\n{status.ServiceState.Replace("              ", "")}"
                : $"Disconnected: {status.ServiceState.Replace("              ", " ")}";
                
            ConnectionStatusChanged?.Invoke(this, trayStatus);
          });
      }

    public Task RefreshConnectionStatusAsync()
    {
        return RefreshStatusAsync();
    }

    private void PopulateLocationFilters()
    {
        _suppressSelectionEvents = true;
        try
        {
            var countries = _catalogService.GetCountries(CurrentServerType);
            SetComboItems(_countryComboBox, countries, _settings.LastCountry);
            PopulateCities();
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void PopulateCities()
    {
        _suppressSelectionEvents = true;
        try
        {
            if (string.IsNullOrWhiteSpace(CurrentCountry))
            {
                _cityComboBox.DataSource = null;
                return;
            }

            var cities = _catalogService.GetCities(CurrentCountry, CurrentServerType);
            SetComboItems(_cityComboBox, cities, _settings.LastCity);
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void OnCountryChanged()
    {
        if (_loadingState || _suppressSelectionEvents)
        {
            return;
        }

        CommitComboTextSelection(_countryComboBox);
        _logger.Info($"UI event: Country changed. Country={CurrentCountry}");
        _settings.LastCountry = CurrentCountry;
        PopulateCities();
        PersistSettings();
        BindServers();
        RequestPingRefresh();
    }

    private void OnCityChanged()
    {
        if (_loadingState || _suppressSelectionEvents)
        {
            return;
        }

        CommitComboTextSelection(_cityComboBox);
        _logger.Info($"UI event: City changed. Country={CurrentCountry}, City={CurrentCity}");
        _settings.LastCity = CurrentCity;
        PersistSettings();
        BindServers();
        RequestPingRefresh();
    }

    private void OnServerTypeChanged()
    {
        if (_loadingState || _suppressSelectionEvents)
        {
            return;
        }

        _logger.Info($"UI event: Server type changed. ServerType={CurrentServerType}");
        _settings.SelectedServerType = CurrentServerType;
        PersistSettings();
        PopulateLocationFilters();
        BindServers();
        UpdateAdvancedControls();
        RequestPingRefresh();
    }

    private void OnConnectionModeChanged()
    {
        if (_loadingState || _suppressSelectionEvents)
        {
            return;
        }

        _logger.Info($"UI event: Endpoint mode changed. EndpointMode={CurrentConnectionMode}");
        _settings.PreferredConnectionMode = CurrentConnectionMode;
        PersistSettings();
    }

    private void OnAlwaysChooseFastestServerChanged()
    {
        if (_loadingState)
        {
            return;
        }

        _logger.Info($"UI event: Always choose fastest server changed. Enabled={_alwaysChooseFastestCheckBox.Checked}");
        _settings.AlwaysChooseFastestServer = _alwaysChooseFastestCheckBox.Checked;
        PersistSettings();
    }

    private void OnServerSelectionChanged()
    {
        if (_loadingState || _suppressSelectionEvents)
        {
            return;
        }

        if (GetSelectedServer() is not { } server)
        {
            return;
        }

        _logger.Info($"UI event: server grid selection changed. Hostname={server.Hostname}, Country={server.Country}, City={server.City}, Load={server.Load}, PingMs={server.PingMs?.ToString() ?? "<none>"}");
        _settings.LastServerHostname = server.Hostname;
        PersistSettings();
    }

    private void OnDnsChanged()
    {
        _logger.Info($"UI event: DNS changed. Value={SanitizeForLog(string.IsNullOrWhiteSpace(_dnsTextBox.Text) ? WireGuardConfigWriter.DefaultDns : _dnsTextBox.Text.Trim())}");
        _settings.DnsServer = string.IsNullOrWhiteSpace(_dnsTextBox.Text) ? WireGuardConfigWriter.DefaultDns : _dnsTextBox.Text.Trim();
        PersistSettings();
        UpdateAdvancedControls();
    }

    private void OnExcludedIpsChanged()
    {
        if (_loadingState)
        {
            return;
        }

        var normalized = _excludedIpsTextBox.Text.Trim();
        _logger.Info($"UI event: Exclude IPs changed. Value={SanitizeForLog(normalized)}");
        if (_excludedIpsCommitInProgress || !string.IsNullOrWhiteSpace(normalized))
        {
            _settings.ExcludedIpRanges = normalized;
            PersistSettings();
        }
        else
        {
            _logger.Info("UI event: transient empty Exclude IPs change ignored to preserve last saved whitelist.");
        }

        UpdateExcludedIpsPendingIndicator(_isTunnelConnected);
        UpdateAdvancedControls();
    }

    private async Task OnExcludedIpsCommittedAsync()
    {
        _excludedIpsCommitInProgress = true;
        try
        {
            OnExcludedIpsChanged();
            _logger.Info($"UI event: Exclude IPs committed. Value={SanitizeForLog(_excludedIpsTextBox.Text.Trim())}");
            await _tunnelManager.SyncExcludedRoutesAsync(CancellationToken.None);
            ReloadRouteStateFromSettings();
            UpdateExcludedIpsPendingIndicator(_isTunnelConnected, "exclude ips committed");
            _logger.Info($"UI event: Exclude IPs route sync completed. Applied={SanitizeForLog(_settings.AppliedExcludedIpRanges)}");
        }
        catch (Exception ex)
        {
            _logger.Error($"UI event: Exclude IPs route sync failed. Error={ex}");
            MessageBox.Show(this, ex.Message, "WireNordAutomation", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _excludedIpsCommitInProgress = false;
        }
    }

    private void OnAlwaysConnectChanged()
    {
        if (_loadingState)
        {
            return;
        }

        _logger.Info($"UI event: Always connect changed. Enabled={_alwaysConnectCheckBox.Checked}");
        _settings.AlwaysConnectEnabled = _alwaysConnectCheckBox.Checked;
        PersistSettings();
    }

    private async Task OnKillSwitchChangedAsync()
    {
        if (_loadingState)
        {
            return;
        }

        if (_busyLock.CurrentCount == 0)
        {
            return;
        }

        _settings.KillSwitchEnabled = _killSwitchCheckBox.Checked;
        _logger.Info($"UI event: Kill switch changed. Enabled={_settings.KillSwitchEnabled}");
        PersistSettings();
        UpdateAdvancedControls();

        try
        {
            await _tunnelManager.SetKillSwitchEnabledAsync(
                _settings.KillSwitchEnabled,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Error(ex.ToString());
            MessageBox.Show(this, ex.Message, "WireNordAutomation", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task OnAutoStartChangedAsync()
    {
        if (_loadingState)
        {
            return;
        }

        var enabled = _autoStartCheckBox.Checked;
        _logger.Info($"UI event: Start with Windows changed. Enabled={enabled}");
        try
        {
            await _autoStartService.SetEnabledAsync(enabled, CancellationToken.None);
            _settings.AutoStartEnabled = enabled;
            PersistSettings();
            UpdateAdvancedControls();
        }
        catch (Exception ex)
        {
            _logger.Error(ex.ToString());
            _loadingState = true;
            try
            {
                _autoStartCheckBox.Checked = !enabled;
            }
            finally
            {
                _loadingState = false;
            }

            MessageBox.Show(this, ex.Message, "WireNordAutomation", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnSortChanged(int columnIndex)
    {
        var dataPropertyName = _serverGrid.Columns[columnIndex].DataPropertyName;
        _logger.Info($"UI event: server grid sort clicked. Column={dataPropertyName}, PreviousColumn={_settings.LastSortColumn}, PreviousAscending={_settings.LastSortAscending}");
        if (_settings.LastSortColumn == dataPropertyName)
        {
            _settings.LastSortAscending = !_settings.LastSortAscending;
        }
        else
        {
            _settings.LastSortColumn = dataPropertyName;
            _settings.LastSortAscending = true;
        }

        PersistSettings();
        _logger.Info($"UI event: server grid sort applied. Column={_settings.LastSortColumn}, Ascending={_settings.LastSortAscending}");
        BindServers();
        RequestPingRefresh();
    }

    private void BindServers()
    {
        _filteredServers = ServerCatalogService.Sort(
            _catalogService.Filter(CurrentCountry, CurrentCity, CurrentServerType),
            _settings.LastSortColumn,
            _settings.LastSortAscending);

        _logger.Info($"UI event: server grid bound. Count={_filteredServers.Count}, Country={CurrentCountry}, City={CurrentCity}, ServerType={CurrentServerType}, Sort={_settings.LastSortColumn}, Ascending={_settings.LastSortAscending}");
        _serverGrid.DataSource = new BindingSource { DataSource = _filteredServers.ToList() };
        ApplySortGlyph();
        SelectServerByHostname();
    }

    private void ApplySortGlyph()
    {
        foreach (DataGridViewColumn column in _serverGrid.Columns)
        {
            column.HeaderCell.SortGlyphDirection = SortOrder.None;
        }

        var target = _serverGrid.Columns
            .Cast<DataGridViewColumn>()
            .FirstOrDefault(column => string.Equals(column.DataPropertyName, _settings.LastSortColumn, StringComparison.Ordinal));

        if (target is not null)
        {
            target.HeaderCell.SortGlyphDirection = _settings.LastSortAscending ? SortOrder.Ascending : SortOrder.Descending;
        }
    }

    private void SelectServerByHostname()
    {
        if (string.IsNullOrWhiteSpace(_settings.LastServerHostname))
        {
            return;
        }

        foreach (DataGridViewRow row in _serverGrid.Rows)
        {
            if (row.DataBoundItem is ServerRecord server &&
                string.Equals(server.Hostname, _settings.LastServerHostname, StringComparison.OrdinalIgnoreCase))
            {
                row.Selected = true;
                _serverGrid.CurrentCell = row.Cells[0];
                _logger.Info($"UI event: remembered server selected in grid. Hostname={server.Hostname}");
                break;
            }
        }
    }

    private ServerRecord? GetSelectedServer()
    {
        return _serverGrid.CurrentRow?.DataBoundItem as ServerRecord;
    }

    private IReadOnlyList<ServerRecord> GetConnectionCandidates(ServerRecord selectedServer)
    {
        if (_filteredServers.Count == 0)
        {
            return [selectedServer];
        }

        var selectedIndex = _filteredServers
            .Select((server, index) => new { server, index })
            .FirstOrDefault(item => string.Equals(item.server.Hostname, selectedServer.Hostname, StringComparison.OrdinalIgnoreCase))
            ?.index ?? -1;

        return selectedIndex < 0
            ? _filteredServers
            : _filteredServers.Skip(selectedIndex).ToArray();
    }

    private string CurrentCountry => GetCurrentComboValue(_countryComboBox);

    private string CurrentCity => GetCurrentComboValue(_cityComboBox);

    private ServerTypeOption CurrentServerType => GetSelectedEnumValue(_serverTypeComboBox, _settings.SelectedServerType);

    private ConnectionMode CurrentConnectionMode => GetSelectedEnumValue(_connectionModeComboBox, _settings.PreferredConnectionMode);

    private void SaveToken()
    {
        var token = _tokenTextBox.Text.Trim();
        var existing = _secureStore.Load();
        _secureStore.Save(new AuthSecret
        {
            AccessToken = token,
            NordLynxPrivateKey = existing is not null && string.Equals(existing.AccessToken, token, StringComparison.Ordinal)
                ? existing.NordLynxPrivateKey
                : string.Empty
        });
        _logger.SetSecrets(token);
        _logger.Info($"UI event: access token persisted. HasToken={!string.IsNullOrWhiteSpace(token)}");
    }

    private void SaveControlState()
    {
        if (_countryComboBox.Items.Count > 0 && !string.IsNullOrWhiteSpace(CurrentCountry))
        {
            _settings.LastCountry = CurrentCountry;
        }

        if (_cityComboBox.Items.Count > 0 && !string.IsNullOrWhiteSpace(CurrentCity))
        {
            _settings.LastCity = CurrentCity;
        }

        _settings.SelectedServerType = CurrentServerType;
        _settings.PreferredConnectionMode = CurrentConnectionMode;
        _settings.LastServerHostname = GetSelectedServer()?.Hostname ?? _settings.LastServerHostname;
        _settings.DnsServer = string.IsNullOrWhiteSpace(_dnsTextBox.Text) ? WireGuardConfigWriter.DefaultDns : _dnsTextBox.Text.Trim();
        _settings.ExcludedIpRanges = _excludedIpsTextBox.Text.Trim();
        _settings.AlwaysConnectEnabled = _alwaysConnectCheckBox.Checked;
        _settings.AlwaysChooseFastestServer = _alwaysChooseFastestCheckBox.Checked;
        _settings.KillSwitchEnabled = _killSwitchCheckBox.Checked;
        _settings.AutoStartEnabled = _autoStartCheckBox.Checked;
        _logger.Info($"UI event: control state saved. Country={_settings.LastCountry}, City={_settings.LastCity}, ServerType={_settings.SelectedServerType}, EndpointMode={_settings.PreferredConnectionMode}, LastServer={_settings.LastServerHostname}, KillSwitch={_settings.KillSwitchEnabled}, AlwaysConnect={_settings.AlwaysConnectEnabled}, Fastest={_settings.AlwaysChooseFastestServer}, AutoStart={_settings.AutoStartEnabled}");
        PersistSettings();
    }

    private void PersistSettings()
    {
        PersistWindowBounds();
        _settingsService.SavePreservingConnectionState(_settings);
    }

    private void PersistWindowBounds()
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.WindowLeft = bounds.Left;
        _settings.WindowTop = bounds.Top;
        _settings.WindowWidth = bounds.Width;
        _settings.WindowHeight = bounds.Height;
    }

    private static string SanitizeForLog(string value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? "<empty>"
            : value.Replace(Environment.NewLine, " ", StringComparison.Ordinal).Trim();
    }

    private void RefreshServerTypeChoices()
    {
        var items = new List<EnumChoice<ServerTypeOption>>
        {
            new(ServerTypeOption.Any, "Any - all WireGuard-capable groups"),
            new(ServerTypeOption.Standard, "Standard - general-purpose NordVPN servers"),
            new(ServerTypeOption.P2P, "P2P - peer-to-peer optimized"),
            new(ServerTypeOption.Dedicated, "Dedicated - requires Dedicated IP add-on"),
            new(ServerTypeOption.Onion, "Onion - Onion Over VPN route"),
            new(ServerTypeOption.Double, "Double - Double VPN chain")
        };

        SetEnumChoices(_serverTypeComboBox, items, 420);
        SelectEnumValue(_serverTypeComboBox, _settings.SelectedServerType);
    }

    private void RefreshConnectionModeChoices()
    {
        var items = new List<EnumChoice<ConnectionMode>>
        {
            new(ConnectionMode.ForceIp, "IP only"),
            new(ConnectionMode.ForceHostname, "Hostname only"),
            new(ConnectionMode.HostnameWithIpFallback, "Hostname with IP fallback")
        };

        SetEnumChoices(_connectionModeComboBox, items, 320);
        SelectEnumValue(_connectionModeComboBox, _settings.PreferredConnectionMode);
    }

    private void UpdateAdvancedControls()
    {
        _advancedWarningLabel.Visible = IsAdvancedServerType(CurrentServerType);
        _toolTip.SetToolTip(_serverTypeComboBox, GetServerTypeDescription(CurrentServerType));
        _toolTip.SetToolTip(_connectionModeComboBox, "Choose IP only, hostname only, or hostname with automatic IP fallback.");
        _toolTip.SetToolTip(_dnsTextBox, "DNS written directly to the WireGuard config.");
        _toolTip.SetToolTip(_excludedIpsTextBox, "Comma-separated IPs or CIDR subnets to keep outside the tunnel.");
        _toolTip.SetToolTip(_killSwitchCheckBox, "Blocks traffic while the tunnel is down when enabled.");
        _toolTip.SetToolTip(_alwaysChooseFastestCheckBox, "After refresh, switches to the fastest server from the ten lowest-load servers when the current server drops out.");
        _toolTip.SetToolTip(_autoStartCheckBox, "Starts the app from a scheduled task at Windows sign-in and keeps it in the tray.");
    }

    private void UpdateExcludedIpsPendingIndicator(bool isConnected, string source = "unknown")
    {
        if (_busyLock.CurrentCount == 0 && !_pendingExcludedIpsReapply)
        {
            _logger.Info($"UI event: excluded IP pending check skipped during busy operation. Source={source}");
            return;
        }

        var shouldBlink = DoesExcludedIpsRequireReconnect(isConnected);
        if (_pendingExcludedIpsReapply == shouldBlink)
        {
            return;
        }

        _logger.Info(
            $"UI event: excluded IP pending state changed. Source={source}, Pending={shouldBlink}, Connected={isConnected}, Desired={SanitizeForLog(_excludedIpsTextBox.Text)}, Applied={SanitizeForLog(_settings.AppliedExcludedIpRanges)}");
        _pendingExcludedIpsReapply = shouldBlink;
        _reconnectBlinkHighlight = false;

        if (shouldBlink)
        {
            _reconnectBlinkTimer.Start();
        }
        else
        {
            _reconnectBlinkTimer.Stop();
        }

        ApplyReconnectButtonStyle(false);
    }

    private void ClearExcludedIpsPendingIndicator(string source)
    {
        ReloadRouteStateFromSettings();
        if (!_pendingExcludedIpsReapply)
        {
            ApplyReconnectButtonStyle(false);
            return;
        }

        _logger.Info($"UI event: excluded IP pending state cleared. Source={source}, Applied={SanitizeForLog(_settings.AppliedExcludedIpRanges)}");
        _pendingExcludedIpsReapply = false;
        _reconnectBlinkHighlight = false;
        _reconnectBlinkTimer.Stop();
        ApplyReconnectButtonStyle(false);
    }

    private void ReloadRouteStateFromSettings()
    {
        var persisted = _settingsService.Load();
        _settings.AppliedExcludedIpRanges = persisted.AppliedExcludedIpRanges;
        _settings.CurrentConnectedServerHostname = persisted.CurrentConnectedServerHostname;
        _settings.CurrentConnectedEndpointIp = persisted.CurrentConnectedEndpointIp;
    }

    private bool DoesExcludedIpsRequireReconnect(bool isConnected)
    {
        return isConnected &&
               !string.Equals(
                   NormalizeExcludedIpRanges(_excludedIpsTextBox.Text),
                   NormalizeExcludedIpRanges(_settings.AppliedExcludedIpRanges),
                   StringComparison.Ordinal);
    }

    private void ToggleReconnectBlink()
    {
        if (!_pendingExcludedIpsReapply || !_reconnectBlinkTimer.Enabled)
        {
            ApplyReconnectButtonStyle(false);
            return;
        }

        _reconnectBlinkHighlight = !_reconnectBlinkHighlight;
        ApplyReconnectButtonStyle(_reconnectBlinkHighlight);
    }

    private void ApplyReconnectButtonStyle(bool highlighted)
    {
        if (_reconnectButton is null)
        {
            return;
        }

        if (_pendingExcludedIpsReapply && highlighted)
        {
            _reconnectButton.BackColor = Color.White;
            _reconnectButton.ForeColor = Color.FromArgb(24, 77, 176);
            _reconnectButton.FlatAppearance.BorderSize = 1;
            _reconnectButton.FlatAppearance.BorderColor = Color.FromArgb(24, 77, 176);
            return;
        }

        _reconnectButton.BackColor = Color.FromArgb(24, 77, 176);
        _reconnectButton.ForeColor = Color.White;
        _reconnectButton.FlatAppearance.BorderSize = 0;
    }

    private static string NormalizeExcludedIpRanges(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return string.Join(
            ",",
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(item => item, StringComparer.Ordinal));
    }

    private void RequestPingRefresh()
    {
        CancelPendingPingRefresh();

        var cts = new CancellationTokenSource();
        _pingRefreshCts = cts;
        _ = RunRequestedPingRefreshAsync(cts);
    }

    private async Task RunRequestedPingRefreshAsync(CancellationTokenSource cts)
    {
        try
        {
            await RefreshPingMeasurementsAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Ping refresh canceled in favor of a newer filtered view.");
        }
        catch (ObjectDisposedException)
        {
            _logger.Info("Ping refresh disposed before completion.");
        }
        finally
        {
            if (ReferenceEquals(_pingRefreshCts, cts))
            {
                _pingRefreshCts = null;
            }

            cts.Dispose();
        }
    }

    private void CancelPendingPingRefresh()
    {
        var cts = Interlocked.Exchange(ref _pingRefreshCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task RefreshPingMeasurementsAsync(
        CancellationToken ct,
        int maximumServers = 10,
        IReadOnlyList<ServerRecord>? requestedServers = null)
    {
        ct.ThrowIfCancellationRequested();
        // Capture this request's targets before waiting for another batch to finish.
        var visibleServers = (requestedServers ?? _filteredServers).ToArray();
        var activeRefreshVersion = Interlocked.Increment(ref _pingRefreshVersion);
        var generation = _catalogService.ClearPingMeasurements();
        foreach (var server in visibleServers)
            server.PingMs = null;
        await InvokeAsync(BindServers);
        await _pingRefreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (activeRefreshVersion != _pingRefreshVersion || generation != _catalogService.PingGeneration)
            {
                _logger.Info("Ping refresh skipped because a newer request is already queued.");
                return;
            }

            var serversToPing = visibleServers
                .OrderBy(server => server.Load)
                .ThenBy(server => server.DistanceKm)
                .ThenBy(server => server.Hostname, StringComparer.OrdinalIgnoreCase)
                .Take(Math.Max(0, maximumServers))
                .ToArray();

            _logger.Info($"Ping refresh started. FilteredCount={visibleServers.Length}, PingCount={serversToPing.Length}, Hosts={string.Join(",", serversToPing.Select(server => server.Hostname))}");
            var pingResults = await MeasurePingBatchAsync(serversToPing, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (activeRefreshVersion != _pingRefreshVersion)
            {
                _logger.Info("Ping refresh ignored stale result.");
                return;
            }

            var successCount = 0;
            if (!_catalogService.UpdatePingMeasurements(
                generation, pingResults.Select(result => (result.Hostname, result.PingMs))))
                return;
            foreach (var result in pingResults)
            {
                if (!result.TimedOut)
                {
                    successCount++;
                }

                var matching = visibleServers.FirstOrDefault(server => string.Equals(server.Hostname, result.Hostname, StringComparison.OrdinalIgnoreCase));
                if (matching is not null)
                {
                    matching.PingMs = result.PingMs;
                }
            }

            await InvokeAsync(BindServers);
            _logger.Info($"Ping refresh completed. SuccessCount={successCount}, Results={string.Join(",", pingResults.Select(result => $"{result.Hostname}@{result.Target}:{(result.TimedOut ? "timeout" : result.PingMs.ToString())}"))}");
        }
        finally
        {
            _pingRefreshLock.Release();
        }
    }

    private void RebindServerGrid()
    {
        var selectedHostname = GetSelectedServer()?.Hostname ?? _settings.LastServerHostname;
        _serverGrid.DataSource = null;
        _serverGrid.DataSource = new BindingSource { DataSource = _filteredServers.ToList() };
        ApplySortGlyph();
        if (!string.IsNullOrWhiteSpace(selectedHostname))
        {
            SelectServerRowByHostname(selectedHostname);
        }
    }

    private void SelectServerRowByHostname(string hostname)
    {
        foreach (DataGridViewRow row in _serverGrid.Rows)
        {
            if (row.DataBoundItem is ServerRecord server &&
                string.Equals(server.Hostname, hostname, StringComparison.OrdinalIgnoreCase))
            {
                row.Selected = true;
                _serverGrid.CurrentCell = row.Cells[0];
                return;
            }
        }
    }

    private void OnServerGridCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0)
        {
            return;
        }

        var column = _serverGrid.Columns[e.ColumnIndex];
        if (!string.Equals(column.DataPropertyName, nameof(ServerRecord.PingMs), StringComparison.Ordinal))
        {
            return;
        }

        if (e.Value is long pingValue && pingValue >= TimedOutPingMs)
        {
            e.Value = string.Empty;
            e.FormattingApplied = true;
        }
    }

    private async Task<PingMeasurement[]> MeasurePingBatchAsync(ServerRecord[] serversToPing, CancellationToken ct)
    {
        using var concurrencyLimiter = new SemaphoreSlim(MaxConcurrentPingMeasurements, MaxConcurrentPingMeasurements);
        var tasks = serversToPing.Select(async server =>
        {
            await concurrencyLimiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await MeasurePingAsync(server, ct).ConfigureAwait(false);
            }
            finally
            {
                concurrencyLimiter.Release();
            }
        }).ToArray();

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<PingMeasurement> MeasurePingAsync(ServerRecord server, CancellationToken ct)
    {
        var attemptedTargets = new List<string>(capacity: 2);

        foreach (var target in GetPingTargets(server))
        {
            attemptedTargets.Add(target);
            var pingMs = await MeasureIcmpLatencyAsync(target, ct).ConfigureAwait(false);
            if (pingMs is not null)
            {
                return new PingMeasurement(server.Hostname, target, pingMs.Value, false);
            }
        }

        return new PingMeasurement(
            server.Hostname,
            string.Join(" -> ", attemptedTargets),
            TimedOutPingMs,
            true);
    }

    private static IEnumerable<string> GetPingTargets(ServerRecord server)
    {
        if (!string.IsNullOrWhiteSpace(server.Station))
        {
            yield return server.Station;
        }

        if (!string.IsNullOrWhiteSpace(server.Hostname) &&
            !string.Equals(server.Hostname, server.Station, StringComparison.OrdinalIgnoreCase))
        {
            yield return server.Hostname;
        }
    }

    private static async Task<long?> MeasureIcmpLatencyAsync(string target, CancellationToken ct)
    {
        var results = new List<long>(capacity: 4);
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                var reply = await ping.SendPingAsync(target, 1400).WaitAsync(ct).ConfigureAwait(false);
                if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
                {
                    results.Add(reply.RoundtripTime);
                }

                if (attempt < 3)
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        return results.Count == 0 ? null : results.Min();
    }

    private sealed record PingMeasurement(string Hostname, string Target, long PingMs, bool TimedOut);

    private void PersistControlStateIfReady(string source)
    {
        if (_loadingState)
        {
            return;
        }

        _logger.Info($"UI event: {source}. ServerType={CurrentServerType}, EndpointMode={CurrentConnectionMode}, Bounds={Bounds}");
        SaveControlState();
    }

    private Button CreateActionButton(string text, Func<Task> action)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            BackColor = Color.FromArgb(24, 77, 176),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Margin = new Padding(0, 0, 8, 0),
            Padding = new Padding(14, 8, 14, 8)
        };

        button.FlatAppearance.BorderSize = 0;
        button.Click += async (_, _) => await action();
        return button;
    }

    private static ComboBox CreateSearchableDropDown()
    {
        return new PrefixSearchComboBox
        {
            Name = "locationComboBox",
            Dock = DockStyle.Top,
            IntegralHeight = false,
            MaxDropDownItems = 12
        };
    }

    private static ComboBox CreateEnumDropDown()
    {
        return new ComboBox
        {
            Dock = DockStyle.Top,
            DropDownStyle = ComboBoxStyle.DropDownList,
            IntegralHeight = false,
            MaxDropDownItems = 12
        };
    }

    private static TableLayoutPanel CreateFieldRow(string text, Control input, Padding margin)
    {
        var panel = new TableLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            ColumnCount = 3,
            Margin = margin
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148f));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 85f));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 15f));

        panel.Controls.Add(new Label
        {
            Text = text,
            Anchor = AnchorStyles.Left,
            AutoSize = true,
            Margin = new Padding(0, 6, 10, 0)
        }, 0, 0);

        input.Margin = new Padding(0);
        panel.Controls.Add(input, 1, 0);
        return panel;
    }

    private static DataGridViewTextBoxColumn CreateTextColumn(string header, string dataPropertyName, int width)
    {
        return new DataGridViewTextBoxColumn
        {
            HeaderText = header,
            DataPropertyName = dataPropertyName,
            Width = width,
            SortMode = DataGridViewColumnSortMode.Programmatic
        };
    }

    private static DataGridViewTextBoxColumn CreateNumberColumn(string header, string dataPropertyName, int width, string? format = null)
    {
        return new DataGridViewTextBoxColumn
        {
            HeaderText = header,
            DataPropertyName = dataPropertyName,
            Width = width,
            DefaultCellStyle = new DataGridViewCellStyle { Format = format },
            SortMode = DataGridViewColumnSortMode.Programmatic
        };
    }

    private void SetBusy(bool busy, string statusText)
    {
        if (InvokeRequired)
        {
            Invoke(new Action(() => SetBusy(busy, statusText)));
            return;
        }

        _refreshButton.Enabled = !busy;
        _connectButton.Enabled = !busy;
        _reconnectButton.Enabled = !busy;
        _disconnectButton.Enabled = !busy;
        _countryComboBox.Enabled = !busy;
        _cityComboBox.Enabled = !busy;
        _serverTypeComboBox.Enabled = !busy;
        _connectionModeComboBox.Enabled = !busy;
        _dnsTextBox.Enabled = !busy;
        _excludedIpsTextBox.Enabled = !busy;
        _alwaysConnectCheckBox.Enabled = !busy;
        _alwaysChooseFastestCheckBox.Enabled = !busy;
        _killSwitchCheckBox.Enabled = !busy;
        _autoStartCheckBox.Enabled = !busy;
        _serverGrid.Enabled = !busy;
        SetStatus(statusText);
    }

    private void SetStatus(string text)
    {
        if (InvokeRequired)
        {
            Invoke(new Action(() => SetStatus(text)));
            return;
        }

        _statusLabel.Text = text;
    }

    private static void SetComboItems(ComboBox comboBox, IReadOnlyList<string> items, string preferredValue)
    {
        comboBox.DataSource = items.ToList();
        if (!string.IsNullOrWhiteSpace(preferredValue))
        {
            var match = items.FirstOrDefault(item => string.Equals(item, preferredValue, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                comboBox.SelectedItem = match;
                return;
            }
        }

        if (comboBox.Items.Count > 0)
        {
            comboBox.SelectedIndex = 0;
        }
    }

    private static string GetCurrentComboValue(ComboBox comboBox)
    {
        return comboBox.SelectedItem as string ?? comboBox.Text.Trim();
    }

    private static void CommitComboTextSelection(ComboBox comboBox)
    {
        if (comboBox.SelectedItem is not null || string.IsNullOrWhiteSpace(comboBox.Text))
        {
            return;
        }

        var match = comboBox.Items
            .Cast<object>()
            .Select(item => item?.ToString())
            .FirstOrDefault(item => string.Equals(item, comboBox.Text, StringComparison.CurrentCultureIgnoreCase));

        if (match is not null)
        {
            comboBox.SelectedItem = match;
        }
    }

    private static void SetEnumChoices<T>(ComboBox comboBox, IReadOnlyList<EnumChoice<T>> items, int minimumDropDownWidth = 0) where T : struct, Enum
    {
        comboBox.DisplayMember = nameof(EnumChoice<T>.Label);
        comboBox.ValueMember = nameof(EnumChoice<T>.Value);
        comboBox.DataSource = items.ToList();
        var widest = items
            .Select(item => TextRenderer.MeasureText(item.Label, comboBox.Font).Width + SystemInformation.VerticalScrollBarWidth + 24)
            .DefaultIfEmpty(comboBox.Width)
            .Max();
        comboBox.DropDownWidth = Math.Max(minimumDropDownWidth, widest);
    }

    private static void SelectEnumValue<T>(ComboBox comboBox, T value) where T : struct, Enum
    {
        foreach (var item in comboBox.Items.Cast<EnumChoice<T>>())
        {
            if (EqualityComparer<T>.Default.Equals(item.Value, value))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        if (comboBox.Items.Count > 0)
        {
            comboBox.SelectedIndex = 0;
        }
    }

    private static T GetSelectedEnumValue<T>(ComboBox comboBox, T fallback) where T : struct, Enum
    {
        return comboBox.SelectedItem is EnumChoice<T> choice ? choice.Value : fallback;
    }

    private static bool IsAdvancedServerType(ServerTypeOption serverType)
    {
        return serverType is ServerTypeOption.Dedicated or ServerTypeOption.Onion or ServerTypeOption.Double;
    }

    private static string GetServerTypeDescription(ServerTypeOption serverType)
    {
        return serverType switch
        {
            ServerTypeOption.Any => "all WireGuard-capable NordVPN groups",
            ServerTypeOption.Standard => "regular NordVPN connectivity",
            ServerTypeOption.P2P => "peer-to-peer optimized servers",
            ServerTypeOption.Dedicated => "Dedicated IP endpoints requiring the add-on",
            ServerTypeOption.Onion => "Onion Over VPN route",
            ServerTypeOption.Double => "Double VPN chained route",
            _ => "all groups"
        };
    }

    private Task InvokeAsync(Action action)
    {
        if (!InvokeRequired)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(new MethodInvoker(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }));
        return tcs.Task;
    }

    private sealed record EnumChoice<T>(T Value, string Label) where T : struct, Enum;
}
