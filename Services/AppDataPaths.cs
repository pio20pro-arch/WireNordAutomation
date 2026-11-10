namespace WireNordAutomation.Services;

internal static class AppDataPaths
{
    public static string ResolveAppRoot(string? overrideRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            Directory.CreateDirectory(overrideRoot);
            return overrideRoot;
        }

        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WireNordAutomation");
        Directory.CreateDirectory(path);
        return path;
    }

    public static string ResolveWireGuardConfigRoot(string? overrideRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            Directory.CreateDirectory(overrideRoot);
            return overrideRoot;
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var path = Path.Combine(programFiles, "WireGuard", "Data", "Configurations");
        Directory.CreateDirectory(path);
        return path;
    }

    public static string ResolveServerCachePath(string? overrideRoot = null)
    {
        return Path.Combine(ResolveAppRoot(overrideRoot), "servers-cache.json");
    }
}
