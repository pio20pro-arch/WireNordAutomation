using System.Text;

namespace WireNordAutomation.Services;

public sealed class WireGuardConfigStorageService
{
    private readonly FileLogger _logger;
    private readonly string _configDirectory;

    public WireGuardConfigStorageService(FileLogger logger, string? overrideConfigDirectory = null)
    {
        _logger = logger;
        _configDirectory = AppDataPaths.ResolveWireGuardConfigRoot(overrideConfigDirectory);
    }

    public string ConfigPath => Path.Combine(_configDirectory, $"{WireGuardConfigWriter.TunnelName}.conf");

    public string WriteConfig(string content)
    {
        File.WriteAllText(ConfigPath, content, new UTF8Encoding(false));
        _logger.Info($"WireGuard config written to {ConfigPath}.");
        return ConfigPath;
    }
}
