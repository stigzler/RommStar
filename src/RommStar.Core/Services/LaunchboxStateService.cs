using iNKORE.UI.WPF.Helpers;
using iNKORE.UI.WPF.Modern.Controls;
using RommStar.Core.Dtos.Romm;
using RommStar.Core.Extensions;
using RommStar.Core.Helpers;
using RommStar.Core.Models;
using RommStar.Core.Sync;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Unbroken.LaunchBox.Plugins;
using Unbroken.LaunchBox.Plugins.Data;
using Unbroken.LaunchBox.Plugins.RetroAchievements;

namespace RommStar.Core.Services
{
    /// <summary>
    /// Covers things like game launching/selection and LB/BB Views tasks
    /// </summary>
    public class LaunchboxStateService
    {
        private readonly LaunchboxDataService _launchboxDataService;
        private readonly LoggingService _loggingService;
        private readonly NotificationService _notificationService;
        private readonly RommService _rommService;
        private readonly SettingsService _settingsService;
        private readonly SyncManager _syncManager;
        EmulatorSnapshot _gameLaunchEmulatorState;
        private CancellationTokenSource _onDemandCts = new CancellationTokenSource();

        IEmulator _proxyGameLaunchEmulator;

        public LaunchboxStateService(LaunchboxDataService launchboxDataService, SettingsService settingsService, RommService rommService,
                            NotificationService notificationService, SyncManager syncManager, LoggingService loggingService)
        {
            _launchboxDataService = launchboxDataService;
            _settingsService = settingsService;
            _rommService = rommService;
            _notificationService = notificationService;
            _syncManager = syncManager;
            _loggingService = loggingService;
        }
        public async Task InstallGameOnDemandAsync(IGame game)
        {
            _loggingService.Log($"Starting InstallGameOnDemand process for game: {game.Title} ({game.Platform})");

            // Declare this outside the try block so the catch block can see it for cleanup
            string targetZipPath = string.Empty;

            try
            {
                var rommIdField = game.GetAllCustomFields().FirstOrDefault(f => f.Name == "Romm_RomIds");
                if (rommIdField == null || string.IsNullOrWhiteSpace(rommIdField.Value))
                {
                    _loggingService.Log($"ERROR: [VIP Install] No romm_RomIds found for {game.Title}. Aborting.");
                    return;
                }

                // _loggingService.Log($"", Primitives.LoggingLevel.Verbose);


                List<int> rommIdsToDownload = rommIdField.Value
                    .Split(',')
                    .Select(s => int.TryParse(s.Trim(), out int id) ? id : 0)
                    .Where(id => id > 0)
                    .ToList();


                if (rommIdsToDownload.Count == 0)
                {
                    _loggingService.Log($"[WARNING] No RommIds recorded against the Game. Aborting Install.");
                    return;
                }
                else
                {
                    _loggingService.Log($"Game RommIds retrieved: {String.Join(",", rommIdsToDownload)}", Primitives.LoggingLevel.Verbose);
                }

                var queue = _settingsService.Settings.RomDownloadQueue;
                var existingQueuedItem = queue.FirstOrDefault(q => q.LaunchboxId == game.Id);
                if (existingQueuedItem != null)
                {
                    _loggingService.Log($"This Game already in RomMStar download queue. Removing it from the queue to download it on-demand.",
                        Primitives.LoggingLevel.Verbose);
                    queue.Remove(existingQueuedItem);
                    _settingsService.Save();
                }

                var serverId = _settingsService.Settings.PlatformSyncSettings.First(pss =>
                                    pss.LaunchboxPlatformName == game.Platform).RommServerId;

                var activeServer = _settingsService.Settings.RommServers.FirstOrDefault(s => s.Id == serverId);
                if (activeServer == null)
                {
                    _loggingService.Log($"[WARNING] Either the RomM Server ID could not be discerned or a Server of this ID could not be found in the Server list." +
                        $" Aborting Install.");
                    return;
                }

                var platExtSyncSetts = _settingsService.Settings.PlatformSyncSettings.FirstOrDefault(pss =>
                        pss.LaunchboxPlatformName == game.Platform)?.ExtendedSyncSettings;

                string rawPath = (platExtSyncSetts != null && platExtSyncSetts.ApplySettings) ?
                    platExtSyncSetts.TempDownloadsPath :
                    _settingsService.Settings.GlobalExtendedSyncSettings.TempDownloadsPath;

                if (!Path.IsPathRooted(rawPath))
                {
                    string pluginFolder = Path.GetDirectoryName(typeof(SettingsService).Assembly.Location);
                    rawPath = Path.Combine(pluginFolder, rawPath);
                }

                string tempDir = Path.GetFullPath(rawPath);
                if (!Directory.Exists(tempDir)) Directory.CreateDirectory(tempDir);

                // POPULATE THE SCOPED VARIABLE HERE
                targetZipPath = Path.Combine(tempDir, $"onDemand_{game.Id}_{Guid.NewGuid()}.zip");

                _loggingService.Log($"Temp download zip path determined: {targetZipPath}.", Primitives.LoggingLevel.Verbose);

                _loggingService.Log($"Getting the RomM rom details via API on server: {activeServer.ServerName}.", Primitives.LoggingLevel.Verbose);
                var apiReturn = await _rommService.GetRomDetailsAsync(activeServer, rommIdsToDownload[0]);
                if (!apiReturn.IsSuccess)
                {
                    _loggingService.Log($"[WANRING] API query unsuccessful. Aborting. Details: {apiReturn.FailureReason}, {apiReturn.HttpResponse}, " +
                        $"{apiReturn.ExceptionMessage}");
                    return;
                }

                RomDTO firstRomDTO = apiReturn.Data;
                string platformStub = firstRomDTO.PlatformStub;

                // Pass the live cancellation token to the stream!
                _loggingService.Log($"Starting the romm download process via RommService...", Primitives.LoggingLevel.Verbose);
                string downloadApiReturn = await _rommService.DownloadRomsToDiskAsync(activeServer, rommIdsToDownload, targetZipPath, _onDemandCts.Token);

                bool success = string.IsNullOrEmpty(downloadApiReturn);

                if (success && File.Exists(targetZipPath))
                {
                    _loggingService.Log($"File/s downloaded succesfully to: [{targetZipPath}]", Primitives.LoggingLevel.Verbose);
                    var vipBatchItem = new RomQueueItem
                    {
                        LaunchboxId = game.Id,
                        PlatformName = game.Platform,
                        PlatformStub = platformStub,
                        MasterFilename = firstRomDTO.RommFilename,
                        IsMultiFileGame = firstRomDTO.HasMultipleFiles == true,
                        RommIds = rommIdsToDownload,

                        // newly added fields to match SyncManager
                        TotalSizeBytes = firstRomDTO.CombinedFilesSizeBytes ?? 0,
                        ServerId = serverId, // Assuming activeServer is available in this scope
                        AddedAt = DateTime.UtcNow,
                        IsPriority = false,
                        NotifyLaunchboxOnCompletion = true, // Not needed for manual, but matches constructor

                        GameNameSanitised = RommStar.Core.Helpers.StringsHelper.SanitizeFileName(game.Title),

                        // Sibling & File Mapping Logic tailored for the On-Demand context
                        IsSiblingSet = rommIdsToDownload.Count > 1,
                        MultiFiles = firstRomDTO.Files
                    };

                    // Pass the live cancellation token to the extraction method!
                    _loggingService.Log($"Starting roms unzip process via LaunchboxDataService", Primitives.LoggingLevel.Verbose);
                    await _launchboxDataService.UnzipRomsAndUpdateIGamesBatchAsync(targetZipPath, new List<RomQueueItem> { vipBatchItem }, _onDemandCts.Token, false);

                    try
                    {
                        File.Delete(targetZipPath);
                        _loggingService.Log($"Temporary zip file deleted successfully", Primitives.LoggingLevel.Verbose);
                    }
                    catch (Exception ex)
                    {
                        _loggingService.Log($"[ERROR] Could not delete temporary zip file: {ex.Message}");
                    }
                }
                else
                {
                    _loggingService.Log($"[ERROR] Could not download rom/s to local disk. Setting Game.Status to 'Not Installed'. Error: {downloadApiReturn}");
                    _notificationService.SendErrorNotification($"Error installing {game.Title} ({game.Platform}): {downloadApiReturn}");
                    game.Status = "Not Installed";
                    game.Installed = false;
                }

                PluginHelper.DataManager.Save();
                _loggingService.Log($"[SUCCESS] {game.Title} ({game.Platform}) Installed successfully.");
                _notificationService.SendInfoNotification($"{game.Title} ({game.Platform}) Installed", 1);
            }
            catch (OperationCanceledException)
            {
                // Caught when LaunchBox shuts down mid-download.
                _loggingService.Log($"[WARNING] Installation of {game.Title} aborted due to launchbox shutdown. Setting game Install and Status to Not Installed." +
                    $" Attempting to delete temp file...");
                game.Status = "Not Installed"; // Add this line to reset UI state
                game.Installed = false;

                // Clean up the partial zip file!
                if (!string.IsNullOrEmpty(targetZipPath) && File.Exists(targetZipPath))
                {
                    try
                    {
                        File.Delete(targetZipPath);
                        _loggingService.Log($"Temp files deleted successfully.", Primitives.LoggingLevel.Verbose);
                    }
                    catch (Exception ex)
                    {
                        _loggingService.Log($"[WARNING] Could not delete temp files: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                //lbvm.SetProperty("TaskbarState", System.Windows.Shell.TaskbarItemProgressState.Error);
                _loggingService.Log($"[ERROR] Could not install game. Setting game status to Not Installed. : [{ex.Message}]");
                game.Status = "Not Installed";
                game.Installed = false;
                _notificationService.SendErrorNotification($"Error installing {game.Title} ({game.Platform}): {ex.Message}", 2);
            }
            finally
            {
                _loggingService.Log($"Restoring Game's emulator to stored canon values.", Primitives.LoggingLevel.Verbose);
                RestoreGameLaunchEmulatorExe();
            }
        }

        public async Task UninstallGame(IGame game)
        {
            _loggingService.Log($"Uninstall Game request received: [{game.Title}]");

            List<string> filesToDelete = new List<string>();

            filesToDelete.Add(game.ApplicationPath);

            foreach (var additionalApp in game?.GetAllAdditionalApplications().Where(app => app.Section() == "Version"))
            {
                if (!filesToDelete.Contains(additionalApp.ApplicationPath))
                    filesToDelete.Add(additionalApp.ApplicationPath);
            }

            bool iGameUpdated = false;
            foreach (var file in filesToDelete)
            {
                if (File.Exists(file) && Path.GetFileNameWithoutExtension(file) != "Game Installation Required")
                {
                    try
                    {
                        File.Delete(file);
                        _loggingService.Log($"File deleted successfully: [{file}]");
                        if (!iGameUpdated)
                        {
                            game.Installed = false;
                            game.Status = "Not Installed";
                            game.ApplicationPath = Constants.RomPlaceholder;
                            iGameUpdated = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        _loggingService.Log($"Could not delete file: [{file}]. Exception: {ex.Message}");

                    }
                }
            }

            PluginHelper.DataManager.Save();
            await LaunchboxViewsHelper.UpdatePlayButtonUi(game);

            if (PluginHelper.StateManager.IsBigBox && _settingsService.Settings.BigBoxShowInstalledPopup)
            {
                // Do Bigbox Notification
                BigBoxGlobalOverlayHelper.ShowMessage($"{game.Title} ({game.Platform}) Uninstalled successfully.");

            }
            else
            {
                // Do Launchbox notification + refresh UI
                _notificationService.SendInfoNotification($"Game successfully Uninstalled: {game.Title}");
                await LaunchboxViewsHelper.SoftRefreshUi();
            }
        }

        internal void DoShutdownOperations()
        {
            _loggingService.Log("Doing shutdown operations. Raising cancellation token for any outstanding processes (eg. download jobs)");

            _onDemandCts.Cancel();
            // Ensure that any manipulation of the last launch Emulator's application path
            // as part of the Game Install strategy is restored 
            RestoreGameLaunchEmulatorExe();
        }

        internal async Task OnAfterLaunch(IGame game,
                                                    IAdditionalApplication app,
                                                    IEmulator emulator)
        {
            //Debug.WriteLine($"{game.CommandLine}");
        }

        /// <summary>
        /// Given there's no way to cancel a game launch via the API (also couldn't find a way with reflection)
        /// Have to swap in a dummy emulator and cmd line args. This was tricky as blank exe would provoke smart screen
        /// on users' machines + also one reported a difficulty with .net. Therefore a native windows exe (C:\Windows\System32\mshta.exe)
        /// with a self-preserving cmd line used. Invisible + closes itself with the javascript command. 
        /// </summary>
        /// <param name="game"></param>
        /// <param name="emulator"></param>
        /// <param name="additionalApplication"></param>
        /// <returns></returns>
        /// <exception cref="OperationCanceledException"></exception>
        internal async Task OnBeforeLaunch(IGame game, IEmulator emulator, IAdditionalApplication additionalApplication)
        {
            // At this stage, game may or may not be installed

            if (game == null && additionalApplication == null) return;

            _loggingService.Log($"Game Launching: Starting Before Launch operations for: Game: {game?.Title}, Emulator: {emulator?.Title}, " +
                $"AdditionalApp: {additionalApplication?.ApplicationPath}");

            //_loggingService.Log("Doing any Emulator manipulation to manage Installing games", Primitives.LoggingLevel.Verbose);

            // Check that game's emulator has not been set to the DummyEmulatorExe as a 
            // result of game Installation logic failing
            if (emulator != null)
            {
                if (emulator.ApplicationPath == Constants.DummyEmulatorExe)
                {
                    if (PluginHelper.StateManager.IsBigBox == false)
                    {
                        string uFeedback = $"It appears that this Platform's emulator has been set to an operational file used by RommStar. " +
                            $"You will need to re-instate the correct Application Path and Cmd Line for this emulator: {emulator.Title}";

                        _notificationService.SendErrorNotification(uFeedback, 2);

                        _loggingService.Log($"ERROR: {uFeedback}");
                    }
                }
                else if (game?.Installed == false && game.Status != "Installing")
                {
                    _loggingService.Log($"Likely Game Installation required. Temporarily storing the emulator set for this Platform in lieu of a dummy being used. Presently:" +
                        $" {emulator.Title} ({emulator.ApplicationPath})", Primitives.LoggingLevel.Verbose);

                    _gameLaunchEmulatorState = EmulatorSnapshot.From(emulator);
                    _proxyGameLaunchEmulator = emulator;
                }
            }

            // Additional apps can contain other exe's/alt versions etc
            var apps = game.GetAllAdditionalApplications().Where(app => app.Section() == "Version");

            // Check if Rom Installation required
            // This covers both main roms and sibling roms/additional applications
            if (game?.Installed == false && game.Status != "Installing")
            {
                _loggingService.Log($"Game not Installed or Installing. Doing linked operations (Download rom from Romm)");
                // Update any additional apps to also read updating
                foreach (var app in apps)
                {
                    _loggingService.Log($"Changing Game Additional Application status to 'Installing'. App: {app.Name}({app.ApplicationPath})",
                        Primitives.LoggingLevel.Verbose);

                    app.Status = "Installing";
                    //app.ApplicationPath = Constants.DummyEmulatorExe;
                }

                _loggingService.Log($"Changing Game status to 'Installing'.", Primitives.LoggingLevel.Verbose);

                game.Status = "Installing";

                // Change Launchbox "Play" button to "Installing" animation.
                _loggingService.Log($"Updating Play button to show Installing status.", Primitives.LoggingLevel.Verbose);
                _ = LaunchboxViewsHelper.UpdatePlayButtonUi(game); // no await b/c fire and forget

                // Now set the emulator to an essentially empty exe to fake game launch
                // (No game launch cancel facility in LB sadly)
                if (emulator != null || apps.Count() > 0)
                {
                    _loggingService.Log($"Changing Emulator + cmd line to Dummy process given not booting Game.", Primitives.LoggingLevel.Verbose);
                    emulator.ApplicationPath = Constants.DummyEmulatorExe;
                    emulator.CommandLine = Constants.DummyEmulatorCmd;
                    emulator.UseStartupScreen = false;
                    emulator.DisableShutdownScreen = true;
                    emulator.HideMouseCursorInGame = false;
                    emulator.ForceFrontendFocusOnShutdown = false;
                }

                if (additionalApplication != null)
                {
                    //additionalApplication.ApplicationPath = "Plugins\\RommStar\\Game Installation Required";
                    // PluginHelper.DataManager.Save();
                }


                // Download ROM and install

                if (PluginHelper.StateManager.IsBigBox)
                {
                    _loggingService.Log($"Is in BigBox UI. Awaiting Install Game on demand...", Primitives.LoggingLevel.Verbose);

                    await InstallGameOnDemandAsync(game);

                    _loggingService.Log($"Install Game on demand completed. Updating Play button...", Primitives.LoggingLevel.Verbose);

                    _ = LaunchboxViewsHelper.UpdatePlayButtonUi(game); // updates button to "Play" on successfull Install

                    if (_settingsService.Settings.BigBoxShowInstalledPopup)
                    {
                        _loggingService.Log($"Notify in Bigbox is true in settings. Update user.", Primitives.LoggingLevel.Verbose);
                        BigBoxGlobalOverlayHelper.ShowMessage($"{game.Title} ({game.Platform}) Installed.");
                    }
                }
                else
                {
                    // fire and forget
                    _loggingService.Log($"Is in Launchbox UI. Fire and forget Install Game on demand...", Primitives.LoggingLevel.Verbose);
                    _ = Task.Run(() => InstallGameOnDemandAsync(game));
                }
            }
            else
            {
                _loggingService.Log($"Game Installed state = true or indeterminate (essentially true given LB conventions). Normal LB launch game routines left to fire.");
                _loggingService.Log($"Emulator details at launch: {emulator.Title} [{emulator.ApplicationPath}]");
            }

            // This covers user launching AdditionalApp directly form UI whilst game is installing.
            // Also covers the new AdditioanlApps system as of LB 14.0, which now also covers docs, links, versions and apps!
            if (emulator != null && additionalApplication != null && additionalApplication.Installed != true)
            {
                _loggingService.Log($"Game's Additional Application not null and is not Installed. Setting Emulator to dummy. " +
                    $"Additional app: {additionalApplication.Name} ({additionalApplication.ApplicationPath})");

                emulator.ApplicationPath = Constants.DummyEmulatorExe;
                emulator.CommandLine = Constants.DummyEmulatorCmd;
                emulator.UseStartupScreen = false;
                emulator.DisableShutdownScreen = true;
                emulator.HideMouseCursorInGame = false;
                emulator.ForceFrontendFocusOnShutdown = false;
            }
        }

        internal async Task OnGameSelectionChanged()
        {
            var selectedGames = PluginHelper.StateManager.GetAllSelectedGames();

            if (selectedGames != null && selectedGames.Count() > 0)
            {
                await LaunchboxViewsHelper.UpdatePlayButtonUi(selectedGames[0]);
            }
        }

        internal void RestoreGameLaunchEmulatorExe()
        {
            _loggingService.Log($"Emulator restore routine starting", Primitives.LoggingLevel.Verbose);

            if (_proxyGameLaunchEmulator != null && _gameLaunchEmulatorState != null &&
                _gameLaunchEmulatorState.ApplicationPath != Constants.DummyEmulatorExe)
            {
                _gameLaunchEmulatorState.RestoreTo(_proxyGameLaunchEmulator);

                PluginHelper.DataManager.Save();

                _loggingService.Log($"Stored emulator path is not Dummy Emulator. Restored Emulator from stored exe and cmd line: " +
                    $"[{_gameLaunchEmulatorState.ApplicationPath}], [{_gameLaunchEmulatorState.CommandLine}]", Primitives.LoggingLevel.Verbose);
            }
            else
            {
                _loggingService.Log($"[WARNING] Stored emulator path is null or the dummy Emulator. Not restoring.");
            }
        }

        /// <summary>
        /// This is where a user selects Sync Platform from the LB Context menu.
        /// </summary>
        /// <param name="launchboxPlatformName"></param>
        /// <returns></returns>
        internal async Task<string> SyncPlatform(string launchboxPlatformName)
        {
            _loggingService.Log($"Setting up Platform Sync initiated from Launchbox UI for: {launchboxPlatformName}");

            // parameter computation and checks ----------------------------------------------------------

            string errorPrefix = $"ERROR: Could not start RomM Sync for [{launchboxPlatformName}]";
            string resultText = String.Empty;

            // platform
            IPlatform platform = PluginHelper.DataManager.GetPlatformByName(launchboxPlatformName);
            if (platform == null)
            {
                resultText = $"{errorPrefix}. Could not retrieve the Launchbox Platform";
                _notificationService.SendErrorNotification(resultText, alsoLog: true);
                return resultText;
            }

            if (_syncManager.PlatformQueuedAndIncomplete(platform.Name))
            {
                resultText = $"{errorPrefix}. A Sync Job for this Platform is already in the queue.";
                _notificationService.SendErrorNotification(resultText, alsoLog: true);
                return resultText;
            }

            // platform roms folder
            string platformRomsFolder = _launchboxDataService.GetLaunchboxRomsFolderPath(launchboxPlatformName);
            if (string.IsNullOrEmpty(platformRomsFolder))
            {
                resultText = $"{errorPrefix}. Could not determine Platform Rom folder or it does not exist";
                _notificationService.SendErrorNotification(resultText, duration: 2, alsoLog: true);
                return resultText;
            }

            // sync settings
            var platformSyncSettings = _settingsService.Settings.PlatformSyncSettings.FirstOrDefault(pss => pss.LaunchboxPlatformName == launchboxPlatformName);
            if (platformSyncSettings == null)
            {
                resultText = $"{errorPrefix}. Could not find Sync settings for this platform. " +
                    $"Have you set them up in [Tools > RommStar]?";
                _notificationService.SendErrorNotification(resultText, duration: 2, alsoLog: true);
                return resultText;
            }

            // RomM server
            string romServerId = platformSyncSettings.RommServerId;
            RommServer rommServer = (RommServer)_settingsService.Settings.RommServers.Where(rs => rs.Id == romServerId).FirstOrDefault();
            if (rommServer == null)
            {
                resultText = $"{errorPrefix}. This platform's RomM server not in the RommStar Server list. " +
                    $"Platform may be linked with an old/deleted server.";
                _notificationService.SendErrorNotification(resultText, duration: 2, alsoLog: true);
                return resultText;
            }

            List<int> rommPlatformIds = platformSyncSettings.RommServerPlatforms.Select(p => p.RommId).ToList();
            if (rommPlatformIds.Count == 0)
            {
                resultText = $"{errorPrefix}. No RomM platforms set against this Launchbox Platform in Sync Settings. " +
                    $"Amend via [Tools > RomM > Platforms].";
                _notificationService.SendErrorNotification(resultText, duration: 2, alsoLog: true);
                return resultText;
            }

            ExtendedSyncSettings resolvedExtSyncSettings = platformSyncSettings.ExtendedSyncSettings.ApplySettings ?
                                                            platformSyncSettings.ExtendedSyncSettings : _settingsService.Settings.GlobalExtendedSyncSettings;

            if (platformSyncSettings.ExtendedSyncSettings.ApplySettings) _loggingService.Log("Platform Sync settings being used given platform override enabled");
            else _loggingService.Log("Global Sync settings being used given platform override disabled");

            IPlatformFolder[] mediaFolders = platform.GetAllPlatformFolders();

            string platformDefaultEmulatorID = _launchboxDataService.GetPlatformDefaultEmulatorID(launchboxPlatformName);

            if (string.IsNullOrEmpty(platformDefaultEmulatorID))
            {
                resultText = $"WARNING: Whilst starting RomM Sync for {launchboxPlatformName} no default emulator was" +
                    $" found for this Platform. This will mean all imported games will have no emulator set. Consider setting this and re-syncing.";
                _notificationService.SendErrorNotification(resultText,
                    duration: 2, alsoLog: true);
            }

            var apiQuery = await _rommService.GetRommPlatformsAsync(rommServer);
            if (!apiQuery.IsSuccess)
            {
                resultText = $"{errorPrefix}. Error communicating with rom server [{rommServer.ServerName}]. " +
                    $"Reason: [{apiQuery.FailureReason}]. Any Exception: [{apiQuery.ExceptionMessage}].  Http response: [{apiQuery.HttpResponse}] ";
                _notificationService.SendErrorNotification(resultText, duration: 2, alsoLog: true);
                return resultText;
            }

            var lbPlatformRommPlatforms = ((List<PlatformDTO>)apiQuery.Data).Where(rp => rommPlatformIds.Contains(rp.RommId)).ToList();

            int? combinedRomCount = lbPlatformRommPlatforms.Sum(p => p.RomCount);

            // Do Sync

            // TODO: Need to check somewhere above that there isn't already a sync ongoing for the platform. Prevent overlapping syncs.

            await _syncManager?.EnqueuePlatformSync(launchboxPlatformName, platformRomsFolder, mediaFolders, platformDefaultEmulatorID, rommPlatformIds,
                resolvedExtSyncSettings, rommServer, combinedRomCount, notifyLaunchboxOnMeatadataDone: true);

            _loggingService.Log($"Started RomM sync for [{launchboxPlatformName}]. Sync Profile being used: [{resolvedExtSyncSettings.SyncProfile}]");

            StringBuilder sb = new StringBuilder($"Started RomM sync for [{launchboxPlatformName}]:\r\n" +
                $"{resolvedExtSyncSettings.SyncProfile.GetCustomName()}.");
            if (resolvedExtSyncSettings.SyncProfile == SyncProfileTypes.UpdateMetadata_DownloadRom_DownloadMedia ||
                resolvedExtSyncSettings.SyncProfile == SyncProfileTypes.UpdateMetadata_DownloadRom ||
                resolvedExtSyncSettings.SyncProfile == SyncProfileTypes.DownloadRom)
            {
                sb.Append($"\r\n\r\nRom files will download in the background, persisting across Launchbox sessions.");
            }
            _notificationService.SendInfoNotification(sb.ToString(), duration: 2, alsoLog: false);

            return $"RomM Sync Started Successfully";
        }
        /// <summary>
        /// Immutable in-memory snapshot of an emulator's launch state, taken before RommStar
        /// temporarily swaps in the dummy emulator, so the original values can be restored.
        /// </summary>
        private sealed record EmulatorSnapshot(string ApplicationPath, string CommandLine, bool UseStartupScreen, bool DisableShutdownScreen, 
            bool HideMouseCursorInGame, bool ForceFrontendFocusOnShutdown)
        {
            public static EmulatorSnapshot From(IEmulator emulator) =>
                new(emulator.ApplicationPath, emulator.CommandLine, emulator.UseStartupScreen, emulator.DisableShutdownScreen, emulator.HideMouseCursorInGame,
                    emulator.ForceFrontendFocusOnShutdown);

            public void RestoreTo(IEmulator emulator)
            {
                emulator.ApplicationPath = ApplicationPath;
                emulator.CommandLine = CommandLine;
                emulator.UseStartupScreen = UseStartupScreen;
                emulator.DisableShutdownScreen = DisableShutdownScreen;
                emulator.HideMouseCursorInGame = HideMouseCursorInGame;
                emulator.ForceFrontendFocusOnShutdown = ForceFrontendFocusOnShutdown;
            }
        }
    }
}
