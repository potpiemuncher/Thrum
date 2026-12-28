/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using NLog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DS4WinWPF
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    [System.Security.SuppressUnmanagedCodeSecurity]
    public partial class App : Application
    {
        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", EntryPoint = "FindWindow")]
        private static extern IntPtr FindWindow(string sClass, string sWindow);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = false)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, ref COPYDATASTRUCT lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        private Thread controlThread;
        public static DS4Windows.ControlService rootHub;
        public static HttpClient requestClient;
        private bool skipSave;
        private bool runShutdown;
        private bool exitApp;
        private Thread testThread;
        private bool exitComThread = false;
        private const string SingleAppComEventName = DS4Windows.ProductInfo.SingleInstanceEventName;
        private EventWaitHandle threadComEvent = null;
        // Checked by the installer and uninstaller; see ProductInfo.InstallerAppMutexName.
        private static Mutex installerAppMutex;
        private Timer collectTimer;
        private static LoggerHolder logHolder;

        private MemoryMappedFile ipcClassNameMMF = null; // MemoryMappedFile for inter-process communication used to hold className of DS4Form window
        private MemoryMappedFile ipcResultDataMMF = null; // MemoryMappedFile for inter-process communication used to exchange string result data between cmdline client process and the background running DS4Windows app

        private static Dictionary<DS4Windows.AppThemeChoice, string> themeLocs = new
            Dictionary<DS4Windows.AppThemeChoice, string>()
        {
            [DS4Windows.AppThemeChoice.Default] = "DS4Forms/Themes/DefaultTheme.xaml",
            [DS4Windows.AppThemeChoice.Light] = "DS4Forms/Themes/DefaultTheme.xaml",
            [DS4Windows.AppThemeChoice.Dark] = "DS4Forms/Themes/DarkTheme.xaml",
        };

        public event EventHandler ThemeChanged;

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            runShutdown = true;
            skipSave = true;

            if (DS4Windows.InputDevices.DualSenseBluetoothAudioPacer.
                TryRunHelper(e.Args))
            {
                runShutdown = false;
                Current.Shutdown();
                return;
            }

            if (DS4Windows.GameBarIntegration.TryRunProbeCommand(e.Args))
            {
                runShutdown = false;
                Current.Shutdown();
                return;
            }

            // Attached before anything that can throw on a stranger's first
            // launch (ControlService construction, the wizard's early steps,
            // logger setup); they used to be attached only once the logger
            // existed, so those crashes left neither a log line nor a notice.
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException +=
                CurrentDomain_UnhandledException;

            ArgumentParser parser = new ArgumentParser();
            parser.Parse(e.Args);
            CheckOptions(parser);

            try
            {
                string exeDir = Path.GetDirectoryName(DS4Windows.Global.exelocation);
                if (!string.IsNullOrEmpty(exeDir))
                {
                    Environment.CurrentDirectory = exeDir;
                }
            }
            catch
            {
                // Keep startup going. A bad working directory should not block DS4Windows.
            }

            if (exitApp)
            {
                return;
            }

            try
            {
                Process.GetCurrentProcess().PriorityClass =
                    ProcessPriorityClass.High;
            }
            catch { } // Ignore problems raising the priority.

            // Force Normal IO Priority
            IntPtr ioPrio = new IntPtr(2);
            DS4Windows.Util.NtSetInformationProcess(Process.GetCurrentProcess().Handle,
                DS4Windows.Util.PROCESS_INFORMATION_CLASS.ProcessIoPriority, ref ioPrio, 4);

            // Force Normal Page Priority
            IntPtr pagePrio = new IntPtr(5);
            DS4Windows.Util.NtSetInformationProcess(Process.GetCurrentProcess().Handle,
                DS4Windows.Util.PROCESS_INFORMATION_CLASS.ProcessPagePriority, ref pagePrio, 4);

            // another instance is already running if TryOpenExisting returns true.
            try
            {
                if (EventWaitHandleAcl.TryOpenExisting(SingleAppComEventName,
                EventWaitHandleRights.Synchronize |
                EventWaitHandleRights.Modify,
                out EventWaitHandle tempComEvent))
                {
                    tempComEvent.Set();  // signal the other instance.
                    tempComEvent.Close();

                    runShutdown = false;
                    Current.Shutdown();    // Quit temp instance
                    return;
                }
            }
            catch (System.UnauthorizedAccessException)
            {
                // An existing elevated instance can deny this process access if it was
                // started by an older build. Do not continue into a second mapper.
                runShutdown = false;
                Current.Shutdown();
                return;
            }

            // Allow sleep time durations less than 16 ms
            DS4Windows.Util.timeBeginPeriod(1);
            DS4Windows.Util.KeepTimerResolutionWhenHidden();

            // Create the Event handle
            try
            {
                threadComEvent = CreateSingleAppComEvent();
            }
            catch (UnauthorizedAccessException)
            {
                // Another elevated instance can win the race with older event security.
                runShutdown = false;
                Current.Shutdown();
                return;
            }

            try
            {
                installerAppMutex = new Mutex(false, DS4Windows.ProductInfo.InstallerAppMutexName);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is WaitHandleCannotBeOpenedException)
            {
                // Only the installer's "close Thrum first" check depends on it.
            }

            CreateTempWorkerThread();

            CreateControlService(parser);
            // Let WPF use the best renderer available for the current session. The
            // previous SoftwareOnly override made the card-based UI noticeably laggy
            // during resize, scrolling, and page changes. WPF still falls back to
            // software automatically when hardware acceleration is unavailable.
            RenderOptions.ProcessRenderMode = RenderMode.Default;

            Logger logger = null;
            bool firstRun = false;
            bool readAppConfig = false;
            bool continueStartup = true;
            int startupExitCode = 0;

            // CaptureAndContinue is deliberately the only entrance to the
            // first-run UI. It samples appdata pristine state before its
            // continuation can show the wizard and let the data-location step
            // write SaveDefault's Profiles.xml stub.
            DS4Windows.FirstRunStartupCoordinator.CaptureAndContinue(
                new DS4Windows.GlobalFirstRunStartupSnapshotSource(),
                snapshot =>
                {
                    firstRun = snapshot.FirstRun;
                    if (firstRun)
                    {
                        var effects = new DS4Forms.FirstRunWizardEffects(
                            DS4Windows.Global.multisavespots,
                            prepareConfiguration: () =>
                            {
                                // SaveWhere's old startup position: after the
                                // location is chosen, before import or Load.
                                if (!CreateConfDirSkeleton())
                                {
                                    MessageBox.Show(
                                        $"Cannot create config folder structure in {DS4Windows.Global.appdatapath}. Exiting",
                                        DS4Windows.ProductInfo.ProductName,
                                        MessageBoxButton.OK,
                                        MessageBoxImage.Error);
                                    return false;
                                }

                                logger = InitializeStartupLogger(firstRun);
                                return true;
                            },
                            loadConfiguration: () =>
                            {
                                StartupDiag(logger, "Global.Load begin");
                                bool read = DS4Windows.Global.Load();
                                StartupDiag(logger,
                                    $"Global.Load end readAppConfig={read}");
                                return read;
                            },
                            log: message => logger?.Info(message));
                        var wizardViewModel =
                            new DS4Forms.ViewModels.FirstRunWizardViewModel(
                                effects,
                                snapshot.AppDataConfigPristine);
                        var wizard = new DS4Forms.FirstRunWizard(
                            wizardViewModel, effects);
                        wizard.ShowDialog();

                        if (!wizardViewModel.CanContinueStartup)
                        {
                            continueStartup = false;
                            startupExitCode = wizardViewModel.ExitCode;
                            return;
                        }

                        firstRun = wizardViewModel.FirstRunAfterImport;
                        DS4Windows.Global.firstRun = firstRun;
                        readAppConfig = wizardViewModel.ReadAppConfig;
                        StartupDiag(logger,
                            $"First-run wizard end firstRun={firstRun}");
                        return;
                    }

                    logger = InitializeStartupLogger(firstRun);

                    // Keep the existing non-wizard import seam for unusual
                    // multi-location states that resolve as not-first-run.
                    StartupDiag(logger, "Settings import offer begin");
                    firstRun = OfferOneTimeSettingsImport(logger, firstRun,
                        snapshot.AppDataConfigPristine);
                    StartupDiag(logger,
                        $"Settings import offer end firstRun={firstRun}");

                    StartupDiag(logger, "Global.Load begin");
                    readAppConfig = DS4Windows.Global.Load();
                    StartupDiag(logger,
                        $"Global.Load end readAppConfig={readAppConfig}");
                });

            if (!continueStartup)
            {
                if (startupExitCode == 0)
                {
                    // SaveWhere's historical no-choice path did not run the
                    // ordinary shutdown/save sequence.
                    runShutdown = false;
                }

                Current.Shutdown(startupExitCode);
                return;
            }

            if (!firstRun && !readAppConfig)
            {
                logger.Info($@"Profiles.xml not read at location ${DS4Windows.Global.appdatapath}\Profiles.xml. Using default app settings");
            }

            if (firstRun)
            {
                logger.Info("No config found. Creating default config");
                if (!AttemptSave())
                {
                    return;
                }

                // First run is inferred from a marker file, so it can also be
                // true over surviving settings (marker deleted, or present in
                // both the portable and app-data folders). Create only what is
                // missing: this used to overwrite an existing Default profile
                // and point every controller back at it.
                if (!BootstrapProfileExists("Default"))
                {
                    DS4Windows.Global.SaveAsNewProfile(0, "Default");
                }

                for (int i = 0; i < DS4Windows.ControlService.MAX_DS4_CONTROLLER_COUNT; i++)
                {
                    if (!BootstrapProfileExists(DS4Windows.Global.ProfilePath[i]))
                    {
                        DS4Windows.Global.ProfilePath[i] = DS4Windows.Global.OlderProfilePath[i] = "Default";
                    }
                }

                logger.Info("Default config created");
            }

            // First run now shows the read-only status card and an explicit
            // guided-install action. Skipping it stays skipped: the existing
            // profile-time EnsureReadyWithPrompt path remains the next prompt.
            if (!Environment.Is64BitProcess)
            {
                MessageBox.Show(
                    $"This build cannot create VIIPER virtual controllers. Install the x64 {DS4Windows.ProductInfo.ProductName} build on 64-bit Windows.",
                    $"{DS4Windows.ProductInfo.ProductName} virtual controller setup",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            skipSave = false;

            StartupDiag(logger, "Global.LoadActions begin");
            // This used to append "Disconnect Controller" to every profile file
            // when the actions could not be loaded, again at each launch.
            bool actionsLoaded = DS4Windows.Global.LoadActions();
            StartupDiag(logger, $"Global.LoadActions end loaded={actionsLoaded}");

            // Have app use selected culture
            SetUICulture(DS4Windows.Global.UseLang);
            DS4Windows.AppThemeChoice themeChoice = DS4Windows.Global.UseCurrentTheme;
            ChangeTheme(DS4Windows.Global.UseCurrentTheme, false);

            StartupDiag(logger, "LoadLinkedProfiles begin");
            DS4Windows.Global.LoadLinkedProfiles();
            StartupDiag(logger, "LoadLinkedProfiles end");
            StartupDiag(logger, "MainWindow ctor begin");
            DS4Forms.MainWindow window = new DS4Forms.MainWindow(parser);
            StartupDiag(logger, "MainWindow ctor end");
            MainWindow = window;
            window.IsInitialShow = true;
            StartupDiag(logger, "MainWindow.Show begin");
            window.Show();
            StartupDiag(logger, "MainWindow.Show end");
            window.IsInitialShow = false;
            DS4Windows.ViiperSetupManager.AllowRestartAfterSetup();
            string settingsNotice = DS4Windows.SettingsFileRecovery.TakePendingNotice();
            if (settingsNotice != null)
            {
                if (window.IsVisible)
                {
                    MessageBox.Show(window, settingsNotice,
                        DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show(settingsNotice,
                        DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }

            // Set up hooks for IPC command calls
            HwndSource source = PresentationSource.FromVisual(window) as HwndSource;
            StartupDiag(logger, "CreateIPCClassNameMMF begin");
            CreateIPCClassNameMMF(source.Handle);
            StartupDiag(logger, "CreateIPCClassNameMMF end");

            window.CheckMinStatus();

            bool runningAsAdmin = DS4Windows.Global.IsAdministrator();
            rootHub.LogDebug($"Running as {(runningAsAdmin ? "Admin" : "User")}");

            if (DS4Windows.Global.hidHideInstalled)
            {
                StartupDiag(logger, "CheckHidHidePresence begin");
                rootHub.CheckHidHidePresence();
                StartupDiag(logger, "CheckHidHidePresence end");
            }

            StartupDiag(logger, "LoadPermanentSlotsConfig begin");
            rootHub.LoadPermanentSlotsConfig();
            StartupDiag(logger, "LoadPermanentSlotsConfig end");
            StartupDiag(logger, "MainWindow.LateChecks begin");
            window.LateChecks(parser);
            StartupDiag(logger, "MainWindow.LateChecks returned");
        }

        private Logger InitializeStartupLogger(bool firstRun)
        {
            logHolder = new LoggerHolder(rootHub);
            Logger logger = logHolder.Logger;
            string version = DS4Windows.Global.exeDisplayVersion;
            logger.Info($"{DS4Windows.ProductInfo.ProductName} version {version}");
            logger.Info($"{DS4Windows.ProductInfo.ProductName} exe file: {DS4Windows.Global.exeFileName}");
            logger.Info($"{DS4Windows.ProductInfo.ProductName} Assembly Architecture: {(Environment.Is64BitProcess ? "x64" : "x86")}");
            logger.Info($"OS Version: {Environment.OSVersion}");
            logger.Info($"OS Product Name: {DS4Windows.Util.GetOSProductName()}");
            logger.Info($"OS Release ID: {DS4Windows.Util.GetOSReleaseId()}");
            logger.Info($"System Architecture: {(Environment.Is64BitOperatingSystem ? "x64" : "x86")}");
            logger.Info("Logger created");
            StartupDiag(logger,
                $"App bootstrap pid={Environment.ProcessId} admin={DS4Windows.Global.IsAdministrator()} cwd=\"{Environment.CurrentDirectory}\" cmd=\"{Environment.CommandLine}\"");
            StartupDiag(logger,
                $"Exe location=\"{DS4Windows.Global.exelocation}\" configPath=\"{DS4Windows.Global.appdatapath}\" firstRun={firstRun}");
            return logger;
        }

        /// <summary>
        /// The one-time offer to copy an existing DS4Windows configuration into
        /// this product's data folder.
        ///
        /// <para>Runs between the config-location decision and
        /// <c>Global.Load()</c>, so whatever is copied in is read by the
        /// ordinary load path: config-version migration and legacy
        /// <c>OutContType</c> normalization happen exactly as they would for a
        /// configuration that had always been here. The importer therefore
        /// copies bytes and transforms nothing.</para>
        ///
        /// <para>Four gates, all of which must pass: the resolved data folder
        /// is the appdata one (portable installs never see this — the reasons
        /// are on <see cref="DS4Forms.ImportSettingsDialog"/>), that folder held
        /// no configuration when this launch began, the user has not already
        /// declined, and there is actually something to import.</para>
        /// </summary>
        /// <returns>
        /// The first-run flag the rest of startup should use. It goes false
        /// once a configuration exists, because the remaining first-run steps
        /// generate and save defaults, which would overwrite what was just
        /// imported.
        /// </returns>
        private bool OfferOneTimeSettingsImport(Logger logger, bool firstRun,
            bool appDataConfigPristine)
        {
            string target = DS4Windows.Global.appdatapath;

            if (string.IsNullOrEmpty(target) ||
                !string.Equals(target, DS4Windows.Global.appDataPpath,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Portable / exe-directory mode.
                return firstRun;
            }

            if (!appDataConfigPristine)
            {
                return firstRun;
            }

            DS4Windows.ImportPlanner planner = new DS4Windows.ImportPlanner();
            if (planner.WasOfferDeclined(target))
            {
                return firstRun;
            }

            DS4Windows.ImportPlan plan = planner.CreatePlan(
                DS4Windows.ImportPlanner.DefaultSourceDirectory(), target);
            if (plan.IsEmpty)
            {
                return firstRun;
            }

            logger.Info($"Importable {DS4Windows.ImportPlanner.LegacySourceFolderName} configuration found: " +
                $"{plan.Items.Count} files, {plan.ProfileCount} profiles, {plan.CollisionCount} already present");

            DS4Forms.ImportSettingsDialog dialog =
                new DS4Forms.ImportSettingsDialog(plan);
            dialog.ShowDialog();

            if (!dialog.ImportRequested)
            {
                // Closing the window counts as declining, so that "asked
                // exactly once" holds however the dialog was dismissed.
                bool recorded = planner.RecordOfferDeclined(target);
                logger.Info("Settings import declined. Decline marker " +
                    (recorded ? "written." : "could not be written; the offer will repeat."));
                return firstRun;
            }

            DS4Windows.ImportResult result =
                new DS4Windows.ImportExecutor().Execute(plan);
            logger.Info($"Settings import finished: {result.CopiedCount} copied, " +
                $"{result.SkippedCount} already present, {result.FailedCount} failed");
            foreach (DS4Windows.ImportItemResult failure in result.Failures)
            {
                logger.Warn($"Settings import could not copy {failure.Item.RelativePath}: {failure.FailureMessage}");
            }

            if (result.AnyFailed)
            {
                // Whatever landed is kept: it is loadable, and re-running the
                // import later only copies what is still missing. Nothing is
                // rolled back and nothing in the source was touched.
                MessageBox.Show(
                    string.Format(CultureInfo.CurrentCulture,
                        Translations.Strings.Import_PartialFailureText,
                        result.CopiedCount, plan.Items.Count, result.FailedCount,
                        DS4Windows.ImportPlanner.LegacySourceFolderName),
                    DS4Windows.ProductInfo.ProductName,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // A configuration that is no longer pristine must not be handed to
            // the first-run bootstrap: it writes a fresh Profiles.xml and a
            // fresh Profiles\Default.xml over the imported ones.
            if (firstRun && !planner.IsTargetPristine(target))
            {
                DS4Windows.Global.firstRun = false;
                return false;
            }

            return firstRun;
        }

        private static void StartupDiag(Logger logger, string message)
        {
            if (!DS4Windows.Global.VerboseStartupLogging)
            {
                return;
            }

            logger.Info($"[StartupDiag][T{Thread.CurrentThread.ManagedThreadId}] {message}");
            LogManager.Flush(TimeSpan.FromSeconds(1));
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            bool onUiThread = Current?.Dispatcher?.CheckAccess() ?? false;
            Exception exp = e.ExceptionObject as Exception;
            string crashFile = LogCrash(
                onUiThread ? "Thread Crashed" : "Thread App Crashed", exp,
                e.ExceptionObject);

            if (!e.IsTerminating)
            {
                return;
            }

            if (onUiThread)
            {
                HandleTerminatingCrash(crashFile);
            }
            else
            {
                try
                {
                    // Bounded: if the UI thread is itself blocked (for example
                    // waiting on the thread that crashed), give up after a while
                    // and let the runtime end the process instead of hanging.
                    Current?.Dispatcher?.Invoke(
                        () => HandleTerminatingCrash(crashFile),
                        System.Windows.Threading.DispatcherPriority.Send,
                        CancellationToken.None, TimeSpan.FromSeconds(10));
                }
                catch (Exception)
                {
                    // The process is going down either way.
                }
            }
        }

        // Releases the controllers and virtual pads first, then tells the user.
        // The notice used to come first: a game kept seeing the virtual pad's
        // last report (a held stick or trigger) behind the modal box until it
        // was dismissed.
        private void HandleTerminatingCrash(string crashFile)
        {
            try
            {
                rootHub?.PrepareAbort();
            }
            catch (Exception)
            {
            }

            CleanShutdown(exitIfTimedOut: false);
            ShowCrashNotice(crashFile);
        }

        // Writes to the normal log once it exists. Before that (a crash while
        // building the ControlService or in the first wizard steps) the details
        // go to a file in %TEMP% so the notice still points at something.
        private static string LogCrash(string prefix, Exception exp, object exceptionObject)
        {
            string text = exp?.ToString() ?? exceptionObject?.ToString() ?? "(no exception object)";
            Logger logger = logHolder?.Logger;
            if (logger != null)
            {
                logger.Error($"{prefix} with message {exp?.Message ?? text}");
                logger.Error(text);
                return null;
            }

            try
            {
                string path = Path.Combine(Path.GetTempPath(),
                    DS4Windows.ProductInfo.ProductName + "-startup-crash.txt");
                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {prefix}{Environment.NewLine}{text}{Environment.NewLine}");
                return path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int crashNoticeShown;

        // A crash used to close the app with no message at all, so users had
        // nothing to report. Shown once, after the error is in the log.
        private static void ShowCrashNotice(string crashFile = null)
        {
            if (Interlocked.Exchange(ref crashNoticeShown, 1) != 0)
            {
                return;
            }

            try
            {
                LogManager.Flush(TimeSpan.FromSeconds(2));
                string where = crashFile;
                if (where == null)
                {
                    where = string.IsNullOrEmpty(DS4Windows.Global.appdatapath)
                        ? null
                        : System.IO.Path.Combine(DS4Windows.Global.appdatapath, "Logs");
                }

                string details = where != null
                    ? $"The details were saved to:\n{where}\n\n" +
                        "If you report the problem, please attach that file."
                    : "If you report the problem, please describe what you were doing.";
                MessageBox.Show(
                    $"{DS4Windows.ProductInfo.ProductName} ran into a problem it could not recover from and has to close.\n\n" +
                    details,
                    DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception)
            {
                // Nothing more can be done while the process is going down.
            }
        }

        private static EventWaitHandle CreateSingleAppComEvent()
        {
            EventWaitHandleSecurity security = new EventWaitHandleSecurity();
            EventWaitHandleRights appRights = EventWaitHandleRights.Synchronize |
                EventWaitHandleRights.Modify |
                EventWaitHandleRights.ReadPermissions;

            SecurityIdentifier authenticatedUsersSid = new SecurityIdentifier(
                WellKnownSidType.AuthenticatedUserSid, null);
            security.AddAccessRule(new EventWaitHandleAccessRule(authenticatedUsersSid,
                appRights, AccessControlType.Allow));

            SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User;
            if (currentUserSid != null)
            {
                security.AddAccessRule(new EventWaitHandleAccessRule(currentUserSid,
                    EventWaitHandleRights.FullControl, AccessControlType.Allow));
            }

            return EventWaitHandleAcl.Create(false, EventResetMode.ManualReset,
                SingleAppComEventName, out _, security);
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            //Debug.WriteLine("App Crashed");
            //Debug.WriteLine(e.Exception.StackTrace);
            // Not handled: the exception continues to CurrentDomain_UnhandledException,
            // which releases the controllers and shows the notice.
            LogCrash("Thread Crashed", e.Exception, e.Exception);
            //LogManager.Flush();
            //LogManager.Shutdown();
        }

        private bool CreateConfDirSkeleton()
        {
            bool result = true;
            try
            {
                Directory.CreateDirectory(DS4Windows.Global.appdatapath);
                Directory.CreateDirectory(DS4Windows.Global.appdatapath + @"\Profiles\");
                Directory.CreateDirectory(DS4Windows.Global.appdatapath + @"\Logs\");
                //Directory.CreateDirectory(DS4Windows.Global.appdatapath + @"\Macros\");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                result = false;
            }


            return result;
        }

        private static bool BootstrapProfileExists(string profileName)
        {
            if (string.IsNullOrWhiteSpace(profileName))
            {
                return false;
            }

            try
            {
                return File.Exists(Path.Combine(DS4Windows.Global.appdatapath,
                    "Profiles", profileName + ".xml"));
            }
            catch (Exception)
            {
                // A remembered name with illegal path characters is not a
                // profile that can be loaded; treat it as missing.
                return false;
            }
        }

        /// <returns>False when the settings cannot be written. The app is closing
        /// then and startup must stop: it used to go on without a settings folder
        /// and crash.</returns>
        private bool AttemptSave()
        {
            if (!DS4Windows.Global.Save()) //if can't write to file
            {
                if (string.Equals(DS4Windows.Global.appdatapath,
                    DS4Windows.Global.appDataPpath, StringComparison.OrdinalIgnoreCase))
                {
                    // Already the folder a copy would go to.
                    MessageBox.Show($"{DS4Windows.ProductInfo.ProductName} cannot save its settings in {DS4Windows.Global.appdatapath}. Check that the folder is not read-only and that no other program is using Profiles.xml there. {DS4Windows.ProductInfo.ProductName} will now close.",
                        DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else if (MessageBox.Show("Cannot write at current location\nCopy Settings to appdata?", DS4Windows.ProductInfo.ProductName,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    bool copied = DS4Windows.UnwritableSettingsCopy.Run(
                        DS4Windows.Global.exedirpath, DS4Windows.Global.appDataPpath,
                        out string message);
                    MessageBox.Show(message, DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK,
                        copied ? MessageBoxImage.Information : MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show($"{DS4Windows.ProductInfo.ProductName} cannot edit settings here, This will now close",
                        DS4Windows.ProductInfo.ProductName);
                }

                skipSave = true;
                Current.Shutdown();
                return false;
            }

            return true;
        }

        private void CheckOptions(ArgumentParser parser)
        {
            if (parser.HasErrors)
            {
                runShutdown = false;
                exitApp = true;
                Current.Shutdown(1);
            }
            else if (parser.Driverinstall)
            {
                // Load DS4Windows config if it exists
                DS4Windows.Global.FindConfigLocation();
                bool readAppConfig = DS4Windows.Global.Load();
                if (readAppConfig)
                {
                    // Have app use selected culture
                    SetUICulture(DS4Windows.Global.UseLang);
                    DS4Windows.AppThemeChoice themeChoice = DS4Windows.Global.UseCurrentTheme;
                    ChangeTheme(DS4Windows.Global.UseCurrentTheme, false);
                }

                CreateBaseThread();
                DS4Forms.WelcomeDialog dialog = new DS4Forms.WelcomeDialog(true);
                dialog.ShowDialog();
                runShutdown = false;
                exitApp = true;
                Current.Shutdown();
            }
            else if (parser.ViiperDriverDiagnostic)
            {
                // Runs before the ControlService or any window exists. The
                // command only reads package/file trust state and writes its
                // diagnostic report; it cannot attach or release a controller.
                int diagnosticExitCode =
                    DS4Windows.ViiperDriverValidationCommand.Run();
                runShutdown = false;
                exitApp = true;
                Current.Shutdown(diagnosticExitCode);
            }
            else if (parser.ViiperInstallerPolicy)
            {
                // The bundled setup script asking what it is allowed to do.
                // Runs before the ControlService or any window exists, and
                // touches nothing except the file it is told to write (plus the
                // autostart entries, and only when explicitly asked).
                int policyExitCode =
                    DS4Windows.ViiperInstallerPolicyCommand.Run(
                        parser.ViiperInstallerPolicyArgs);
                runShutdown = false;
                exitApp = true;
                Current.Shutdown(policyExitCode);
            }
            else if (parser.ReenableDevice)
            {
                DS4Windows.DS4Devices.reEnableDevice(parser.DeviceInstanceId);
                runShutdown = false;
                exitApp = true;
                Current.Shutdown();
            }
            else if (parser.Command)
            {
                IntPtr hWndDS4WindowsForm = IntPtr.Zero;
                hWndDS4WindowsForm = FindWindow(ReadIPCClassNameMMF(), DS4Windows.ProductInfo.WindowTitle);
                if (hWndDS4WindowsForm != IntPtr.Zero)
                {
                    bool bDoSendMsg = true;
                    bool bWaitResultData = false;
                    bool bOwnsMutex = false;
                    Mutex ipcSingleTaskMutex = null;
                    EventWaitHandle ipcNotifyEvent = null;

                    COPYDATASTRUCT cds;
                    cds.lpData = IntPtr.Zero;

                    try
                    {
                        if (parser.CommandArgs.ToLower().StartsWith("query."))
                        {
                            // Query.device# (1..4) command returns a string result via memory mapped file. The cmd is sent to the background DS4Windows 
                            // process (via WM_COPYDATA wnd msg), then this client process waits for the availability of the result and prints it to console output pipe.
                            // Use mutex obj to make sure that concurrent client calls won't try to write and read the same MMF result file at the same time.
                            ipcSingleTaskMutex = new Mutex(false, DS4Windows.ProductInfo.IpcResultDataSingleTaskMutexName);
                            try
                            {
                                bOwnsMutex = ipcSingleTaskMutex.WaitOne(10000);
                            }
                            catch (AbandonedMutexException)
                            {
                                bOwnsMutex = true;
                            }

                            if (bOwnsMutex)
                            {
                                // This process owns the inter-process sync mutex obj. Let's proceed with creating the output MMF file and waiting for a result.
                                bWaitResultData = true;
                                CreateIPCResultDataMMF();
                                ipcNotifyEvent = new EventWaitHandle(false, EventResetMode.AutoReset, DS4Windows.ProductInfo.IpcResultDataReadyEventName);
                            }
                            else
                                // If the mtx failed then something must be seriously wrong. Cannot do anything in that case because MMF file may be modified by concurrent processes.
                                bDoSendMsg = false;
                        }

                        if (bDoSendMsg)
                        {
                            cds.dwData = IntPtr.Zero;
                            cds.cbData = parser.CommandArgs.Length;
                            cds.lpData = Marshal.StringToHGlobalAnsi(parser.CommandArgs);
                            SendMessage(hWndDS4WindowsForm, DS4Forms.MainWindow.WM_COPYDATA, IntPtr.Zero, ref cds);

                            if (bWaitResultData)
                                Console.WriteLine(WaitAndReadIPCResultDataMMF(ipcNotifyEvent));
                        }
                    }
                    finally
                    {
                        // Release the result MMF file in the client process before releasing the mtx and letting other client process to proceed with the same MMF file
                        if (ipcResultDataMMF != null) ipcResultDataMMF.Dispose();
                        ipcResultDataMMF = null;

                        // If this was "Query.xxx" cmdline client call then release the inter-process mutex and let other concurrent clients to proceed (if there are anyone waiting for the MMF result file)
                        if (bOwnsMutex && ipcSingleTaskMutex != null)
                            ipcSingleTaskMutex.ReleaseMutex();

                        if (cds.lpData != IntPtr.Zero)
                            Marshal.FreeHGlobal(cds.lpData);
                    }
                }

                runShutdown = false;
                exitApp = true;
                Current.Shutdown();
            }
        }

        private void CreateControlService(ArgumentParser parser)
        {
            controlThread = new Thread(() =>
            {
                rootHub = new DS4Windows.ControlService(parser);

                DS4Windows.Program.rootHub = rootHub;
                requestClient = new HttpClient();
                requestClient.DefaultRequestHeaders.Add("User-Agent", DS4Windows.ProductInfo.HttpUserAgent);
                collectTimer = new Timer(GarbageTask, null, 30000, 30000);

            });
            controlThread.Priority = ThreadPriority.Normal;
            controlThread.IsBackground = true;
            controlThread.Start();
            while (controlThread.IsAlive)
                Thread.SpinWait(500);
        }

        private void CreateBaseThread()
        {
            controlThread = new Thread(() =>
            {
                DS4Windows.Program.rootHub = rootHub;
                requestClient = new HttpClient();
                requestClient.DefaultRequestHeaders.Add("User-Agent", DS4Windows.ProductInfo.HttpUserAgent);
                collectTimer = new Timer(GarbageTask, null, 30000, 30000);
            });
            controlThread.Priority = ThreadPriority.Normal;
            controlThread.IsBackground = true;
            controlThread.Start();
            while (controlThread.IsAlive)
                Thread.SpinWait(500);
        }

        private void GarbageTask(object state)
        {
            GC.Collect(0, GCCollectionMode.Forced, false);
        }

        private void CreateTempWorkerThread()
        {
            testThread = new Thread(SingleAppComThread_DoWork);
            testThread.Priority = ThreadPriority.Lowest;
            testThread.IsBackground = true;
            testThread.Start();
        }

        private void SingleAppComThread_DoWork()
        {
            while (!exitComThread)
            {
                // check for a signal.
                if (threadComEvent.WaitOne())
                {
                    threadComEvent.Reset();
                    // The user tried to start another instance. We can't allow that,
                    // so bring the other instance back into view and enable that one.
                    // That form is created in another thread, so we need some thread sync magic.
                    if (!exitComThread)
                    {
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            MainWindow.Show();
                            MainWindow.WindowState = WindowState.Normal;
                        }));
                    }
                }
            }
        }

        public void CreateIPCClassNameMMF(IntPtr hWnd)
        {
            if (ipcClassNameMMF != null) return; // Already holding a handle to MMF file. No need to re-write the data

            try
            {
                StringBuilder wndClassNameStr = new StringBuilder(128);
                if (GetClassName(hWnd, wndClassNameStr, wndClassNameStr.Capacity) != 0 && wndClassNameStr.Length > 0)
                {
                    byte[] buffer = ASCIIEncoding.ASCII.GetBytes(wndClassNameStr.ToString());

                    ipcClassNameMMF = MemoryMappedFile.CreateNew(DS4Windows.ProductInfo.IpcClassNameMmfName, 128);
                    MemoryMappedViewAccessor ipcClassNameMMA_Now = ipcClassNameMMF.CreateViewAccessor(0, buffer.Length);
                    ipcClassNameMMA_Now.WriteArray(0, buffer, 0, buffer.Length);
                    ipcClassNameMMA_Now?.Dispose();
                    // The MMF file is alive as long this process holds the file handle open
                }
            }
            catch (Exception)
            {
                /* Eat all exceptions because errors here are not fatal for DS4Win */
            }
        }

        private string ReadIPCClassNameMMF()
        {
            MemoryMappedFile mmf = null;
            MemoryMappedViewAccessor mma = null;

            try
            {
                byte[] buffer = new byte[128];
                mmf = MemoryMappedFile.OpenExisting(DS4Windows.ProductInfo.IpcClassNameMmfName);
                mma = mmf.CreateViewAccessor(0, 128);
                mma.ReadArray(0, buffer, 0, buffer.Length);
                return ASCIIEncoding.ASCII.GetString(buffer);
            }
            catch (Exception)
            {
                // Eat all exceptions
            }
            finally
            {
                if (mma != null) mma.Dispose();
                if (mmf != null) mmf.Dispose();
            }

            return null;
        }

        private void CreateIPCResultDataMMF()
        {
            // Cmdline client process calls this to create the MMF file used in inter-process-communications. The background DS4Windows process 
            // uses WriteIPCResultDataMMF method to write a command result and the client process reads the result from the same MMF file.
            if (ipcResultDataMMF != null) return; // Already holding a handle to MMF file. No need to re-write the data

            try
            {
                ipcResultDataMMF = MemoryMappedFile.CreateNew(DS4Windows.ProductInfo.IpcResultDataMmfName, 256);
                // The MMF file is alive as long this process holds the file handle open
            }
            catch (Exception)
            {
                /* Eat all exceptions because errors here are not fatal for DS4Win */
            }
        }

        private string WaitAndReadIPCResultDataMMF(EventWaitHandle ipcNotifyEvent)
        {
            if (ipcResultDataMMF != null)
            {
                // Wait until the inter-process-communication (IPC) result data is available and read the result
                try
                {
                    // Wait max 10 secs and if the result is still not available then timeout and return "empty" result
                    if (ipcNotifyEvent == null || ipcNotifyEvent.WaitOne(10000))
                    {
                        int strNullCharIdx;
                        byte[] buffer = new byte[256];
                        // The result file, not the class-name file: that one is
                        // never created in this client process, so every
                        // "-command Query.*" used to print an empty line.
                        using MemoryMappedViewAccessor ipcResultDataMMA = ipcResultDataMMF.CreateViewAccessor(0, buffer.Length);
                        ipcResultDataMMA.ReadArray(0, buffer, 0, buffer.Length);
                        strNullCharIdx = Array.FindIndex(buffer, byteVal => byteVal == 0);
                        return ASCIIEncoding.ASCII.GetString(buffer, 0, (strNullCharIdx <= 1 ? 1 : strNullCharIdx));
                    }
                }
                catch (Exception)
                {
                    /* Eat all exceptions because errors here are not fatal for DS4Win */
                }
            }

            return String.Empty;
        }

        public void WriteIPCResultDataMMF(string dataStr)
        {
            // The background DS4Windows process calls this method to write out the result of "-command QueryProfile.device#" command.
            // The cmdline client process reads the result from the DS4Windows_IPCResultData.dat MMF file and sends the result to console output pipe.
            MemoryMappedFile mmf = null;
            MemoryMappedViewAccessor mma = null;
            EventWaitHandle ipcNotifyEvent = null;

            try
            {
                ipcNotifyEvent = EventWaitHandle.OpenExisting(DS4Windows.ProductInfo.IpcResultDataReadyEventName);

                byte[] buffer = ASCIIEncoding.ASCII.GetBytes(dataStr);
                mmf = MemoryMappedFile.OpenExisting(DS4Windows.ProductInfo.IpcResultDataMmfName);
                mma = mmf.CreateViewAccessor(0, 256);
                mma.WriteArray(0, buffer, 0, (buffer.Length >= 256 ? 256 : buffer.Length));
            }
            catch (Exception)
            {
                // Eat all exceptions
            }
            finally
            {
                if (mma != null) mma.Dispose();
                if (mmf != null) mmf.Dispose();

                if (ipcNotifyEvent != null) ipcNotifyEvent.Set();
            }
        }

        private void SetUICulture(string culture)
        {
            try
            {
                //CultureInfo ci = new CultureInfo("ja");
                CultureInfo ci = CultureInfo.GetCultureInfo(culture);
                // fixes the culture in threads
                CultureInfo.DefaultThreadCurrentCulture = ci;
                CultureInfo.DefaultThreadCurrentUICulture = ci;
                //DS4WinWPF.Properties.Resources.Culture = ci;
                Thread.CurrentThread.CurrentCulture = ci;
                Thread.CurrentThread.CurrentUICulture = ci;
            }
            catch (CultureNotFoundException) { /* Skip setting culture that we cannot set */ }
        }

        public void ChangeTheme(DS4Windows.AppThemeChoice themeChoice,
            bool fireChanged = true)
        {
            if (themeChoice == DS4Windows.AppThemeChoice.Default)
            {
                Application.Current.Resources.MergedDictionaries.Clear();

                // Attempt to switch theme based on currently selected Windows apps theme mode
                DS4Windows.AppThemeChoice implicitTheme = DS4Windows.Util.SystemAppsUsingDarkTheme() ?
                    DS4Windows.AppThemeChoice.Dark : DS4Windows.AppThemeChoice.Light;
                themeLocs.TryGetValue(implicitTheme, out string loc);
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary() { Source = new Uri(loc, uriKind: UriKind.Relative) });
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary()
                {
                    Source = new Uri("DS4Forms/Themes/BridgeShellStyles.xaml", UriKind.Relative)
                });

                if (fireChanged)
                {
                    ThemeChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            else if (themeLocs.TryGetValue(themeChoice, out string loc))
            {
                Application.Current.Resources.MergedDictionaries.Clear();
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary() { Source = new Uri(loc, uriKind: UriKind.Relative) });
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary()
                {
                    Source = new Uri("DS4Forms/Themes/BridgeShellStyles.xaml", UriKind.Relative)
                });

                if (fireChanged)
                {
                    ThemeChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private void Application_Exit(object sender, ExitEventArgs e)
        {
            if (runShutdown && Volatile.Read(ref cleanShutdownStarted) == 0)
            {
                logHolder?.Logger?.Info("Request App Shutdown");
                CleanShutdown();
            }
        }

        private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            DS4Windows.ViiperOutDevice.ShutdownInProgress = true;
            logHolder?.Logger?.Info($"User Session Ending ({e.ReasonSessionEnding})");
            CleanShutdown(budget: ShutdownBudget.SessionEnd);
        }

        // SessionEnding runs the shutdown and WPF then raises Exit, which ran it
        // a second time at every sign-out: the second ControlService.ShutDown
        // threw, and the crash notice appeared while Windows was signing out.
        private int cleanShutdownStarted;

        private void CleanShutdown(bool exitIfTimedOut = true,
            ShutdownBudget budget = null)
        {
            budget ??= ShutdownBudget.AppExit;
            if (runShutdown &&
                Interlocked.Exchange(ref cleanShutdownStarted, 1) == 0)
            {
                // Virtual pads are about to go; a stream that drops now is not
                // to be reopened.
                DS4Windows.ViiperOutDevice.ShutdownInProgress = true;
                bool shutdownTimedOut = false;
                // Phase timings (verbose logging only) for slow sign-outs.
                Stopwatch shutdownWatch = Stopwatch.StartNew();

                // First, while there is certainly time. This used to come after
                // the controllers and the backend, which can take longer than
                // Windows waits at sign-out, so the session's changes were lost.
                SaveSettingsForShutdown();
                DS4Windows.ControlService.StartupDiag(
                    $"Shutdown: settings saved after {shutdownWatch.ElapsedMilliseconds} ms");

                if (rootHub != null)
                {
                    Task shutdownTask = Task.Run(() =>
                    {
                        // A Stop already under way (the "-command shutdown" path
                        // starts one and closes at once; Stop then Exit) cleared
                        // running first, so ShutDown used to run alongside it.
                        Stopwatch pendingStop = Stopwatch.StartNew();
                        while (rootHub.inServiceTask &&
                            pendingStop.ElapsedMilliseconds < 5000)
                        {
                            Thread.Sleep(20);
                        }

                        if (rootHub.running)
                        {
                            rootHub.Stop(immediateUnplug: true);
                        }

                        rootHub.ShutDown();
                    });

                    bool finished;
                    try
                    {
                        finished = shutdownTask.Wait(budget.ServiceStop);
                    }
                    catch (AggregateException ex)
                    {
                        // The rest of the shutdown (backend stop decision,
                        // single-instance release, log flush) must still run.
                        logHolder?.Logger?.Error(
                            "Stopping the controller service failed during shutdown: " +
                            ex.GetBaseException());
                        finished = false;
                    }

                    if (!finished)
                    {
                        shutdownTimedOut = true;
                        try
                        {
                            if (!shutdownTask.IsFaulted)
                            {
                                logHolder?.Logger?.Warn("Timed out while stopping controller service during shutdown. Forcing process exit to avoid a stale single-instance lock.");
                            }

                            rootHub.PrepareAbort();
                        }
                        catch { }
                    }
                }

                DS4Windows.ControlService.StartupDiag(
                    $"Shutdown: controller service stopped after {shutdownWatch.ElapsedMilliseconds} ms (timedOut={shutdownTimedOut})");

                // Only now: rootHub.Stop unplugged every virtual pad, which is
                // what detached the usbip ports and removed the devices from
                // the backend. Stopping the backend before that point would
                // pull the USB-IP peer out from under a device that is still
                // attached. Skipped entirely when the teardown above timed out,
                // because then we do not know that it finished.
                if (!shutdownTimedOut && budget.StopsBackend)
                {
                    try
                    {
                        DS4Windows.ViiperSetupManager.StopOwnedBackendOnExit(
                            line => logHolder?.Logger?.Info(line));
                    }
                    catch (Exception ex)
                    {
                        logHolder?.Logger?.Warn(
                            "Could not stop the VIIPER backend on exit: " + ex.Message);
                    }
                }

                DS4Windows.ControlService.StartupDiag(
                    $"Shutdown: backend handled after {shutdownWatch.ElapsedMilliseconds} ms");

                // Reset timer
                DS4Windows.Util.timeEndPeriod(1);

                exitComThread = true;
                if (threadComEvent != null)
                {
                    threadComEvent.Set();  // signal the other instance.
                    if (testThread != null && !testThread.Join(budget.SingleInstanceThread))
                    {
                        shutdownTimedOut = true;
                        logHolder?.Logger?.Warn("Timed out waiting for single-instance worker thread to exit.");
                    }
                    threadComEvent.Close();
                }

                // The named single-instance event is gone only now. A queued
                // restart may start its replacement from here and no earlier:
                // starting it while the event was still open is issue #12, in
                // which the replacement saw us as the running instance, exited,
                // and left the user with nothing (and, once the backend became
                // ours to stop, with no backend either).
                DS4Windows.PendingApplicationRestart.Current
                    .MarkSingleInstanceReleased();
                LaunchPendingRestart();

                if (ipcClassNameMMF != null) ipcClassNameMMF.Dispose();
                installerAppMutex?.Dispose();

                LogManager.Flush();
                LogManager.Shutdown();

                if (shutdownTimedOut && exitIfTimedOut)
                {
                    Environment.Exit(0);
                }
            }
        }

        // A failed save must not stop the controllers and virtual pads from
        // being released.
        private void SaveSettingsForShutdown()
        {
            if (skipSave)
            {
                return;
            }

            try
            {
                // A crash can bring us here on another thread.
                if (Dispatcher.CheckAccess())
                {
                    (MainWindow as DS4Forms.MainWindow)?.SavePendingQuickSettings();
                }
            }
            catch (Exception ex)
            {
                logHolder?.Logger?.Error(
                    "Could not save the last quick settings on exit: " + ex);
            }

            try
            {
                DS4Windows.Global.Save();
            }
            catch (Exception ex)
            {
                logHolder?.Logger?.Error("Could not save settings on exit: " + ex);
            }
        }

        private void LaunchPendingRestart()
        {
            try
            {
                DS4Windows.PendingApplicationRestart.Current.Launch(
                    path => Process.Start(new ProcessStartInfo
                    {
                        FileName = path,
                        UseShellExecute = true,
                    }),
                    line => logHolder?.Logger?.Info(line));
            }
            catch (Exception ex)
            {
                logHolder?.Logger?.Warn(
                    "Could not restart after VIIPER setup: " + ex.Message);
            }
        }
    }
}
