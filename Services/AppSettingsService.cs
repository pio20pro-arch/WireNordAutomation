using System.Text.Json;
using System.Text.Json.Serialization;
using WireNordAutomation.Models;

namespace WireNordAutomation.Services;

public sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    private readonly FileLogger _logger;
    private readonly string _filePath;
    private readonly object _sync = new();

    public AppSettingsService(FileLogger logger, string? appRootPath = null)
    {
        _logger = logger;
        var directory = AppDataPaths.ResolveAppRoot(appRootPath);
        _filePath = Path.Combine(directory, "settings.json");
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    var defaults = new AppSettings();
                    Save(defaults);
                    return defaults;
                }

                var json = File.ReadAllText(_filePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                using var document = JsonDocument.Parse(json);
                var migrated = false;
                if (!document.RootElement.TryGetProperty(nameof(AppSettings.UseReactUi), out _) &&
                    document.RootElement.TryGetProperty("UseNewUi", out var legacyUseReactUi) &&
                    legacyUseReactUi.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    settings.UseReactUi = legacyUseReactUi.GetBoolean();
                    migrated = true;
                }
                if (!document.RootElement.TryGetProperty(nameof(AppSettings.LastConnectedConnectionMode), out _))
                {
                    settings.LastConnectedConnectionMode = settings.PreferredConnectionMode;
                    migrated = true;
                }
                if (migrated)
                {
                    Save(settings);
                }

                return settings;
            }
            catch (Exception ex)
            {
                _logger.Error($"Settings load failed: {ex}");
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_sync)
        {
            try
            {
                var json = JsonSerializer.Serialize(settings, JsonOptions);
                File.WriteAllText(_filePath, json);
            }
            catch (Exception ex)
            {
                _logger.Error($"Settings save failed: {ex}");
            }
        }
    }

    public AppSettings Update(Action<AppSettings> update)
    {
        lock (_sync)
        {
            var settings = Load();
            update(settings);
            Save(settings);
            return settings;
        }
    }

    public void SavePreservingConnectionState(AppSettings settings)
    {
        lock (_sync)
        {
            var persisted = Load();
            settings.CurrentConnectedServerHostname = persisted.CurrentConnectedServerHostname;
            settings.CurrentConnectedEndpointIp = persisted.CurrentConnectedEndpointIp;
            settings.LastConnectedConnectionMode = persisted.LastConnectedConnectionMode;
            settings.AppliedDnsServer = persisted.AppliedDnsServer;
            settings.AppliedExcludedIpRanges = persisted.AppliedExcludedIpRanges;
            Save(settings);
        }
    }
}
