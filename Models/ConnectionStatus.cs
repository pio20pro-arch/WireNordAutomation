namespace WireNordAutomation.Models;

public sealed class ConnectionStatus
{
    public bool IsConnected { get; init; }
    public string TunnelName { get; init; } = string.Empty;
    public string CurrentServerHostname { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string ServiceState { get; init; } = string.Empty;
    public string RawStatusOutput { get; init; } = string.Empty;
}
