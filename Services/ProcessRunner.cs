using System.Diagnostics;
using System.Text;

namespace WireNordAutomation.Services;

public sealed class ProcessRunner : IProcessRunner
{
    private readonly FileLogger _logger;

    public ProcessRunner(FileLogger logger)
    {
        _logger = logger;
    }

    public async Task<ProcessResult> RunAsync(string fileName, string arguments, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        _logger.Info($"Process start: {fileName} {arguments}");

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var result = new ProcessResult(process.ExitCode, stdout, stderr);

        if (result.ExitCode == 0)
        {
            _logger.Info($"Process succeeded: {fileName} {arguments}");
        }
        else if (IsBenignNetshNoMatch(fileName, stdout, stderr))
        {
            _logger.Info($"Process completed with no matching firewall rule: {fileName} {arguments}");
        }
        else
        {
            _logger.Error($"Process failed ({result.ExitCode}): {fileName} {arguments} | {stderr} {stdout}");
        }

        return result;
    }

    private static bool IsBenignNetshNoMatch(string fileName, string stdout, string stderr)
    {
        if (!string.Equals(Path.GetFileName(fileName), "netsh.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fileName, "netsh.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return stdout.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase) ||
               stderr.Contains("No rules match the specified criteria", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
