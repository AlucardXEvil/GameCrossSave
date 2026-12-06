using Microsoft.AspNetCore.Http.Features;
using GameCrossSave;
using WinFormsApp = System.Windows.Forms.Application;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\GameCrossSave_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\GameCrossSave_ShowWindow_Event";

    [STAThread]
    private static void Main(string[] args)
    {
        var options = ParseArgs(args);

        Mutex? singleInstanceMutex = null;
        EventWaitHandle? showWindowEvent = null;

        if (!options.HasCustomDataDir)
        {
            singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
                    existingEvent.Set();
                }
                catch
                {
                    var existingCfg = new ConfigStore(options).GetConfigSnapshot();
                    if (!options.NoBrowser && !options.Headless)
                    {
                        MainWindow.OpenUrl($"http://127.0.0.1:{existingCfg.Port}/");
                    }
                }
                singleInstanceMutex.Dispose();
                return;
            }

            showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        }

        try
        {
            var configStore = new ConfigStore(options);
            var cfg = configStore.GetConfigSnapshot();
            var sessionWatch = new SessionWatchService();

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Limits.MaxRequestBodySize = 512L * 1024 * 1024; // 512 MB
                kestrel.ListenAnyIP(cfg.Port);
            });

            builder.Services.Configure<FormOptions>(o =>
            {
                o.MultipartBodyLengthLimit = 512L * 1024 * 1024;
            });

            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(configStore);
            builder.Services.AddSingleton(sessionWatch);
            builder.Services.AddSingleton<SnapshotService>();
            builder.Services.AddSingleton<BackupService>();
            builder.Services.AddSingleton<ArchiveService>();
            builder.Services.AddSingleton<CoverService>();
            builder.Services.AddSingleton<DiscoveryService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscoveryService>());
            builder.Services.AddSingleton<SyncService>();

            var app = builder.Build();

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                sessionWatch.TriggerShutdown();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => sessionWatch.TriggerShutdown();

            if (options.Headless)
            {
                ApiEndpoints.Configure(app, null, sessionWatch);
                app.StartAsync().GetAwaiter().GetResult();

                sessionWatch.ShutdownWaitHandle.WaitOne();

                StopHostGracefully(app);
                return;
            }

            if (options.BrowserMode)
            {
                ApiEndpoints.Configure(app, null, sessionWatch);
                app.StartAsync().GetAwaiter().GetResult();

                RunBrowserFallbackLoop(cfg.Port, options.NoBrowser, sessionWatch);
                StopHostGracefully(app);
                return;
            }

            WinFormsApp.EnableVisualStyles();
            WinFormsApp.SetCompatibleTextRenderingDefault(false);

            var fallbackToBrowser = false;
            var mainWindow = new MainWindow(
                cfg.DeviceName,
                cfg.Port,
                onFallbackToBrowser: () => { fallbackToBrowser = true; },
                onExitRequested: () => sessionWatch.TriggerShutdown());

            ApiEndpoints.Configure(app, mainWindow, sessionWatch);
            app.StartAsync().GetAwaiter().GetResult();

            if (showWindowEvent is not null)
            {
                var wakeThread = new Thread(() =>
                {
                    WaitHandle[] handles = [showWindowEvent, sessionWatch.ShutdownWaitHandle];
                    while (true)
                    {
                        var idx = WaitHandle.WaitAny(handles);
                        if (idx == 0)
                        {
                            mainWindow.BringToFrontSafe();
                        }
                        else
                        {
                            break;
                        }
                    }
                })
                {
                    IsBackground = true
                };
                wakeThread.Start();
            }

            WinFormsApp.Run(mainWindow);

            if (fallbackToBrowser)
            {
                RunBrowserFallbackLoop(cfg.Port, options.NoBrowser, sessionWatch);
            }

            StopHostGracefully(app);
        }
        finally
        {
            showWindowEvent?.Dispose();
            singleInstanceMutex?.Dispose();
        }
    }

    private static void RunBrowserFallbackLoop(int port, bool noBrowser, SessionWatchService sessionWatch)
    {
        sessionWatch.EnableAutoExit();
        if (!noBrowser)
        {
            MainWindow.OpenUrl($"http://127.0.0.1:{port}/?autoExit=1");
        }
        sessionWatch.ShutdownWaitHandle.WaitOne();
    }

    private static void StopHostGracefully(WebApplication app)
    {
        try
        {
            app.StopAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch
        {
        }

        try
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    private static RuntimeOptions ParseArgs(string[] args)
    {
        var opts = new RuntimeOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                opts.DataDir = Path.GetFullPath(args[++i]);
                opts.HasCustomDataDir = true;
            }
            else if (arg.Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out var p))
            {
                opts.PortOverride = p;
            }
            else if (arg.Equals("--udp-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out var up))
            {
                opts.UdpPortOverride = up;
            }
            else if (arg.Equals("--no-browser", StringComparison.OrdinalIgnoreCase))
            {
                opts.NoBrowser = true;
            }
            else if (arg.Equals("--headless", StringComparison.OrdinalIgnoreCase))
            {
                opts.Headless = true;
            }
            else if (arg.Equals("--browser", StringComparison.OrdinalIgnoreCase))
            {
                opts.BrowserMode = true;
            }
            else if (arg.Equals("--version-override", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                opts.VersionOverride = args[++i].Trim();
            }
        }
        return opts;
    }
}
