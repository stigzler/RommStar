using Microsoft.Extensions.DependencyInjection;
using RommStar.Core.Extensions;
using RommStar.Core.Helpers;
using RommStar.Core.Launchbox;
using RommStar.Core.Mappers;
using RommStar.Core.Models;
using RommStar.Core.Primitives;
using RommStar.Core.Services;
using RommStar.Core.Sync;
using RommStar.Core.UI.ViewModels.Pages;
using RommStar.Core.UI.ViewModels.UserControls;
using RommStar.Core.UI.ViewModels.Windows;
using RommStar.Core.UI.Views.UserControls;
using RommStar.Core.UI.Views.Windows;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;

namespace RommStar.Core
{
    /// <summary>
    /// Note: Messy atm with INkore stuff it's a pain and poor support, so stuff kept in as ongoign fight!
    /// </summary>
    internal class PluginHost
    {
        private static readonly object _padlock = new object();
        private static PluginHost? _instance;
        private readonly LaunchboxStateService _launchboxStateService;
        private readonly LaunchboxDataService _launchboxDataService;
        private readonly LoggingService _loggingService;
        private readonly RomBatchService _romBatchService;
        private readonly IServiceProvider _serviceProvider;
        private readonly SettingsService _settingsService;
        private readonly NotificationService _notificationsService;

        internal static PluginHost Instance {
            get {
                lock (_padlock)
                {
                    if (_instance == null)
                    {
                        _instance = new PluginHost();
                    }
                    return _instance;
                }
            }
        }

        private void SetupGlobalExceptionHooks()
        {
            // 1. Catch unhandled exceptions on standard background threads / Task Parallel Library (TPL)
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                if (args.ExceptionObject is Exception ex)
                {
                    _loggingService?.LogUnhandledException("AppDomain.UnhandledException", ex);
                }
            };

            // 2. Catch unhandled exceptions on the WPF UI Thread (Windows, Dialogs, UserControls)
            Application.Current.DispatcherUnhandledException += (sender, args) =>
            {
                _loggingService?.LogUnhandledException("Application.DispatcherUnhandledException", args.Exception);
            };

