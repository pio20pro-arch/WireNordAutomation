using WireNordAutomation.App;
using WireNordAutomation.Native;
using WireNordAutomation.Services;

namespace WireNordAutomation;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\WireNordAutomation-1fbb1e99-b7e9-48ef-a6a0-f97863d13462";

    [STAThread]
    private static void Main(string[] args)
    {
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var ownsSingleInstance);

        ApplicationConfiguration.Initialize();
        AppIdentity.ConfigureProcessIdentity();
        var options = LaunchOptions.Parse(args);

        var logger = new FileLogger();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, eventArgs) =>
            logger.Error($"Unhandled UI exception: {eventArgs.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            logger.Error($"Unhandled process exception. IsTerminating={eventArgs.IsTerminating}. Error={eventArgs.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, eventArgs) =>
        {
            logger.Error($"Unobserved task exception: {eventArgs.Exception}");
            eventArgs.SetObserved();
        };
        if (!ownsSingleInstance)
        {
            logger.Info($"UI event: second application instance blocked. Args={string.Join(" ", args.Select(MaskArgumentForLog))}");
            if (options.HeadlessOperation == HeadlessOperation.None && !options.StartHidden)
            {
                MessageBox.Show(
                    "WireNordAutomation is already running. Use the tray icon to open it.",
                    "WireNordAutomation",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            Environment.ExitCode = 2;
            return;
        }

        var settingsService = new AppSettingsService(logger);
        var secureStore = new SecureStore(logger);
        var settings = settingsService.Load();
        var startHidden = options.StartHidden ||
                          (settings.UseReactUi && settings.ReactStartMinimized);
        var storedSecret = secureStore.Load();
        logger.SetSecrets(storedSecret?.AccessToken);
        logger.Info($"UI event: application start. Args={string.Join(" ", args.Select(MaskArgumentForLog))}");

        using var apiClient = new NordVpnApiClient(logger);
        var catalogService = new ServerCatalogService(apiClient, logger);
        var configWriter = new WireGuardConfigWriter(logger);
        var processRunner = new ProcessRunner(logger);
        var configStorage = new WireGuardConfigStorageService(logger);
        var autoStartService = new AutoStartService(processRunner, logger);
        var firewallKillSwitchService = new FirewallKillSwitchService(processRunner, logger);
        var excludedRouteService = new ExcludedRouteService(processRunner, logger);
        var networkDiagnosticsService = new NetworkDiagnosticsService(processRunner, logger);
        var tunnelDiagnosticsService = options.HeadlessOperation == HeadlessOperation.DiagnoseNetwork
            ? networkDiagnosticsService
            : null;
        var tunnelManager = new TunnelManager(
            apiClient,
            catalogService,
            secureStore,
            settingsService,
            configWriter,
            configStorage,
            firewallKillSwitchService,
            tunnelDiagnosticsService,
            excludedRouteService,
            processRunner,
            logger,
            settings.WireGuardExePath);
        using var alwaysConnectMonitor = new AlwaysConnectMonitor(tunnelManager, secureStore, settingsService, logger);
        var automationRuleStore = new AutomationRuleStore(logger);
        using var automationEngine = new AutomationEngine(
            automationRuleStore,
            tunnelManager,
            secureStore,
            catalogService,
            settingsService,
            logger);

        if (options.HeadlessOperation != HeadlessOperation.None)
        {
            logger.Info($"UI event: headless operation start. Operation={options.HeadlessOperation}");
            var runner = new HeadlessCommandRunner(options, secureStore, settingsService, catalogService, tunnelManager, networkDiagnosticsService, logger);
            Environment.ExitCode = runner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            logger.Info($"UI event: headless operation exit. Operation={options.HeadlessOperation}, ExitCode={Environment.ExitCode}");
            return;
        }

        ReconcileAutoStart(settings, settingsService, autoStartService, logger);

        using var appContext = new WireNordApplicationContext(
            settings,
            settingsService,
            secureStore,
            catalogService,
            tunnelManager,
            autoStartService,
            alwaysConnectMonitor,
            automationEngine,
            logger,
            startHidden,
            options.SmokeTestMode,
            options.SmokeTestMarkerPath);

        Application.Run(appContext);
        logger.Info("UI event: application exit.");
    }

    private static void ReconcileAutoStart(
        Models.AppSettings settings,
        AppSettingsService settingsService,
        AutoStartService autoStartService,
        FileLogger logger)
    {
        try
        {
            if (settings.AutoStartEnabled)
            {
                // Refresh the task as the executable path or startup visibility may have changed.
                autoStartService
                    .SetEnabledAsync(true, CancellationToken.None, settings.ReactStartMinimized)
                    .GetAwaiter()
                    .GetResult();
            }
            else if (autoStartService
                         .IsEnabledAsync(CancellationToken.None)
                         .GetAwaiter()
                         .GetResult())
            {
                autoStartService
                    .SetEnabledAsync(false, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }

            var isActuallyEnabled = autoStartService
                .IsEnabledAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            if (settings.AutoStartEnabled != isActuallyEnabled)
            {
                settings.AutoStartEnabled = isActuallyEnabled;
                settingsService.SavePreservingConnectionState(settings);
            }

            logger.Info($"Autostart reconciled. Enabled={isActuallyEnabled}.");
        }
        catch (Exception ex)
        {
            settings.AutoStartEnabled = false;
            settingsService.SavePreservingConnectionState(settings);
            logger.Error($"Unable to reconcile application autostart: {ex}");
        }
    }

    private static string MaskArgumentForLog(string argument)
    {
        if (argument.Contains("token", StringComparison.OrdinalIgnoreCase))
        {
            return "***";
        }

        return argument;
    }
}
