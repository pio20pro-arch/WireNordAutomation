namespace WireNordAutomation.App;

internal enum HeadlessOperation
{
    None,
    Refresh,
    ConnectBest,
    Disconnect,
    Status,
    DiagnoseNetwork
}

internal sealed class LaunchOptions
{
    public bool SmokeTestMode { get; init; }
    public bool StartHidden { get; init; }
    public string? SmokeTestMarkerPath { get; init; }
    public HeadlessOperation HeadlessOperation { get; init; }
    public string? Token { get; init; }
    public string? Country { get; init; }
    public string? City { get; init; }
    public string? ResultFilePath { get; init; }

    public static LaunchOptions Parse(string[] args)
    {
        return new LaunchOptions
        {
            SmokeTestMode = args.Any(arg => string.Equals(arg, "--smoke-test", StringComparison.OrdinalIgnoreCase)),
            StartHidden = args.Any(arg => string.Equals(arg, "--start-hidden", StringComparison.OrdinalIgnoreCase)),
            SmokeTestMarkerPath = GetValue(args, "--smoke-test-marker="),
            HeadlessOperation = ParseHeadlessOperation(args),
            Token = GetValue(args, "--token="),
            Country = GetValue(args, "--country="),
            City = GetValue(args, "--city="),
            ResultFilePath = GetValue(args, "--result-file=")
        };
    }

    private static HeadlessOperation ParseHeadlessOperation(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--headless-refresh", StringComparison.OrdinalIgnoreCase))
            {
                return HeadlessOperation.Refresh;
            }

            if (string.Equals(arg, "--headless-connect-best", StringComparison.OrdinalIgnoreCase))
            {
                return HeadlessOperation.ConnectBest;
            }

            if (string.Equals(arg, "--headless-disconnect", StringComparison.OrdinalIgnoreCase))
            {
                return HeadlessOperation.Disconnect;
            }

            if (string.Equals(arg, "--headless-status", StringComparison.OrdinalIgnoreCase))
            {
                return HeadlessOperation.Status;
            }

            if (string.Equals(arg, "--headless-diagnose-network", StringComparison.OrdinalIgnoreCase))
            {
                return HeadlessOperation.DiagnoseNetwork;
            }
        }

        return HeadlessOperation.None;
    }

    private static string? GetValue(IEnumerable<string> args, string prefix)
    {
        return args
            .FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            ?.Substring(prefix.Length);
    }
}
