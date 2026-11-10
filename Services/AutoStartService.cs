using System.Windows.Forms;

namespace WireNordAutomation.Services;

public sealed class AutoStartService
{
    private const string TaskName = "WireNordAutomation";

    private readonly IProcessRunner _processRunner;
    private readonly FileLogger _logger;

    public AutoStartService(IProcessRunner processRunner, FileLogger logger)
    {
        _processRunner = processRunner;
        _logger = logger;
    }

    public async Task SetEnabledAsync(bool enabled, CancellationToken ct, bool startHidden = true)
    {
        if (enabled)
        {
            await EnableAsync(startHidden, ct).ConfigureAwait(false);
        }
        else
        {
            await DisableAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<bool> IsEnabledAsync(CancellationToken ct)
    {
        var result = await _processRunner.RunAsync("schtasks.exe", $"/Query /TN \"{TaskName}\"", ct).ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    private async Task EnableAsync(bool startHidden, CancellationToken ct)
    {
        var executablePath = Application.ExecutablePath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            throw new FileNotFoundException("Unable to resolve the application executable path for autostart.", executablePath);
        }

        var currentUser = Environment.UserName;
        var taskCommand = startHidden
            ? $"\\\"{executablePath}\\\" --start-hidden"
            : $"\\\"{executablePath}\\\"";
        var result = await _processRunner
            .RunAsync(
                "schtasks.exe",
                $"/Create /F /TN \"{TaskName}\" /SC ONLOGON /RL HIGHEST /RU \"{currentUser}\" /TR \"{taskCommand}\"",
                ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Unable to enable autostart: {result.StandardError}{result.StandardOutput}");
        }

        _logger.Info($"Autostart enabled for {executablePath}. StartHidden={startHidden}.");
    }

    private async Task DisableAsync(CancellationToken ct)
    {
        var result = await _processRunner
            .RunAsync("schtasks.exe", $"/Delete /F /TN \"{TaskName}\"", ct)
            .ConfigureAwait(false);

        if (result.ExitCode != 0 &&
            !result.StandardOutput.Contains("cannot find the file specified", StringComparison.OrdinalIgnoreCase) &&
            !result.StandardError.Contains("cannot find the file specified", StringComparison.OrdinalIgnoreCase) &&
            !result.StandardOutput.Contains("The system cannot find the file specified", StringComparison.OrdinalIgnoreCase) &&
            !result.StandardError.Contains("The system cannot find the file specified", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unable to disable autostart: {result.StandardError}{result.StandardOutput}");
        }

        _logger.Info("Autostart disabled.");
    }
}
