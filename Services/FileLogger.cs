using System.Text;

namespace WireNordAutomation.Services;

public sealed class FileLogger
{
    private readonly object _sync = new();
    private readonly string _directoryPath;
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);

    public FileLogger(string? appRootPath = null)
    {
        _directoryPath = Path.Combine(AppDataPaths.ResolveAppRoot(appRootPath), "logs");

        Directory.CreateDirectory(_directoryPath);
    }

    public void SetSecrets(params string?[] values)
    {
        lock (_sync)
        {
            _secrets.Clear();
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _secrets.Add(value);
                }
            }
        }
    }

    public void Info(string message) => Write("INFO", message);

    public void Error(string message) => Write("ERROR", message);

    public IReadOnlyList<string> ReadRecentLines(int maximumLineCount = 1_500)
    {
        if (maximumLineCount <= 0)
        {
            return [];
        }

        lock (_sync)
        {
            var path = Directory
                .EnumerateFiles(_directoryPath, "*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (path is null)
            {
                return [];
            }

            var lines = new Queue<string>(maximumLineCount);
            foreach (var line in File.ReadLines(path, Encoding.UTF8))
            {
                if (lines.Count == maximumLineCount)
                {
                    lines.Dequeue();
                }

                lines.Enqueue(line);
            }

            return lines.ToArray();
        }
    }

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {MaskSecrets(message)}{Environment.NewLine}";
        var path = Path.Combine(_directoryPath, $"{DateTime.Now:yyyyMMdd}.log");

        lock (_sync)
        {
            File.AppendAllText(path, line, Encoding.UTF8);
        }
    }

    private string MaskSecrets(string message)
    {
        var masked = message;

        lock (_sync)
        {
            foreach (var secret in _secrets)
            {
                masked = masked.Replace(secret, "***", StringComparison.Ordinal);
            }
        }

        return masked;
    }
}