            // 3. Catch unhandled exceptions on async Tasks that forgot to await their .Result or .Exception
            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                _loggingService?.LogUnhandledException("TaskScheduler.UnobservedTaskException", args.Exception);
                args.SetObserved();
            };
        }

        internal bool LbPlatformHasRomMPlatformMapped(string lbPlatform)
        {
            return _settingsService.Settings.PlatformSyncSettings.Any(pss => pss.LaunchboxPlatformName == lbPlatform);
        }

        internal bool BigBoxSetToShowPopup()
        {
            return _settingsService.Settings.BigBoxShowInstalledPopup;
        }

        private PluginHost()
        {
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

            SetupGlobalExceptionHooks();

            var services = new ServiceCollection();
            ConfigureServices(services);

            _serviceProvider = services.BuildServiceProvider();

            _loggingService = _serviceProvider.GetRequiredService<LoggingService>();
            _settingsService = _serviceProvider.GetRequiredService<SettingsService>();
            _launchboxStateService = _serviceProvider.GetRequiredService<LaunchboxStateService>();
            _launchboxDataService = _serviceProvider.GetService<LaunchboxDataService>();
            _romBatchService = _serviceProvider.GetRequiredService<RomBatchService>();
            _notificationsService = _serviceProvider.GetRequiredService<NotificationService>();

            StartLog();
        }


        private void StartLog()
        {
            var settings = _settingsService.Settings;
            _loggingService.LogClear();
            _loggingService.HeadLog();
            _loggingService.Log($"RomMStar Version:  {typeof(PluginHost).Assembly.GetName().Version.ToString()}");
            _loggingService.Log($"Launchbox Version: {Assembly.GetEntryAssembly()?.GetName().Version.ToString()}");
            _loggingService.Log("RomMStar initialized and services configured.");
            _loggingService.Log($"Is in BigBox: [{PluginHelper.StateManager.IsBigBox}]");
            _loggingService.Log("Relevant Settings at start up:");
            _loggingService.Log($"LogLevel: [{settings.LoggingLevel.ToString()}]");
            _loggingService.Log($"Redact  : [{settings.LoggingRedact}]");
            _loggingService.Log($"Media Downloads on Sync: {String.Join(",", settings.SyncMediaProfile.EnabledTypes)}");
            _loggingService.Log($"Hide success entries in sync log: {settings.HideSuccessEntries}");
            _loggingService.Log($"Global Sync Settings: {settings.GlobalExtendedSyncSettings.ToCsv()}");
            _loggingService.Log($"Youtube Stub: [{settings.YouTubeStub}]");
            _loggingService.Log($"Rating Standard: {settings.RatingStandard}");
            _loggingService.Log("");
            _loggingService.Log($"Rom Download Queue size at startup: {settings.RomDownloadQueue.Count}");

            if (settings.LoggingLevel > LoggingLevel.Normal)
            {
                if (settings.RomDownloadQueue.Count > 0) _loggingService.Log($"Rom Queue:");
                foreach (var queueItem in settings.RomDownloadQueue)
                {
                    _loggingService.Log($"  {queueItem.ToCsv()}");
                }

                _loggingService.Log("");
                _loggingService.Log($"RomM Servers:");
                foreach (RommServer server in settings.RommServers)
                {
                    _loggingService.Log($"  [{server.ServerName}]: ID: [{server.Id}], Page limit: {server.PageLimit}, URL: {server.BaseUrl.RedactSensitiveInfo(settings.LoggingRedact)}");
                }

                _loggingService.Log("");
                _loggingService.Log($"Platform Sync Settings:");
                foreach (PlatformSyncSettings syncSettings in settings.PlatformSyncSettings)
                {
                    _loggingService.Log($"  [{syncSettings.LaunchboxPlatformName}] (Matched RomM Server: {syncSettings.RommServerId})");
                    _loggingService.Log($"  Sync Settings: {syncSettings.ExtendedSyncSettings.ToCsv()}");
                    _loggingService.Log($"  Above set to be applied: {syncSettings.ExtendedSyncSettings.ApplySettings}");
                    _loggingService.Log("    Assigned RomM Platforms:");
                    foreach (var rommPlatform in syncSettings.RommServerPlatforms)
                    {
                        _loggingService.Log($"      {rommPlatform.RommName} (slug = [{rommPlatform.Slug}])");
                    }
                    _loggingService.Log("");
                }

                _loggingService.Log($"Launchbox Platforms: [{String.Join("], [", PluginHelper.DataManager.GetAllPlatforms().Select(p => p.Name).ToList())}]");
                foreach (var platform in PluginHelper.DataManager.GetAllPlatforms())
                {
                    _loggingService.Log($"  {platform.ToCsv()}");
                }

                _loggingService.Log("");

                _loggingService.Log($"Launchbox Emulators: [{String.Join("] [", PluginHelper.DataManager.GetAllEmulators().ToList())}]");
                foreach (var emulator in PluginHelper.DataManager.GetAllEmulators())
                {
                    _loggingService.Log($"  {emulator.ToCsv()}");
                }

            }

            _loggingService.Log($"END of Startup Report.");
            _loggingService.Log("");
        }

        internal async void LaunchboxEventReceived(string eventType)
        {
            if (eventType != SystemEventTypes.SelectionChanged) _loggingService.Log($"Launchbox event received: {eventType}", LoggingLevel.Verbose);

            switch (eventType)
            {
                case SystemEventTypes.PluginInitialized:
                    break;
                case SystemEventTypes.LaunchBoxStartupCompleted:
                    _romBatchService.StartService();
                    break;
                case SystemEventTypes.GameStarting:
                    break;
                case SystemEventTypes.BigBoxStartupCompleted:
                    BigBoxGlobalOverlayHelper.InitializeGlobalOverlay();
                    if (_settingsService.Settings.BigBoxInstallBadges) BigBoxRommStarIconsInjector.PatchThemeXaml(_launchboxDataService.BigBoxSettings.Theme);
                    _romBatchService.StartService();
                    break;
                case SystemEventTypes.BigBoxShutdownBeginning:
                    _romBatchService.StopService();
                    _launchboxStateService.DoShutdownOperations();
                    break;
                case SystemEventTypes.LaunchBoxShutdownBeginning:
                    _romBatchService.StopService();
                    _launchboxStateService.DoShutdownOperations();
                    break;
                case SystemEventTypes.SelectionChanged:
                    await _launchboxStateService.OnGameSelectionChanged();
                    break;

            }
        }

        internal async void LaunchboxMenuItemSelected(LaunchboxMenuItem menuItem)
        {
            switch (menuItem)
            {
                case LaunchboxMenuItem.SyncPlatform:
                    _loggingService.Log("Sync Platform menu item selected.", LoggingLevel.Verbose);
                    break;

                case LaunchboxMenuItem.ToolsMenuRommStar:
                    _loggingService.Log("Tools>RommStar selected.", LoggingLevel.Verbose);
                    await LaunchAdminWindow();
                    break;
            }
        }

        internal async Task OnGameLaunchingEvent(GameLaunchingEvent gameLaunchingEvent, IGame? game = null,
                                        IAdditionalApplication? app = null, IEmulator? emulator = null)
        {
            switch (gameLaunchingEvent)
            {
                case GameLaunchingEvent.BeforeLaunch:

                    if (game?.Status != "Installing" && game?.Status != "Uninstalling")
                    {
                        await _launchboxStateService.OnBeforeLaunch(game, emulator, app);
                    }
                    else if (game?.Status == "Installing" && PluginHelper.StateManager.IsBigBox && _settingsService.Settings.BigBoxShowInstalledPopup)
                    {
                        //BigBoxPopupHelper.ShowPopupMessage("Please wait for the game to finish installing...");
                        BigBoxGlobalOverlayHelper.ShowMessage("Please wait for the game to finish installing...");
                    }
                    break;

                case GameLaunchingEvent.AfterLaunch:
                    await _launchboxStateService.OnAfterLaunch(game, app, emulator);

                    break;

                case GameLaunchingEvent.AfterExit:

                    // Only restore emulators if 
                    //if (game.Installed != true && (game.Status != "Installing" || game.Status != "Not Installed"))
                    //{
                    //    _launchboxStateService.RestoreGameLaunchEmulatorExe();
                    //}
                    break;
            }

        }

        internal async Task<string> SyncPlatform(string platformName)
        {
            return await _launchboxStateService.SyncPlatform(platformName);
        }



        private static void ConfigureServices(IServiceCollection services)
        {
            // Services
            services.AddSingleton<LoggingService>();
            services.AddSingleton<SettingsService>();
            services.AddSingleton<RommService>();
            services.AddSingleton<CryptoService>();
            services.AddSingleton<NotificationService>();
            services.AddSingleton<LaunchboxDataService>();
            services.AddSingleton<LaunchboxStateService>();
            services.AddSingleton<RomBatchService>();

            // Mappers
            services.AddSingleton<RomMapper>();
            services.AddSingleton<LaunchboxLocalDatabaseMapper>();


            // Register initial RommServerConfig & SyncManager
            services.AddSingleton<RommStar.Core.Models.RommServer>(sp => new RommStar.Core.Models.RommServer
            {
                BaseUrl = "http://localhost:8080", // placeholder defaults
                ApiToken = "",
                ServerName = "Default Romm Server"
            });
            services.AddSingleton<SyncManager>();

            // Register ViewModels as singletons
            services.AddSingleton<MainWindowVM>();
            services.AddSingleton<SettingsPageVM>();
            services.AddSingleton<HomePageVM>();
            services.AddSingleton<JobsPageVM>();
            services.AddSingleton<ServersPageVM>();
            services.AddSingleton<PlatformsPageVM>();
            services.AddSingleton<RomQueuePageVM>();
            services.AddSingleton<AddNewPlatformUcVM>();


            // Register Views as singletons
            // MainWindowView requires all three ViewModels, so use a factory
            services.AddSingleton<MainWindowView>(sp =>
                new MainWindowView(
                    sp.GetRequiredService<MainWindowVM>(),
                    sp.GetRequiredService<HomePageVM>(),
                    sp.GetRequiredService<SettingsPageVM>(),
                    sp.GetRequiredService<JobsPageVM>(),
                    sp.GetRequiredService<ServersPageVM>(),
                    sp.GetRequiredService<PlatformsPageVM>(),
                    sp.GetRequiredService<RomQueuePageVM>()
                )
            );

            services.AddTransient<AddNewPlatformUcView>(sp =>
                new AddNewPlatformUcView(
                    sp.GetRequiredService<AddNewPlatformUcVM>()
                ));



        }

        /// <summary>
        /// The extracted method for assembly resolution, completely independent of plugin instantiation
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="args"></param>
        /// <returns></returns>
        private static Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
        {
            string assemblyName = new AssemblyName(args.Name).Name ?? string.Empty;

            // Strict filter: only handle the specific iNKORE assemblies
            if (assemblyName != "iNKORE.UI.WPF" &&
                assemblyName != "iNKORE.UI.WPF.Modern" &&
                assemblyName != "iNKORE.UI.WPF.Modern.Controls")
            {
                return null;
            }

            // Look directly inside your custom subfolder for the renamed file
            string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
            string targetPath = Path.Combine(pluginDir, assemblyName + ".dll.dep");

            if (File.Exists(targetPath))
            {
                return Assembly.LoadFrom(targetPath);
            }

            return null;
        }

        internal async Task LaunchAdminWindow()
        {
            var adminWindow = _serviceProvider.GetRequiredService<MainWindowView>();

            if (adminWindow.IsVisible)
            {
                if (adminWindow.WindowState == WindowState.Minimized)
                    adminWindow.WindowState = WindowState.Normal;
                adminWindow.Activate();
            }
            else
                adminWindow.Show();
        }

        internal async void ProcessUninstallRequest(IGame game)
        {
            if (game.Status == "Installing" || game.Installed == false) return;
            _ = _launchboxStateService.UninstallGame(game);
        }

        internal async void ProcessInstallUninstallRequest(IGame[] games, bool install)
        {
            if (install)
            {
                foreach (IGame game in games)
                {
                    // Check if game is already installing. If so - do not do install again
                    if (game.Status == "Installing" || game.Installed == true) continue;

                    game.Status = "Installing";
                    await LaunchboxViewsHelper.UpdatePlayButtonUi(game);

                    _ = _launchboxStateService.InstallGameOnDemandAsync(game);
                }
            }
            else // Uninstall
            {
                foreach (IGame game in games)
                {
                    // Check if game is already installing. If so - do not do install again
                    if (game.Status == "Installing" || game.Installed == false) continue;
                    _ = _launchboxStateService.UninstallGame(game);
                }
            }
        }
    }
}
