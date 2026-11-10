using System.Diagnostics;
using System.Text.RegularExpressions;

namespace WireNordAutomation.Services;

internal static partial class WifiSsidReader
{
    public static async Task<string?> GetConnectedSsidAsync(CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("netsh.exe", "wlan show interfaces")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        if (process.ExitCode != 0)
            return null;

        var output = await outputTask.ConfigureAwait(false);
        var match = SsidPattern().Match(output);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"(?im)^\s*SSID\s*:\s*(?!.*BSSID)(.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex SsidPattern();
}
