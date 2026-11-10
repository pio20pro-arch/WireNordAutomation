namespace WireNordAutomation.Models;

public sealed class AppSettings
{
    public string LastSortColumn { get; set; } = nameof(ServerRecord.Load);
    public bool LastSortAscending { get; set; } = true;
    public string LastCountry { get; set; } = string.Empty;
    public string LastCity { get; set; } = string.Empty;
    public ServerTypeOption SelectedServerType { get; set; } = ServerTypeOption.Any;
    public ConnectionMode PreferredConnectionMode { get; set; } = ConnectionMode.ForceIp;
    public ConnectionMode SelectedConnectionMode
    {
        get => PreferredConnectionMode;
        set => PreferredConnectionMode = value;
    }

    public string DnsServer { get; set; } = "49.12.222.213";
    public string AppliedDnsServer { get; set; } = string.Empty;
    public string ExcludedIpRanges { get; set; } = string.Empty;
    public string AppliedExcludedIpRanges { get; set; } = string.Empty;
    public bool KillSwitchEnabled { get; set; }
    public bool AlwaysConnectEnabled { get; set; }
    public bool AlwaysChooseFastestServer { get; set; }
    public bool AutoStartEnabled { get; set; }
    public bool ReactStartMinimized { get; set; } = true;
    public bool ConnectVpnOnWindowsStart { get; set; }
    public string ReactThemeMode { get; set; } = "dark";
    public string WireGuardExePath { get; set; } = @"C:\Program Files\WireGuard\wireguard.exe";
    public ServerTypeOption LastConnectedServerType { get; set; } = ServerTypeOption.Any;
    public ConnectionMode LastConnectedConnectionMode { get; set; } = ConnectionMode.ForceIp;
    public string LastServerHostname { get; set; } = string.Empty;
    public string CurrentConnectedServerHostname { get; set; } = string.Empty;
    public string CurrentConnectedEndpointIp { get; set; } = string.Empty;
    public bool RefreshOnWindowShow { get; set; } = true;
    public int WindowLeft { get; set; } = -1;
    public int WindowTop { get; set; } = -1;
    public int WindowWidth { get; set; } = 1220;
    public int WindowHeight { get; set; } = 760;
    public bool UseReactUi { get; set; }
}
