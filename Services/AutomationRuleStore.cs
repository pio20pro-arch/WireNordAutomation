using System.Text.Json;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class AutomationRuleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly object _sync = new();
    private readonly FileLogger _logger;
    private readonly string _filePath;

    public AutomationRuleStore(FileLogger logger, string? appRootPath = null)
    {
        _logger = logger;
        _filePath = Path.Combine(AppDataPaths.ResolveAppRoot(appRootPath), "automation-rules.json");
    }

    public event EventHandler? RulesChanged;

    public IReadOnlyList<AutomationRule> Load()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    SaveCore([]);
                    return [];
                }

                return JsonSerializer.Deserialize<List<AutomationRule>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
            }
            catch (Exception ex)
            {
                _logger.Error($"Automation rules load failed: {ex}");
                return [];
            }
        }
    }

    public AutomationRule Upsert(AutomationRule source)
    {
        var rule = ValidateAndNormalize(source);
        lock (_sync)
        {
            var rules = LoadCore();
            var index = rules.FindIndex(item => string.Equals(item.Id, rule.Id, StringComparison.Ordinal));
            if (index >= 0)
                rules[index] = rule with { TriggerCount = rules[index].TriggerCount, LastTriggered = rules[index].LastTriggered, LastError = rules[index].LastError };
            else
                rules.Insert(0, rule);

            SaveCore(rules);
        }

        RulesChanged?.Invoke(this, EventArgs.Empty);
        return rule;
    }

    public bool SetEnabled(string id, bool enabled)
    {
        var changed = false;
        lock (_sync)
        {
            var rules = LoadCore();
            var index = rules.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (index >= 0 && rules[index].Enabled != enabled)
            {
                rules[index] = rules[index] with { Enabled = enabled };
                SaveCore(rules);
                changed = true;
            }
        }

        if (changed)
            RulesChanged?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    public bool Delete(string id)
    {
        var changed = false;
        lock (_sync)
        {
            var rules = LoadCore();
            changed = rules.RemoveAll(item => string.Equals(item.Id, id, StringComparison.Ordinal)) > 0;
            if (changed)
                SaveCore(rules);
        }

        if (changed)
            RulesChanged?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    public void RecordResult(string id, bool succeeded, string? error)
    {
        lock (_sync)
        {
            var rules = LoadCore();
            var index = rules.FindIndex(item => string.Equals(item.Id, id, StringComparison.Ordinal));
            if (index < 0)
                return;

            rules[index] = succeeded
                ? rules[index] with
                {
                    TriggerCount = rules[index].TriggerCount + 1,
                    LastTriggered = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    LastError = null
                }
                : rules[index] with { LastError = error };
            SaveCore(rules);
        }

        RulesChanged?.Invoke(this, EventArgs.Empty);
    }

    private static AutomationRule ValidateAndNormalize(AutomationRule source)
    {
        var id = string.IsNullOrWhiteSpace(source.Id) ? $"rule-{Guid.NewGuid():N}" : source.Id.Trim();
        var name = source.Name.Trim();
        if (name.Length is < 1 or > 120)
            throw new ArgumentException("Automation rule name must contain 1-120 characters.");

        var type = source.Type.Trim().ToLowerInvariant();
        if (type is not ("process" or "wifi" or "schedule" or "failover" or "killswitch"))
            throw new ArgumentException("Unsupported automation trigger type.");

        var action = source.Action.Trim().ToLowerInvariant();
        if (action is not ("connect" or "disconnect" or "reconnect_fastest" or "terminate_process"))
            throw new ArgumentException("Unsupported automation action.");

        if ((type == "process" || action == "terminate_process") && string.IsNullOrWhiteSpace(source.TargetProcessName))
            throw new ArgumentException("A target process name is required.");
        if (type == "wifi" && string.IsNullOrWhiteSpace(source.TrustedWifiSsids))
            throw new ArgumentException("At least one trusted Wi-Fi SSID is required.");
        if (type == "schedule" && !TimeOnly.TryParse(source.ScheduleTime, out _))
            throw new ArgumentException("A valid schedule time is required.");

        return source with
        {
            Id = id,
            Name = name,
            Description = source.Description.Trim(),
            Type = type,
            Action = action,
            TargetServerId = NullIfWhiteSpace(source.TargetServerId),
            TargetProcessName = NullIfWhiteSpace(source.TargetProcessName),
            TargetWifiSsid = NullIfWhiteSpace(source.TargetWifiSsid),
            TrustedWifiSsids = NullIfWhiteSpace(source.TrustedWifiSsids),
            ScheduleTime = NullIfWhiteSpace(source.ScheduleTime),
            LastError = null
        };
    }

    private List<AutomationRule> LoadCore()
    {
        if (!File.Exists(_filePath))
            return [];
        return JsonSerializer.Deserialize<List<AutomationRule>>(File.ReadAllText(_filePath), JsonOptions) ?? [];
    }

    private void SaveCore(IReadOnlyList<AutomationRule> rules)
    {
        var temporaryPath = _filePath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(rules, JsonOptions));
        File.Move(temporaryPath, _filePath, true);
    }

    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
