namespace WireNordAutomation.Models;

public sealed record AutomationRule
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string Type { get; init; } = "process";
    public string Condition { get; init; } = string.Empty;
    public string? TargetServerId { get; init; }
    public string? TargetProcessName { get; init; }
    public string? TargetWifiSsid { get; init; }
    public string? TrustedWifiSsids { get; init; }
    public bool TerminateProcessOnTunnelDrop { get; init; }
    public string? ScheduleTime { get; init; }
    public string Action { get; init; } = "connect";
    public string? LastTriggered { get; init; }
    public int TriggerCount { get; init; }
    public string? LastError { get; init; }
}
