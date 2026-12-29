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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using System.Windows.Interop;
using System.Diagnostics;
using System.IO;
using System.Management;
using NonFormTimer = System.Timers.Timer;
using System.Runtime.InteropServices;
using System.ComponentModel;
using HttpProgress;
using System.Windows.Threading;
using System.Xml;

using DS4WinWPF.DS4Forms.ViewModels;
using DS4Windows;
using DS4WinWPF.DS4Control;
using DS4WinWPF.Translations;
using H.NotifyIcon.Core;

namespace DS4WinWPF.DS4Forms
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    [System.Security.SuppressUnmanagedCodeSecurity]
    public partial class MainWindow : Window
    {
        private const int DEFAULT_PROFILE_EDITOR_WIDTH = 1280;
        private const int DEFAULT_PROFILE_EDITOR_HEIGHT = 780;

        private const int POWER_RESUME = 7;
        // PBT_APMRESUMEAUTOMATIC: sent on every resume, including a wake with no
        // keyboard or mouse input (Wake-on-LAN, a wake timer, Steam Link), where
        // POWER_RESUME never comes. The service used to stay stopped then.
        private const int POWER_RESUME_AUTOMATIC = 18;
        private const int POWER_SUSPEND = 4;

        private MainWindowsViewModel mainWinVM;
        private StatusLogMsg lastLogMsg = new StatusLogMsg();
        private ProfileList profileListHolder = new ProfileList();
        private ListCollectionView profilesCollectionView;
        private LogViewModel logvm;
        private ControllerListViewModel conLvViewModel;
        private TrayIconViewModel trayIconVM;
        private SettingsViewModel settingsWrapVM;
        private IntPtr regHandle = new IntPtr();
        private bool showAppInTaskbar = false;
        private ManagementEventWatcher managementEvWatcher;
        private bool wasrunning = false;
        private AutoProfileHolder autoProfileHolder;
        private NonFormTimer hotkeysTimer;
        private NonFormTimer autoProfilesTimer;
        private AutoProfileChecker autoprofileChecker;
        private ProfileEditor editor;
        private ControllerTesterWindow controllerTesterWindow;
        private bool profileEditorLoading;
        private int profileEditorReturnTabIndex = -1;
        private bool profileEditorNavigationChanging;
        private readonly HashSet<int> overviewDirtyControllerIndices = new();
        private readonly QuickSaveFailures overviewSaveFailures = new();
        private int profileEditorPageIndex = 1;
        private DispatcherTimer overviewProfileSaveTimer;
        private DispatcherTimer overviewStatusRefreshTimer;
        private NativePs5SetupViewModel nativePs5SetupVM;
        private readonly ViiperBackendUpdateNoticeViewModel backendUpdateNotice =
            new ViiperBackendUpdateNoticeViewModel();
        private int nativePs5RefreshRunning;
        private bool preserveSize = true;
        private Size oldSize;
        private bool contextclose;
        private bool startMinimized;

        public ProfileList ProfileListHolder { get => profileListHolder; }

        public bool IsInitialShow { get; set; }

        // No RealTime: it needs administrator rights, which Thrum does not run
        // with (decisions #1 and #9), and the option only produced a message
        // saying so. A saved RealTime (index 3) is read as High.
        public static List<ProcessPriorityClass> ProcessPriorityClasses =
        [
            ProcessPriorityClass.Normal, ProcessPriorityClass.AboveNormal,
            ProcessPriorityClass.High
        ];

        public static ProcessPriorityClass PriorityForSetting(int index) =>
            ProcessPriorityClasses[Math.Clamp(index, 0, ProcessPriorityClasses.Count - 1)];

        public MainWindow(ArgumentParser parser)
        {
            InitializeComponent();
            // The -command client finds this window by title, so the title has
            // to come from the same constant the client searches with. XAML
            // deliberately declares no Title, so this is its only source.
            Title = ProductInfo.WindowTitle;
            profileEditorReturnTabIndex = mainTabCon.Items.IndexOf(profilesTab);

            mainWinVM = new MainWindowsViewModel();
            DataContext = mainWinVM;
            mainWinVM.ProfileEditorNavigationIndexChanged += MainWinVM_ProfileEditorNavigationIndexChanged;
            mainWinVM.QuickProfileSettingChanged += MainWinVM_QuickProfileSettingChanged;
            mainWinVM.OutputControllerChosen += MainWinVM_OutputControllerChosen;
            mainWinVM.SelectedControllerChanged += MainWinVM_SelectedControllerChanged;

            overviewProfileSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(420),
            };
            overviewProfileSaveTimer.Tick += OverviewProfileSaveTimer_Tick;

            overviewStatusRefreshTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250),
            };
            overviewStatusRefreshTimer.Tick += (sender, e) =>
                mainWinVM.RefreshRuntimeState(App.rootHub);
            overviewStatusRefreshTimer.Start();

            App root = Application.Current as App;
            settingsWrapVM = new SettingsViewModel();
            settingsTab.DataContext = settingsWrapVM;
            nativePs5SetupVM = new NativePs5SetupViewModel(
                settingsWrapVM.ViiperDriverStatus);
            nativePs5Sheet.DataContext = nativePs5SetupVM;
            backendUpdateBanner.DataContext = backendUpdateNotice;
            mainWinVM.NativePs5.PropertyChanged += NativePs5_PropertyChanged;
            ViiperSetupManager.InstallerFinished += ViiperSetupManager_InstallerFinished;
            ViiperSetupManager.ConfirmRestart = CloseEditorBeforeRestart;
            RefreshViiperStatusText();
            logvm = new LogViewModel(App.rootHub);
            //logListView.ItemsSource = logvm.LogItems;
            logTab.DataContext = logvm;
            lastMsgLb.DataContext = lastLogMsg;
            ProcessPriorityComboBox.ItemsSource = ProcessPriorityClasses;

            profileListHolder.Refresh();
            profilesCollectionView = new ListCollectionView(profileListHolder.ProfileListCol)
            {
                Filter = ProfileMatchesSearch,
            };
            profilesListBox.ItemsSource = profilesCollectionView;

            StartStopBtn.Content = App.rootHub.running ? Translations.Strings.StopText :
                Translations.Strings.StartText;

            conLvViewModel = new ControllerListViewModel(App.rootHub, profileListHolder);
            mainWinVM.ControllerCol = conLvViewModel.ControllerCol;
            controllerLV.DataContext = conLvViewModel;
            controllerLV.ItemsSource = conLvViewModel.ControllerCol;
            mainWinVM.SelectedController = conLvViewModel.ControllerCol.FirstOrDefault();
            audioHapticsControl.SetDevice(mainWinVM.SelectedController?.DevIndex ?? -1);
            triggerLabControl.SetDevice(mainWinVM.SelectedController?.DevIndex ?? -1);
            ChangeControllerPanel();

            // Sort device by input slot number
            CollectionView view = (CollectionView)CollectionViewSource.GetDefaultView(controllerLV.ItemsSource);
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new SortDescription("DevIndex", ListSortDirection.Ascending));
            view.Refresh();

            trayIconVM = new TrayIconViewModel(App.rootHub, profileListHolder);

            // Need to define before calling TaskbarIcon.ForceCreate
            notifyIcon.DataContext = trayIconVM;
            notifyIcon.CustomName = Global.exelocation;

            // Remove TaskbarIcon from visual tree so Loaded and Unloaded events
            // are not fired for TaskbarIcon instance. Ignores early Dispose calls
            // when scaling changes or an RDP session is activated
            var parent = VisualTreeHelper.GetParent(notifyIcon) as Panel;
            if (parent != null)
            {
                parent.Children.Remove(notifyIcon);
                // Since Loaded event will not get fired from Window, need to
                // create the tray icon explicitly here
                try
                {
                    // Loaded event handler has enablesEfficiencyMode default to false so
                    // do the same here
                    notifyIcon.ForceCreate(enablesEfficiencyMode: false);
                }
                catch (Exception)
                {
                    // Ignore exception
                }
            }

            startMinimized = Global.StartMinimized || parser.Mini;

            noContLb.Content = string.Format(Strings.NoControllersConnected,
                ControlService.CURRENT_DS4_CONTROLLER_LIMIT);

            autoProfileHolder = autoProfControl.AutoProfileHolder;
            autoProfControl.SetupDataContext(profileListHolder);

            autoprofileChecker = new AutoProfileChecker(autoProfileHolder);

            slotManControl.SetupDataContext(controlService: App.rootHub,
                App.rootHub.OutputslotMan);
            diagnosticsControl.SetupDataContext(App.rootHub);

            SetupEvents();
            foreach (CompositeDeviceModel controller in conLvViewModel.ControllerCol)
            {
                PrepareControllerItem(controller);
            }

            // Don't tie timers to main thread
            Thread timerThread = new Thread(() =>
            {
                hotkeysTimer = new NonFormTimer();
                hotkeysTimer.Interval = 20;
                hotkeysTimer.AutoReset = false;

                autoProfilesTimer = new NonFormTimer();
                autoProfilesTimer.Interval = 1000;
                autoProfilesTimer.AutoReset = false;
            });
            timerThread.IsBackground = true;
            timerThread.Priority = ThreadPriority.Lowest;
            timerThread.Start();
            // Wait for thread tasks to finish before continuing
            timerThread.Join();
        }

        public void LateChecks(ArgumentParser parser)
        {
            ControlService.StartupDiag($"MainWindow.LateChecks scheduled stopArg={parser.Stop}");
            Task tempTask = Task.Run(() =>
            {
                ControlService.StartupDiag("MainWindow.LateChecks task begin");
                ControlService.StartupDiag("MainWindow.CheckDrivers begin");
                mainWinVM.CheckDrivers();
                ControlService.StartupDiag("MainWindow.CheckDrivers end");
                if (!parser.Stop)
                {
                    Dispatcher.BeginInvoke((Action)(() =>
                    {
                        StartStopBtn.IsEnabled = false;
                    }));
                    Thread.Sleep(1000);
                    ControlService.StartupDiag("rootHub.Start begin from LateChecks");
                    App.rootHub.Start();
                    ControlService.StartupDiag("rootHub.Start end from LateChecks");
                    //root.rootHubtest.Start();
                }
                ControlService.StartupDiag("MainWindow.LateChecks task end");
            });

            // Log exceptions that might occur
            Util.LogAssistBackgroundTask(tempTask);
#if !BETA_VERSION
            tempTask = Task.Delay(100).ContinueWith(_ =>
            {
                int checkwhen = Global.CheckWhen;
                if (checkwhen > 0 && DateTime.Now >= Global.LastChecked + TimeSpan.FromHours(checkwhen))
                {
                    try
                    {
                        // A release the person chose to skip is not offered
                        // again by this unsolicited check; the manual Check
                        // for updates button still shows it.
                        if (Changelog.CheckNewerReleaseExists(out string releaseTag, false) &&
                            !ReleaseChannelPolicy.IsSkippedRelease(releaseTag, Global.LastVersionChecked))
                        {
                            DisplayUpdaterWindow(releaseTag);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Nobody asked for this check, so its failure is a log
                        // line, not a dialog. The modal that used to open here
                        // ("Failed to retrieve latest version") blocked the
                        // window from closing on every offline start (#97).
                        // The manual Check for updates button keeps its dialog:
                        // there the person is waiting for an answer.
                        AppLogger.LogToGui(
                            "Update check could not reach the release feed: " +
                            ex.GetBaseException().Message +
                            ". Treating this build as up to date until the next check.",
                            false);
                    }

                    Global.LastChecked = DateTime.Now;
                }

                // Check if main window closing was requested from app update.
                // Quit task early
                //if (contextclose)
                //{
                //    return;
                //}
            });
#endif
            Util.LogAssistBackgroundTask(tempTask);
        }

        /// <summary>
        /// Tells the user a newer release exists and offers to open the
        /// releases page in their browser.
        /// </summary>
        /// <remarks>
        /// This used to download DS4Updater.exe and hand the running install
        /// over to it. That pipeline was removed rather than repointed:
        /// DS4Updater installs DS4Windows, so a user who accepted an update
        /// would have had this product replaced by the one it was forked from.
        /// Until this product ships an updater of its own, an available update
        /// opens a web page and does nothing else - no download, no elevated
        /// copy, no process launch.
        /// </remarks>
        private void DisplayUpdaterWindow(string version)
        {
            MessageBoxResult result = MessageBoxResult.No;
            Dispatcher.Invoke(() =>
            {
                var updaterWin = new UpdaterWindow(version);
                updaterWin.ShowDialog();
                result = updaterWin.Result;
            });

            if (result == MessageBoxResult.Yes)
            {
                Dispatcher.Invoke(() =>
                {
                    Util.StartProcessHelper(ProductInfo.ReleasesPageUri);
                });
            }
        }

        private void TrayIconVM_RequestMinimize(object sender, EventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        private void TrayIconVM_ProfileSelected(TrayIconViewModel sender,
            ControllerHolder item, string profile)
        {
            FindController(item.Index)?.SwitchProfile(profile);
        }

        /// <summary>
        /// The controller in a slot, or null. Several places used the slot number
        /// as a position in the controller list, which is another controller as
        /// soon as a lower slot is empty.
        /// </summary>
        private CompositeDeviceModel FindController(int slot) =>
            conLvViewModel.SnapshotControllers()
                .FirstOrDefault(controller => controller.DevIndex == slot);

        private void ShowNotification(object sender, DS4Windows.DebugEventArgs e)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {

                if (!IsActive && (Global.Notifications == 2 ||
                    (Global.Notifications == 1 && e.Warning)))
                {
                    ShowTrayNotification(e.Data, !e.Warning ? H.NotifyIcon.Core.NotificationIcon.Info :
                        H.NotifyIcon.Core.NotificationIcon.Warning);
                }
            }));
        }

        // The tray icon can be missing, for example while Explorer restarts. An
        // exception here would end the app.
        private void ShowTrayNotification(string message, H.NotifyIcon.Core.NotificationIcon icon)
        {
            if (notifyIcon.IsCreated)
            {
                try
                {
                    notifyIcon.ShowNotification(TrayIconViewModel.ballonTitle, message, icon);
                }
                catch (System.InvalidOperationException)
                {
                    // Ignore
                }
            }
        }

        private void SetupEvents()
        {
            App root = Application.Current as App;
            App.rootHub.ServiceStarted += ControlServiceStarted;
            App.rootHub.RunningChanged += ControlServiceChanged;
            App.rootHub.PreServiceStop += PrepareForServiceStop;
            App.rootHub.OutputslotMan.SlotAssigned += OutputSlot_RuntimeChanged;
            App.rootHub.OutputslotMan.SlotUnassigned += OutputSlot_RuntimeChanged;
            DS4Devices.DeferredSonyArrivalRescanOwed += QueueOwedDeferredSonyArrivalRescan;
            //root.rootHubtest.RunningChanged += ControlServiceChanged;
            conLvViewModel.ControllerCol.CollectionChanged += ControllerCol_CollectionChanged;
            AppLogger.TrayIconLog += ShowNotification;
            AppLogger.GuiLog += UpdateLastStatusMessage;
            logvm.LogItems.CollectionChanged += LogItems_CollectionChanged;
            App.rootHub.Debug += UpdateLastStatusMessage;
            trayIconVM.RequestShutdown += TrayIconVM_RequestShutdown;
            trayIconVM.ProfileSelected += TrayIconVM_ProfileSelected;
            trayIconVM.RequestMinimize += TrayIconVM_RequestMinimize;
            trayIconVM.RequestOpen += TrayIconVM_RequestOpen;
            trayIconVM.RequestServiceChange += TrayIconVM_RequestServiceChange;
            settingsWrapVM.IconChoiceIndexChanged += SettingsWrapVM_IconChoiceIndexChanged;
            settingsWrapVM.AppChoiceIndexChanged += SettingsWrapVM_AppChoiceIndexChanged;

            autoProfControl.AutoDebugChanged += AutoProfControl_AutoDebugChanged;
            autoprofileChecker.RequestServiceChange += AutoprofileChecker_RequestServiceChange;
            autoProfileHolder.AutoProfileColl.CollectionChanged += AutoProfileColl_CollectionChanged;
            //autoProfControl.AutoProfVM.AutoProfileSystemChange += AutoProfVM_AutoProfileSystemChange;
            mainWinVM.FullTabsEnabledChanged += MainWinVM_FullTabsEnabledChanged;

            bool wmiConnected = false;
            WqlEventQuery q = new WqlEventQuery();
            ManagementScope scope = new ManagementScope("root\\CIMV2");
            q.EventClassName = "Win32_PowerManagementEvent";

            try
            {
                scope.Connect();
            }
            catch (COMException) { }
            catch (ManagementException) { }

            if (scope.IsConnected)
            {
                wmiConnected = true;
                managementEvWatcher = new ManagementEventWatcher(scope, q);
                managementEvWatcher.EventArrived += PowerEventArrive;
                try
                {
                    managementEvWatcher.Start();
                }
                catch (ManagementException) { wmiConnected = false; }
                catch (COMException) { wmiConnected = false; }
            }

            if (!wmiConnected)
            {
                AppLogger.LogToGui(@"Could not connect to Windows Management Instrumentation service.
Suspend support not enabled.", true);
            }
        }

        private void SettingsWrapVM_AppChoiceIndexChanged(object sender, EventArgs e)
        {
            AppThemeChoice choice = Global.UseCurrentTheme;
            App current = App.Current as App;
            current.ChangeTheme(choice);
            trayIconVM.PopulateContextMenu();
        }

        private void SettingsWrapVM_IconChoiceIndexChanged(object sender, EventArgs e)
        {
            trayIconVM.IconSource = Global.iconChoiceResources[Global.UseIconChoice];
        }

        private void MainWinVM_FullTabsEnabledChanged(object sender, EventArgs e)
        {
            settingsWrapVM.ViewEnabled = mainWinVM.FullTabsEnabled;

            // Trigger Lab is the one page that stays enabled with nothing
            // connected, so that its data-folder preset library remains
            // reachable. Nothing else re-runs its gating when the service
            // starts or stops, so it would keep showing the previous state.
            triggerLabControl?.RefreshSettings();
        }

        private void TrayIconVM_RequestServiceChange(object sender, EventArgs e)
        {
            ChangeService();
        }

        private void LogItems_CollectionChanged(object sender,
            System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
            {
                LogCategory? addedCategory = e.NewItems?.Count > 0 &&
                    e.NewItems[0] is LogItem item
                        ? item.Category
                        : null;
                int bufferGeneration = logvm.BufferGeneration;
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (addedCategory.HasValue)
                    {
                        logvm.NoteCategoryPresent(addedCategory.Value,
                            bufferGeneration);
                    }

                    int count = logListView.Items.Count;
                    if (count > 0)
                    {
                        logListView.ScrollIntoView(logListView.Items[count - 1]);
                    }
                }));
            }
        }

        private void ControlServiceStarted(object sender, EventArgs e)
        {
            if (Global.SwipeProfiles)
            {
                ChangeHotkeysStatus(true);
            }

            CheckAutoProfileStatus();

            // For a controller that arrived while the service was stopping.
            QueueOwedDeferredSonyArrivalRescan();

            if (!HasManagedInputController())
            {
                StartBoundedHotplugRecovery();
            }
        }

        private void AutoprofileChecker_RequestServiceChange(AutoProfileChecker sender, bool state)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                ChangeService();
            }));
        }

        private void AutoProfVM_AutoProfileSystemChange(AutoProfilesViewModel sender, bool state)
        {
            if (state)
            {
                ChangeAutoProfilesStatus(true);
                autoProfileHolder.AutoProfileColl.CollectionChanged += AutoProfileColl_CollectionChanged;
            }
            else
            {
                ChangeAutoProfilesStatus(false);
                autoProfileHolder.AutoProfileColl.CollectionChanged -= AutoProfileColl_CollectionChanged;
            }
        }

        private void AutoProfileColl_CollectionChanged(object sender,
            System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            CheckAutoProfileStatus();
        }

        private void AutoProfControl_AutoDebugChanged(object sender, EventArgs e)
        {
            autoprofileChecker.AutoProfileDebugLogLevel = autoProfControl.AutoDebug == true ? 1 : 0;
        }

        private void PowerEventArrive(object sender, EventArrivedEventArgs e)
        {
            short evType = Convert.ToInt16(e.NewEvent.GetPropertyValue("EventType"));
            switch (evType)
            {
                // Wakeup from Suspend
                case POWER_RESUME:
                case POWER_RESUME_AUTOMATIC:
                    {
                        DS4LightBar.shuttingdown = false;
                        App.rootHub.suspending = false;

                        if (wasrunning)
                        {
                            wasrunning = false;
                            Dispatcher.Invoke(() =>
                            {
                                StartStopBtn.IsEnabled = false;
                            });

                            Program.rootHub.LogDebug(DS4WinWPF.Translations.Strings.WakeupFromSuspend);
                            //Program.rootHub.LogDebug($"{Thread.CurrentThread.ManagedThreadId}");

                            //Thread.Sleep(60000);
                            //App.rootHub.Start();

                            //Task startupTask = Task.Run(() =>
                            Task startupTask = Task.Delay(5000).ContinueWith(t =>
                            {
                                // The user may have pressed Start in the meantime.
                                if (!App.rootHub.running)
                                {
                                    App.rootHub.Start();
                                }
                            });

                            // Log exceptions that might occur
                            Util.LogAssistBackgroundTask(startupTask);
                        }
                    }

                    break;
                // Entering Suspend
                case POWER_SUSPEND:
                    {
                        DS4LightBar.shuttingdown = true;
                        Program.rootHub.suspending = true;

                        if (App.rootHub.running)
                        {
                            //Dispatcher.Invoke(() =>
                            //{
                            //    StartStopBtn.IsEnabled = false;
                            //});

                            App.rootHub.Stop(immediateUnplug: true);
                            wasrunning = true;

                            Thread.Sleep(1000);
                        }
                    }

                    break;

                default: break;
            }
        }

        private void ChangeHotkeysStatus(bool state)
        {
            if (state)
            {
                hotkeysTimer.Elapsed += HotkeysTimer_Elapsed;
                hotkeysTimer.Start();
            }
            else
            {
                hotkeysTimer.Stop();
                hotkeysTimer.Elapsed -= HotkeysTimer_Elapsed;
            }
        }

        private void HotkeysTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            hotkeysTimer.Stop();

            // System.Timers drops exceptions from Elapsed, so one throw used to
            // end swipe profile switching for the session with no trace.
            try
            {
                CheckSwipeProfiles();
            }
            catch (Exception ex)
            {
                LogTimerFailureOnce("Touchpad swipe profile check", ex);
            }
            finally
            {
                hotkeysTimer.Start();
            }
        }

        private readonly HashSet<string> loggedTimerFailures = new HashSet<string>();

        private void LogTimerFailureOnce(string what, Exception ex)
        {
            string key = what + "|" + ex.GetType().FullName + "|" + ex.Message;
            lock (loggedTimerFailures)
            {
                if (!loggedTimerFailures.Add(key))
                {
                    return;
                }
            }

            NLog.LogManager.GetLogger("Timers").Error($"{what} failed: {ex}");
            AppLogger.LogToGui($"{what} failed and will keep running: {ex.GetType().Name}: {ex.Message}", true);
        }

        private void CheckSwipeProfiles()
        {
            if (Global.SwipeProfiles)
            {
                foreach (CompositeDeviceModel item in conLvViewModel.SnapshotControllers())
                //for (int i = 0; i < 4; i++)
                {
                    string slide = App.rootHub.TouchpadSlide(item.DevIndex);
                    if (slide == "left")
                    {
                        //int ind = i;
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            SwipeToProfile(item, forward: false);
                        }));
                    }
                    else if (slide == "right")
                    {
                        //int ind = i;
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            SwipeToProfile(item, forward: true);
                        }));
                    }

                    if (slide.Contains("t"))
                    {
                        //int ind = i;
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            string temp = string.Format(Properties.Resources.UsingProfile, (item.DevIndex + 1).ToString(), item.SelectedProfile, $"{item.Device.Battery}");
                            ShowHotkeyNotification(temp);
                        }));
                    }
                }
            }
        }

        private void SwipeToProfile(CompositeDeviceModel item, bool forward)
        {
            int index = ComputeSwipeProfileIndex(item, forward);
            if (index >= 0 && index < item.ProfileListCol.Count)
            {
                item.SwitchProfile(item.ProfileListCol[index].Name);
            }
        }

        /// <summary>
        /// Determines which profile index a two-finger touchpad swipe should move to,
        /// honouring the user-configured swipe profile allow-list.
        /// When the allow-list is empty (or none of its entries currently exist), the
        /// swipe cycles through every available profile, preserving legacy behaviour.
        /// </summary>
        /// <param name="item">The controller whose profile is being switched.</param>
        /// <param name="forward">True for a right swipe (next), false for a left swipe (previous).</param>
        /// <returns>The index within <see cref="CompositeDeviceModel.ProfileListCol"/> to select.</returns>
        private int ComputeSwipeProfileIndex(CompositeDeviceModel item, bool forward)
        {
            var profiles = item.ProfileListCol;
            int count = profiles.Count;
            if (count == 0)
            {
                return item.SelectedIndex;
            }

            List<string> allowList = Global.SwipeProfileList;
            List<int> allowedIndices = new List<int>();
            if (allowList != null && allowList.Count > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (allowList.Contains(profiles[i].Name))
                    {
                        allowedIndices.Add(i);
                    }
                }
            }

            // No usable allow-list configured -> fall back to cycling through everything.
            if (allowedIndices.Count == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    allowedIndices.Add(i);
                }
            }

            int current = item.SelectedIndex;
            int pos = allowedIndices.IndexOf(current);
            if (pos < 0)
            {
                // Currently selected profile is not part of the allow-list. Move to
                // the nearest allowed profile in the swipe direction, wrapping around
                // if there is none further along. allowedIndices is in ascending order.
                if (forward)
                {
                    foreach (int idx in allowedIndices)
                    {
                        if (idx > current)
                        {
                            return idx;
                        }
                    }
                    return allowedIndices[0];
                }
                else
                {
                    for (int k = allowedIndices.Count - 1; k >= 0; k--)
                    {
                        if (allowedIndices[k] < current)
                        {
                            return allowedIndices[k];
                        }
                    }
                    return allowedIndices[allowedIndices.Count - 1];
                }
            }

            if (forward)
            {
                pos = (pos + 1) % allowedIndices.Count;
            }
            else
            {
                pos = (pos - 1 + allowedIndices.Count) % allowedIndices.Count;
            }

            return allowedIndices[pos];
        }

        private void ConfigSwipeProfilesBtn_Click(object sender, RoutedEventArgs e)
        {
            SwipeProfilesEditor dialog = new SwipeProfilesEditor(profileListHolder, Global.SwipeProfileList)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                Global.SwipeProfileList = dialog.SelectedProfiles;
                Global.Save();
            }
        }

        private void ShowHotkeyNotification(string message)
        {
            if (!IsActive && (Global.Notifications == 2))
            {
                ShowTrayNotification(message, H.NotifyIcon.Core.NotificationIcon.Info);
            }
        }

        private void PrepareForServiceStop(object sender, EventArgs e)
        {
            CancelBoundedHotplugRecovery();

            Dispatcher.BeginInvoke((Action)(() =>
            {
                trayIconVM.ClearContextMenu();
            }));

            ChangeHotkeysStatus(false);
        }

        private void TrayIconVM_RequestOpen(object sender, EventArgs e)
        {
            if (!showAppInTaskbar)
            {
                Show();
            }

            WindowState = WindowState.Normal;
        }

        private void TrayIconVM_RequestShutdown(object sender, EventArgs e)
        {
            contextclose = true;
            ShowWindowForUnsavedChanges();
            this.Close();
        }

        /// <summary>
        /// Closing asks about unsaved changes. A window cannot be shown while it
        /// is closing, so it comes back first.
        /// </summary>
        private void ShowWindowForUnsavedChanges()
        {
            if (editor?.HasUnsavedChanges == true &&
                (!IsVisible || WindowState == WindowState.Minimized))
            {
                TrayIconVM_RequestOpen(this, EventArgs.Empty);
                Activate();
            }
        }

        /// <returns>False when the person chose to stay in the editor.</returns>
        private bool CloseEditorBeforeRestart()
        {
            ShowWindowForUnsavedChanges();
            return editor == null || editor.TryClose();
        }

        private void UpdateLastStatusMessage(object sender, DS4Windows.DebugEventArgs e)
        {
            lastLogMsg.Message = e.Data;
            lastLogMsg.Warning = e.Warning;
        }

        private void ChangeControllerPanel()
        {
            if (conLvViewModel.ControllerCol.Count == 0)
            {
                controllerLV.Visibility = Visibility.Hidden;
                noContLb.Visibility = Visibility.Visible;
            }
            else
            {
                controllerLV.Visibility = Visibility.Visible;
                noContLb.Visibility = Visibility.Hidden;
            }
        }

        private void ChangeAutoProfilesStatus(bool state)
        {
            if (state)
            {
                autoProfilesTimer.Elapsed += AutoProfilesTimer_Elapsed;
                autoProfilesTimer.Start();
                autoprofileChecker.Running = true;
            }
            else
            {
                autoProfilesTimer.Stop();
                autoProfilesTimer.Elapsed -= AutoProfilesTimer_Elapsed;
                autoprofileChecker.Running = false;
            }
        }

        private void CheckAutoProfileStatus()
        {
            int pathCount = autoProfileHolder.AutoProfileColl.Count;
            bool timerEnabled = autoprofileChecker.Running;
            if (pathCount > 0 && !timerEnabled)
            {
                ChangeAutoProfilesStatus(true);
            }
            else if (pathCount == 0 && timerEnabled)
            {
                ChangeAutoProfilesStatus(false);
            }
        }

        private void AutoProfilesTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            autoProfilesTimer.Stop();
            //Console.WriteLine("Event triggered");
            // System.Timers drops exceptions from Elapsed, and the restart below
            // was skipped, so one exception (a rule deleted mid-check, a profile
            // that fails to load) stopped auto profiles for the session.
            try
            {
                autoprofileChecker.Process();
            }
            catch (Exception ex)
            {
                LogTimerFailureOnce("Auto profile check", ex);
            }
            finally
            {
                if (autoprofileChecker.Running)
                {
                    autoProfilesTimer.Start();
                }
            }
        }

        private void ControllerCol_CollectionChanged(object sender,
            System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null && e.NewItems.Count > 0)
            {
                CancelBoundedHotplugRecovery();
            }
            else if (App.rootHub.running && !HasManagedInputController())
            {
                StartBoundedHotplugRecovery();
            }

            Dispatcher.BeginInvoke((Action)(() =>
            {
                ChangeControllerPanel();
                if (mainWinVM.SelectedController == null ||
                    !conLvViewModel.ControllerCol.Contains(mainWinVM.SelectedController))
                {
                    mainWinVM.SelectedController = conLvViewModel.ControllerCol.FirstOrDefault();
                }

                System.Collections.IList newitems = e.NewItems;
                if (newitems != null)
                {
                    foreach (CompositeDeviceModel item in newitems)
                    {
                        PrepareControllerItem(item);
                        //item.LightContext.Items.Add(new MenuItem() { Header = "Use Profile Color", IsChecked = !item.UseCustomColor });
                        //item.LightContext.Items.Add(new MenuItem() { Header = "Use Custom Color", IsChecked = item.UseCustomColor });
                    }
                }

                if (App.rootHub.running)
                    trayIconVM.PopulateContextMenu();
            }));
        }

        private void PrepareControllerItem(CompositeDeviceModel item)
        {
            item.LightContext = new ContextMenu();
            item.AddLightContextItems();
            item.Device.SyncChange += DS4Device_SyncChange;
            item.RequestColorPicker += Item_RequestColorPicker;
            item.ProfileSwitching += Item_ProfileSwitching;
            item.ProfileSwitched += Item_ProfileSwitched;
        }

        private void Item_ProfileSwitching(object sender, EventArgs e)
        {
            // Quick edits still waiting for the save timer belong to the profile
            // that is about to be replaced.
            FinishOverviewQuickSettings((sender as CompositeDeviceModel).DevIndex);
        }

        private void Item_ProfileSwitched(object sender, EventArgs e)
        {
            mainWinVM.RefreshRuntimeState(App.rootHub);
            trayIconVM.PopulateContextMenu();
        }

        private void Item_RequestColorPicker(CompositeDeviceModel sender)
        {
            ColorPickerWindow dialog = new ColorPickerWindow();
            dialog.Owner = this;
            dialog.SelectedColor = sender.CustomLightColor;
            dialog.ColorChanged += (sender2, color) =>
            {
                sender.UpdateCustomLightColor(color);
            };
            dialog.ShowDialog();
        }

        private void DS4Device_SyncChange(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke((Action)(() =>
            {
                mainWinVM.RefreshRuntimeState(App.rootHub);
                trayIconVM.PopulateContextMenu();
            }));
        }

        private void OutputSlot_RuntimeChanged(OutputSlotManager sender,
            int slotNum, OutSlotDevice outSlotDevice)
        {
            if (!Dispatcher.HasShutdownStarted &&
                !Dispatcher.HasShutdownFinished)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.DataBind,
                    new Action(() =>
                        mainWinVM.RefreshRuntimeState(App.rootHub)));
            }
        }

        private void ControlServiceChanged(object sender, EventArgs e)
        {
            //Tester service = sender as Tester;
            ControlService service = sender as ControlService;
            if (!service.running)
            {
                CancelBoundedHotplugRecovery();
            }

            Dispatcher.BeginInvoke((Action)(() =>
            {
                if (service.running)
                {
                    StartStopBtn.Content = Translations.Strings.StopText;
                }
                else
                {
                    StartStopBtn.Content = Translations.Strings.StartText;
                }

                StartStopBtn.IsEnabled = true;
                slotManControl.IsEnabled = service.running;
            }));
        }

        private void AboutBtn_Click(object sender, RoutedEventArgs e)
        {
            About aboutWin = new About();
            aboutWin.Owner = this;
            aboutWin.ShowDialog();
        }

        private void StartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            ChangeService();
        }

        public async void ChangeService()
        {
            StartStopBtn.IsEnabled = false;
            App root = Application.Current as App;
            //Tester service = root.rootHubtest;
            ControlService service = App.rootHub;
            Task serviceTask = Task.Run(() =>
            {
                if (service.running)
                    service.Stop(immediateUnplug: true);
                else
                    service.Start();
            });

            // Log exceptions that might occur
            Util.LogAssistBackgroundTask(serviceTask);
            await serviceTask;
        }

        private void LogListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (logListView.SelectedItem is LogItem item)
            {
                LogMessageDisplay msgBox = new LogMessageDisplay(item.Message);
                msgBox.Owner = this;
                msgBox.ShowDialog();
                //MessageBox.Show(item.Message, "Log");
            }
        }

        private void ClearLogBtn_Click(object sender, RoutedEventArgs e)
        {
            logvm.Clear();
        }

        private void CopySelectedLogBtn_Click(object sender, RoutedEventArgs e)
        {
            List<LogItem> selected = logListView.Items.Cast<LogItem>()
                .Where(item => logListView.SelectedItems.Contains(item))
                .ToList();
            if (selected.Count == 0)
            {
                return;
            }

            try
            {
                Clipboard.SetText(LogCopyFormatter.Format(selected));
            }
            catch (ExternalException ex)
            {
                // Another process can temporarily own the clipboard. Keep the
                // selection intact so the user can retry the same copy.
                AppLogger.LogToGui(
                    "Could not copy the selected log entries: " + ex.Message,
                    true);
            }
        }

        private void MainTabCon_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (mainWinVM?.ProfileEditorMode == true &&
                mainTabCon.SelectedItem != profilesTab && mainTabCon.SelectedItem != logTab)
            {
                mainTabCon.SelectedItem = profilesTab;
                return;
            }

            if (mainTabCon.SelectedItem == outputSlotsTab)
            {
                // The gate's answer can change while the page is not shown (a
                // driver install, a consent switch), and this page is where a
                // refusal has to be visible before the user presses Plug.
                slotManControl.RefreshGateBanner();
            }

            if (mainTabCon.SelectedItem == settingsTab)
            {
                lastMsgLb.Visibility = Visibility.Hidden;
            }
            else
            {
                lastMsgLb.Visibility = Visibility.Visible;
            }
        }

        private void MainWinVM_QuickProfileSettingChanged(object sender,
            QuickProfileSettingChangedEventArgs e)
        {
            overviewDirtyControllerIndices.Add(e.DeviceIndex);
            overviewProfileSaveTimer.Stop();
            overviewProfileSaveTimer.Start();
        }

        private void MainWinVM_OutputControllerChosen(object sender, EventArgs e)
        {
            // The Overview "Emulated device" combo writes the output type
            // directly. The profile editor's equivalent combo runs the VIIPER
            // prerequisite prompts (transport first, then the experimental-
            // driver acknowledgement); without the same prompts here a user
            // could pick DualSense on Overview and only learn at connect time
            // that the gate refuses it. The setter fires from inside a binding
            // update, so defer the modal prompts to the next dispatcher pass.
            //
            // Subscribed to the setter's own event, not to
            // SelectedOutputControllerChanged: that one also fires on every
            // selection refresh, which re-asked an unacknowledged user twice
            // per pad connection (seen on the first live run of the Native
            // PS5 mode card, 2026-09-06).
            if (!ViiperSetupManager.IsViiperOutputType(mainWinVM.SelectedOutputController))
            {
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!IsLoaded || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                ViiperSetupManager.EnsureReadyWithPrompt(this);
                ViiperSetupManager.EnsureExperimentalAcknowledgedWithPrompt(this);
            }));
        }

        private void MainWinVM_SelectedControllerChanged(object sender, EventArgs e)
        {
            // Controller status notifications originate on the HID input
            // thread. Both feature controls update WPF dependency properties,
            // so marshal the complete selection refresh back to this window's
            // dispatcher instead of allowing a connect/status event to tear
            // down the process with VerifyAccess.
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted &&
                    !Dispatcher.HasShutdownFinished)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.DataBind,
                        new Action(() =>
                            MainWinVM_SelectedControllerChanged(sender, e)));
                }
                return;
            }

            audioHapticsControl.SetDevice(mainWinVM.SelectedController?.DevIndex ?? -1);
            triggerLabControl.SetDevice(mainWinVM.SelectedController?.DevIndex ?? -1);

            if (mainWinVM.ShowNativePs5Mode)
            {
                RefreshNativePs5Prerequisites();
            }
        }

        private void ProfileFeatureControl_SettingsChanged(object sender,
            ProfileFeatureSettingsChangedEventArgs e)
        {
            overviewDirtyControllerIndices.Add(e.DeviceIndex);
            App.rootHub?.ApplyAudioHapticsDeviceOptions(e.DeviceIndex);
            mainWinVM.RefreshRuntimeState(App.rootHub);
            overviewProfileSaveTimer.Stop();
            overviewProfileSaveTimer.Start();
        }

        private void OverviewProfileSaveTimer_Tick(object sender, EventArgs e)
        {
            FlushOverviewQuickSettings();
        }

        // Saves the quick edits of a slot that is about to load something else.
        // Whatever could not be saved is dropped with it: kept waiting, it would
        // write the next profile's settings later.
        private void FinishOverviewQuickSettings(int deviceIndex)
        {
            FlushOverviewQuickSettings(deviceIndex, false);
            overviewDirtyControllerIndices.Remove(deviceIndex);
            overviewSaveFailures.Forget(deviceIndex);
        }

        // A quick edit that could not be saved stays active on the controller and
        // waits for the next change, or for the window to close.
        private bool ReportQuickSettingSave(int deviceIndex, string profileName, bool saved)
        {
            if (overviewSaveFailures.Record(deviceIndex, saved))
            {
                AppLogger.LogToGui($"Controller {deviceIndex + 1}: your change to \"{profileName}\" " +
                    "could not be saved. Check that the disk is not full and that another program " +
                    "is not using the profile, then change the setting again.", true);
            }

            if (!saved)
            {
                overviewDirtyControllerIndices.Add(deviceIndex);
            }

            return saved;
        }

        /// <summary>
        /// Writes quick settings that are still waiting for the save timer. The
        /// app shutdown calls this before it releases the controllers.
        /// </summary>
        internal void SavePendingQuickSettings() =>
            FlushOverviewQuickSettings(reloadProfile: false);

        private void FlushOverviewQuickSettings(int? onlyDeviceIndex = null, bool reloadProfile = true)
        {
            bool othersWaiting = onlyDeviceIndex.HasValue && overviewProfileSaveTimer.IsEnabled;
            overviewProfileSaveTimer.Stop();
            int[] deviceIndices = onlyDeviceIndex.HasValue
                ? new[] { onlyDeviceIndex.Value }
                : overviewDirtyControllerIndices.ToArray();

            foreach (int deviceIndex in deviceIndices)
            {
                if (!overviewDirtyControllerIndices.Remove(deviceIndex) ||
                    deviceIndex < 0 || deviceIndex >= ControlService.CURRENT_DS4_CONTROLLER_LIMIT)
                {
                    continue;
                }

                string profileName = Global.ActiveProfileName(deviceIndex,
                    out bool temporaryProfile);
                if (string.IsNullOrWhiteSpace(profileName))
                {
                    continue;
                }

                if (temporaryProfile)
                {
                    // An auto profile is active: the edit belongs to it, and the
                    // reload must keep it active instead of switching back to the
                    // assigned profile.
                    bool tempSaved = Global.SaveProfile(deviceIndex, profileName);
                    Global.CacheExtraProfileInfo(deviceIndex);
                    // Reloading after a failed save would bring the old value back.
                    if (ReportQuickSettingSave(deviceIndex, profileName, tempSaved) && reloadProfile)
                    {
                        DS4Device tempDevice = App.rootHub.DS4Controllers[deviceIndex];
                        tempDevice?.RunWithReportingPaused(() =>
                            Global.LoadTempProfile(deviceIndex, profileName, false, App.rootHub));
                    }

                    continue;
                }

                ProfileEntity profile = profileListHolder.ProfileListCol
                    .SingleOrDefault(item => item.Name == profileName);
                if (profile != null)
                {
                    if (ReportQuickSettingSave(deviceIndex, profileName,
                        profile.SaveProfile(deviceIndex)) && reloadProfile)
                    {
                        profile.FireSaved();
                    }
                }
                else
                {
                    if (ReportQuickSettingSave(deviceIndex, profileName,
                        Global.SaveProfile(deviceIndex, profileName)) && reloadProfile)
                    {
                        DS4Device device = App.rootHub.DS4Controllers[deviceIndex];
                        if (device != null)
                        {
                            device.RunWithReportingPaused(() =>
                                Global.LoadProfile(deviceIndex, false, App.rootHub));
                        }
                    }
                }
            }

            mainWinVM.RefreshSelectedControllerProperties();
            // Not for an edit that just failed: that would try again, and fail
            // again, several times a second.
            if (othersWaiting && overviewDirtyControllerIndices.Count > 0)
            {
                overviewProfileSaveTimer.Start();
            }
        }

        private void ControllerOverview_EditProfileRequested(object sender, EventArgs e)
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            if (controller == null) return;

            FlushOverviewQuickSettings(controller.DevIndex);
            ProfileEntity profile = profileListHolder.ProfileListCol
                .SingleOrDefault(item => item.Name == controller.SelectedProfile);
            if (profile != null)
            {
                ShowProfileEditor(controller.DevIndex, profile);
            }
            else
            {
                MessageBox.Show(this,
                    "This controller has no saved profile to edit. Choose a profile for it first.",
                    ProductInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void ControllerOverview_TestInputsRequested(object sender,
            EventArgs e) => OpenControllerTester(mainWinVM.SelectedController);

        private void TestInputsBtn_Click(object sender, RoutedEventArgs e)
        {
            CompositeDeviceModel controller =
                (sender as FrameworkElement)?.DataContext as
                    CompositeDeviceModel;
            if (controller == null) return;
            mainWinVM.SelectedController = controller;
            OpenControllerTester(controller);
        }

        private void OpenControllerTester(CompositeDeviceModel controller)
        {
            if (controller == null) return;

            if (controllerTesterWindow?.IsVisible == true)
            {
                if (controllerTesterWindow.UsesController(controller))
                {
                    controllerTesterWindow.Activate();
                    return;
                }

                controllerTesterWindow.Close();
            }

            ControllerTesterWindow window = new(controller)
            {
                Owner = this,
            };
            controllerTesterWindow = window;
            window.Closed += (closedSender, closedArgs) =>
            {
                if (ReferenceEquals(controllerTesterWindow, window))
                {
                    controllerTesterWindow = null;
                }
            };
            window.Show();
        }

        private void ControllerOverview_ActiveProfileChangedRequested(
            object sender, OverviewProfileSelectionChangedEventArgs e)
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            // A controller can disappear while the drop-down is open, and a
            // runtime synchronization must never recursively reload a profile.
            if (controller == null ||
                controller.IsSynchronizingRuntimeProfile ||
                e.SelectedIndex < 0 ||
                e.SelectedIndex >= controller.ProfileListCol.Count)
            {
                return;
            }

            controller.SwitchProfile(controller.ProfileListCol[e.SelectedIndex].Name);
        }

        private void ControllerOverview_ControllerDetailsRequested(object sender, EventArgs e)
        {
            mainTabCon.SelectedItem = controllersTab;
            controllerLV.SelectedItem = mainWinVM.SelectedController;
            controllerLV.ScrollIntoView(mainWinVM.SelectedController);
        }

        private async void ControllerOverview_IdentifyRequested(object sender,
            EventArgs e)
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            // Selection may be cleared by a disconnect between rendering the
            // capability-gated button and dispatching its click.
            if (controller == null)
            {
                return;
            }

            await controller.IdentifyLightbarAsync();
        }

        private void ControllerOverview_LightbarRequested(object sender, EventArgs e)
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            if (controller?.LightContext == null)
            {
                return;
            }

            controller.LightContext.PlacementTarget = controllerOverviewControl;
            controller.LightContext.Placement = PlacementMode.MousePoint;
            controller.LightContext.IsOpen = true;
        }

        private void ControllerOverview_DisconnectRequested(object sender, EventArgs e)
        {
            mainWinVM.SelectedController?.RequestDisconnect();
        }

        private void MainWinVM_ProfileEditorNavigationIndexChanged(object sender, EventArgs e)
        {
            if (profileEditorNavigationChanging || !mainWinVM.ProfileEditorMode || editor == null)
            {
                return;
            }

            NavigateProfileEditor(mainWinVM.ProfileEditorNavigationIndex);
        }

        // Back to Profiles. When the person stays in the editor, the list goes
        // back to the page that is still showing.
        private void LeaveProfileEditor()
        {
            if (editor == null || editor.TryClose())
            {
                return;
            }

            profileEditorNavigationChanging = true;
            mainWinVM.ProfileEditorNavigationIndex = profileEditorPageIndex;
            profileEditorNavigationChanging = false;
        }

        private void NavigateProfileEditor(int navigationIndex)
        {
            if (editor == null)
            {
                return;
            }

            if (navigationIndex == 0)
            {
                // Later, because the list is still changing its selection and
                // leaving can ask a question.
                Dispatcher.BeginInvoke(new Action(LeaveProfileEditor));
                return;
            }

            string title;
            string description;
            switch (navigationIndex)
            {
                case 1:
                    title = "Button Mapping";
                    description = "Assign controller buttons, sticks, touch gestures, and shortcuts.";
                    break;
                case 2:
                    title = "Special Actions";
                    description = "Create macros, profile shifts, program launches, and multi-action shortcuts.";
                    break;
                case 3:
                    title = "Controller Readings";
                    description = "Inspect live sticks, triggers, motion sensors, and input calibration.";
                    break;
                case 4:
                    title = "Axis Config";
                    description = "Tune sticks, triggers, dead zones, curves, and motion axes.";
                    break;
                case 5:
                    title = "Lightbar";
                    description = "Set profile colors, battery feedback, flashing, and charging behavior.";
                    break;
                case 6:
                    title = "Touchpad";
                    description = "Configure mouse control, gestures, passthrough, and absolute positioning.";
                    break;
                case 7:
                    title = "Gyro";
                    description = "Configure motion aiming, steering, mouse control, and directional swipes.";
                    break;
                case 8:
                    title = "Audio Haptics";
                    description = "Turn system audio or one app session into advanced haptic feedback for this profile.";
                    break;
                case 9:
                    title = "Trigger Lab";
                    description = "Build persistent L2 and R2 adaptive-trigger effects saved directly in this profile.";
                    break;
                case 10:
                    title = "Advanced";
                    description = "Manage output devices, rumble, audio, latency, compatibility, and custom hooks.";
                    break;
                case 11:
                    title = "Log";
                    description = "View live service events without leaving the profile editing workspace.";
                    break;
                default:
                    return;
            }

            profileEditorPageIndex = navigationIndex;
            mainWinVM.ProfileEditorSectionTitle = title;
            mainWinVM.ProfileEditorSectionDescription = description;

            if (navigationIndex == 11)
            {
                editor.DeactivateLiveReadings();
                mainTabCon.SelectedItem = logTab;
            }
            else
            {
                mainTabCon.SelectedItem = profilesTab;
                editor.SelectWorkspaceSection(navigationIndex - 1);
            }
        }

        private void ProfilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool hasSelection = profilesListBox.SelectedIndex >= 0;
            newProfListBtn.IsEnabled = true;
            editProfBtn.IsEnabled = hasSelection;
            deleteProfBtn.IsEnabled = hasSelection;
            renameProfBtn.IsEnabled = hasSelection;
            dupProfBtn.IsEnabled = hasSelection;
            importProfBtn.IsEnabled = true;
            exportProfBtn.IsEnabled = hasSelection;
        }

        private void ContStatusImg_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            Image img = sender as Image;
            int tag = Convert.ToInt32(img.Tag);
            conLvViewModel.CurrentIndex = tag;
            CompositeDeviceModel item = conLvViewModel.CurrentItem;
            //CompositeDeviceModel item = conLvViewModel.ControllerDict[tag];
            if (item != null)
            {
                item.RequestDisconnect();
            }
        }

        private void ExportLogBtn_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog dialog = new SaveFileDialog();
            dialog.AddExtension = true;
            dialog.DefaultExt = ".txt";
            dialog.Filter = "Text Documents (*.txt)|*.txt";
            dialog.Title = "Select Export File";
            // TODO: Expose config dir
            dialog.InitialDirectory = Global.appdatapath;
            if (dialog.ShowDialog() == true)
            {
                List<LogItem> items;
                using (ReadLocker locker = new ReadLocker(logvm.LogListLocker))
                {
                    items = logvm.LogItems.ToList();
                }

                try
                {
                    LogWriter logWriter = new LogWriter(dialog.FileName, items);
                    logWriter.Process();
                }
                catch (Exception ex) when (ex is IOException ||
                    ex is UnauthorizedAccessException)
                {
                    MessageBox.Show(this, $"Could not export the log: {ex.Message}",
                        DS4Windows.ProductInfo.ProductName, MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }

        private void IdColumnTxtB_ToolTipOpening(object sender, ToolTipEventArgs e)
        {
            TextBlock statusBk = sender as TextBlock;
            int idx = Convert.ToInt32(statusBk.Tag);
            if (idx >= 0)
            {
                CompositeDeviceModel item = conLvViewModel.ControllerDict[idx];
                item.RequestUpdatedTooltipID();
            }
        }

        /// <summary>
        /// Clear and re-populate tray context menu
        /// </summary>
        private void NotifyIcon_TrayRightMouseUp(object sender, RoutedEventArgs e)
        {
            notifyIcon.ContextMenu = trayIconVM.ContextMenu;
        }

        /// <summary>
        /// Change profile based on selection
        /// </summary>
        private void SelectProfCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ComboBox box = sender as ComboBox;
            int idx = Convert.ToInt32(box.Tag);
            FindController(idx)?.SwitchToSelectedIndex();
        }

        private void CustomColorPick_SelectedColorChanged(object sender, RoutedPropertyChangedEventArgs<Color?> e)
        {

        }

        private void LightColorBtn_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            int idx = Convert.ToInt32(button.Tag);
            CompositeDeviceModel item = conLvViewModel.ControllerDict[idx];
            //(button.ContextMenu.Items[0] as MenuItem).IsChecked = conLvViewModel.ControllerCol[idx].UseCustomColor;
            //(button.ContextMenu.Items[1] as MenuItem).IsChecked = !conLvViewModel.ControllerCol[idx].UseCustomColor;
            button.ContextMenu = item.LightContext;
            button.ContextMenu.IsOpen = true;
        }

        private void MainDS4Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            FlushOverviewQuickSettings(reloadProfile: false);

            // If this method was called directly without sender object then the app closes no matter what: skip every question
            if (sender == null)
            {
                editor?.Close();
                return;
            }

            // A restart after setup is on its way whatever is answered here, so
            // it does not ask whether to disconnect the controllers.
            WindowCloseOutcome outcome = UnsavedChangesFlow.CloseWindow(
                ViiperOutDevice.ShutdownInProgress,
                () => editor == null || editor.TryClose(),
                contextclose || PendingApplicationRestart.Current.IsRequested,
                Global.CloseMini, ConfirmClose);
            // Exit was answered either way. Left set after a Cancel, the next X
            // would close Thrum without asking.
            contextclose = false;
            if (outcome == WindowCloseOutcome.Minimize)
            {
                WindowState = WindowState.Minimized;
            }

            e.Cancel = outcome != WindowCloseOutcome.Close;
        }

        private bool ConfirmClose() =>
            conLvViewModel.ControllerCol.Count == 0 ||
            MessageBox.Show(Properties.Resources.CloseConfirm, Properties.Resources.Confirm,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.No;

        private void MainDS4Window_Closed(object sender, EventArgs e)
        {
            ViiperSetupManager.InstallerFinished -= ViiperSetupManager_InstallerFinished;
            ViiperSetupManager.ConfirmRestart = null;
            DS4Devices.DeferredSonyArrivalRescanOwed -= QueueOwedDeferredSonyArrivalRescan;
            CancelBoundedHotplugRecovery();
            overviewProfileSaveTimer.Stop();
            overviewStatusRefreshTimer.Stop();
            hotkeysTimer.Stop();
            autoProfilesTimer.Stop();
            //autoProfileHolder.Save();
            Util.UnregisterNotify(regHandle);

            // Attempt to dispose of notify icon early
            if (notifyIcon != null)
            {
                notifyIcon.Dispose();
                notifyIcon = null;
            }

            Application.Current.Shutdown();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            if (!Global.firstRun)
            {
                WindowPlacementHelper.ApplyPlacement(this, startMinimized);
            }

            WindowFit.ClampToWorkArea(this);

            HwndSource source = PresentationSource.FromVisual(this) as HwndSource;
            HookWindowMessages(source);
            source.AddHook(WndProc);
        }

        private bool inHotPlug = false;
        private int hotplugCounter = 0;
        private readonly object hotplugCounterLock = new object();
        private readonly object hotplugRecoveryLock = new object();
        private CancellationTokenSource hotplugRecoveryCancellation;
        public const int WM_COPYDATA = 0x004A;
        private const int HOTPLUG_CHECK_DELAY = 2000;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam,
            IntPtr lParam, ref bool handled)
        {
            // Handle messages...
            switch (msg)
            {
                case Util.WM_DEVICECHANGE:
                {
                    if (Global.runHotPlug)
                    {
                        Int32 Type = wParam.ToInt32();
                        bool hasManagedController = HasManagedInputController();
                        if (HotplugRecoveryPolicy.ShouldQueueForDeviceChange(Type,
                            hasManagedController))
                        {
                            QueueHotplugScan(queueBehindActiveScan: true);
                            if (!hasManagedController)
                            {
                                StartBoundedHotplugRecovery();
                            }
                        }
                    }
                    break;
                }
                case WM_COPYDATA:
                {
                    // Received InterProcessCommunication (IPC) message. DS4Win command is embedded as a string value in lpData buffer
                    try
                    {
                        App.COPYDATASTRUCT cds = (App.COPYDATASTRUCT)Marshal.PtrToStructure(lParam, typeof(App.COPYDATASTRUCT));
                        if (cds.cbData >= 4 && cds.cbData <= 256)
                        {
                            int tdevice = -1;

                            byte[] buffer = new byte[cds.cbData];
                            Marshal.Copy(cds.lpData, buffer, 0, cds.cbData);
                            string[] strData = Encoding.ASCII.GetString(buffer).Split('.');

                            if (strData.Length >= 1)
                            {
                                strData[0] = strData[0].ToLower();

                                if (strData[0] == "start")
                                { 
                                    if(!Program.rootHub.running) 
                                        ChangeService();
                                }
                                else if (strData[0] == "stop")
                                {    
                                    if (Program.rootHub.running)
                                        ChangeService();
                                }
                                else if (strData[0] == "cycle")
                                {
                                    ChangeService();
                                }
                                else if (strData[0] == "shutdown")
                                {
                                    // Force disconnect all gamepads before closing the app to avoid "Are you sure you want to close the app" messagebox
                                    if (Program.rootHub.running)
                                        ChangeService();

                                    // Call closing method and let it to close editor wnd (if it is open) before proceeding to the actual "app closed" handler
                                    MainDS4Window_Closing(null, new System.ComponentModel.CancelEventArgs());
                                    MainDS4Window_Closed(this, new System.EventArgs());
                                }
                                else if (strData[0] == "disconnect")
                                {
                                    // Command syntax: Disconnect[.device#] (fex Disconnect.1)
                                    // Disconnect all wireless controllers. ex. (Disconnect)
                                    if (strData.Length == 1)
                                    {
                                        // Attempt to disconnect all wireless controllers
                                        // Opt to make copy of Dictionary before iterating over contents
                                        var dictCopy = new Dictionary<int, CompositeDeviceModel>(conLvViewModel.ControllerDict);
                                        foreach(KeyValuePair<int, CompositeDeviceModel> pair in dictCopy)
                                        {
                                            pair.Value.RequestDisconnect();
                                        }
                                    }
                                    else
                                    {
                                        // Attempt to disconnect one wireless controller
                                        if (int.TryParse(strData[1], out tdevice)) tdevice--;

                                        if (conLvViewModel.ControllerDict.TryGetValue(tdevice, out CompositeDeviceModel model))
                                        {
                                            model.RequestDisconnect();
                                        }
                                    }
                                }
                                else if ((strData[0] == "changeledcolor") && strData.Length >= 5)
                                {
                                        // Command syntax: changeledcolor.device#.red.gree.blue (ex changeledcolor.1.255.0.0)
                                   if (int.TryParse(strData[1], out tdevice))
                                        tdevice--;
                                    if (tdevice >= 0 && tdevice < ControlService.MAX_DS4_CONTROLLER_COUNT)
                                    {
                                        byte.TryParse(strData[2], out byte red);
                                        byte.TryParse(strData[3], out byte green);
                                        byte.TryParse(strData[4], out byte blue);

                                        FindController(tdevice)?.UpdateCustomLightColor(Color.FromRgb(red, green, blue));
                                    }

                                }
                                else if ((strData[0] == "loadprofile" || strData[0] == "loadtempprofile") && strData.Length >= 3)
                                {
                                    // Command syntax: LoadProfile.device#.profileName (fex LoadProfile.1.GameSnake or LoadTempProfile.1.WebBrowserSet)
                                    if (int.TryParse(strData[1], out tdevice)) tdevice--;

                                    if (tdevice >= 0 && tdevice < ControlService.MAX_DS4_CONTROLLER_COUNT &&
                                            File.Exists(Global.appdatapath + "\\Profiles\\" + strData[2] + ".xml"))
                                    {
                                        CompositeDeviceModel controller = FindController(tdevice);
                                        if (strData[0] == "loadprofile")
                                        {
                                            if (controller != null)
                                            {
                                                // Logs the switch itself
                                                controller.SwitchProfile(strData[2]);
                                            }
                                            else
                                            {
                                                // Preset profile name for later loading. A connecting
                                                // controller starts from OlderProfilePath, so the name
                                                // set only in ProfilePath was never used.
                                                Global.ProfilePath[tdevice] =
                                                    Global.OlderProfilePath[tdevice] = strData[2];
                                                //Global.LoadProfile(tdevice, true, Program.rootHub);
                                            }
                                        }
                                        else if (controller != null)
                                        {
                                            DS4Device device = controller.Device;
                                            bool loaded = false;
                                            bool allowed = Task.Run(() =>
                                                ProfileEditSession.RunUnlessEditing(tdevice, () =>
                                                device.RunWithReportingPaused(() =>
                                                {
                                                    loaded = Global.LoadTempProfile(tdevice, strData[2], true, Program.rootHub);
                                                }))).Result;

                                            // A profile that could not be read is in
                                            // the log already.
                                            if (loaded || !allowed)
                                            {
                                                string prolog = loaded ?
                                                    string.Format(Properties.Resources.UsingProfile, (tdevice + 1).ToString(), strData[2], $"{device.Battery}") :
                                                    $"Controller {tdevice + 1} kept the profile that is open in the editor. Close the editor before switching profiles.";
                                                Program.rootHub.LogDebug(prolog);
                                            }
                                        }
                                    }
                                }
                                else if (strData[0] == "outputslot" && strData.Length >= 3)
                                {
                                    // Command syntax: 
                                    //    OutputSlot.slot#.Unplug
                                    //    OutputSlot.slot#.PlugDS4
                                    //    OutputSlot.slot#.PlugX360
                                    if (int.TryParse(strData[1], out tdevice))
                                        tdevice--;

                                    if (tdevice >= 0 && tdevice < ControlService.MAX_DS4_CONTROLLER_COUNT)
                                    {
                                        strData[2] = strData[2].ToLower();
                                        DS4Control.OutSlotDevice slotDevice = Program.rootHub.OutputslotMan.OutputSlots[tdevice];
                                        if (strData[2] == "unplug")
                                            Program.rootHub.DetachUnboundOutDev(slotDevice);
                                        else if (strData[2] == "plugds4")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperDS4);
                                        else if (strData[2] == "plugx360")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperX360);
                                        else if (strData[2] == "plugviiperx360")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperX360);
                                        else if (strData[2] == "plugviiperds4")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperDS4);
                                        else if (strData[2] == "plugviiperdualsense")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperDualSense);
                                        else if (strData[2] == "plugviiperdualsenseedge")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperDualSenseEdge);
                                        else if (strData[2] == "plugviiperswitch2pro")
                                            Program.rootHub.AttachUnboundOutDev(slotDevice, OutContType.ViiperSwitch2Pro);
                                    }
                                }
                                else if (strData[0] == "query" && strData.Length >= 3)
                                {
                                    string propName;
                                    string propValue = String.Empty;

                                    // Command syntax: QueryProfile.device#.Name (fex "Query.1.ProfileName" would print out the name of the active profile in controller 1)
                                    if (int.TryParse(strData[1], out tdevice))
                                        tdevice--;

                                    if (tdevice >= 0 && tdevice < ControlService.MAX_DS4_CONTROLLER_COUNT)
                                    {
                                        // Name of the property to query from a profile or DS4Windows app engine
                                        propName = strData[2].ToLower();

                                            if (propName == "profilename")
                                            {
                                                if (Global.useTempProfile[tdevice])
                                                    propValue = Global.tempprofilename[tdevice];
                                                else
                                                    propValue = Global.ProfilePath[tdevice];
                                            }
                                            else if (propName == "outconttype")
                                                propValue = Global.OutContType[tdevice].ToString();
                                            else if (propName == "activeoutdevtype")
                                                propValue = Global.activeOutDevType[tdevice].ToString();
                                            else if (propName == "usedinputonly")
                                                propValue = Global.useDInputOnly[tdevice].ToString();

                                            else if (propName == "devicevidpid" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = $"VID={App.rootHub.DS4Controllers[tdevice].HidDevice.Attributes.VendorHexId}, PID={App.rootHub.DS4Controllers[tdevice].HidDevice.Attributes.ProductHexId}";
                                            else if (propName == "devicepath" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].HidDevice.DevicePath;
                                            else if (propName == "macaddress" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].MacAddress;
                                            else if (propName == "displayname" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].DisplayName;
                                            else if (propName == "conntype" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].ConnectionType.ToString();
                                            else if (propName == "exclusivestatus" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].CurrentExclusiveStatus.ToString();
                                            else if (propName == "battery" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].Battery.ToString();
                                            else if (propName == "charging" && App.rootHub.DS4Controllers[tdevice] != null)
                                                propValue = App.rootHub.DS4Controllers[tdevice].Charging.ToString();
                                            else if (propName == "outputslottype")
                                                propValue = App.rootHub.OutputslotMan.OutputSlots[tdevice].CurrentType.ToString();
                                            else if (propName == "outputslotpermanenttype")
                                                propValue = App.rootHub.OutputslotMan.OutputSlots[tdevice].PermanentType.ToString();
                                            else if (propName == "outputslotattachedstatus")
                                                propValue = App.rootHub.OutputslotMan.OutputSlots[tdevice].CurrentAttachedStatus.ToString();
                                            else if (propName == "outputslotinputbound")
                                                propValue = App.rootHub.OutputslotMan.OutputSlots[tdevice].CurrentInputBound.ToString();

                                            else if (propName == "apprunning")
                                                propValue = App.rootHub.running.ToString(); // Controller idx value is ignored, but it still needs to be in 1..4 range in a cmdline call
                                    }

                                    // Write out the property value to MMF result data file and notify a client process that the data is available
                                    ((Application.Current) as App).WriteIPCResultDataMMF(propValue);
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Eat all exceptions in WM_COPYDATA because exceptions here are not fatal for DS4Windows background app
                    }
                    break;
                }
                default: break;
            }

            return IntPtr.Zero;
        }

        private void InnerHotplug2()
        {
            bool finishedNormally = false;
            try
            {
                Program.rootHub.UpdateHidHiddenAttributes();
                while (true)
                {
                    lock (hotplugCounterLock)
                    {
                        if (hotplugCounter == 0)
                        {
                            inHotPlug = false;
                            finishedNormally = true;
                            return;
                        }

                        // Multiple Windows notifications collapse into one scan.
                        hotplugCounter = 0;
                    }

                    Thread.Sleep(HOTPLUG_CHECK_DELAY);
                    if (!Global.runHotPlug || !Program.rootHub.running)
                    {
                        lock (hotplugCounterLock)
                        {
                            hotplugCounter = 0;
                            inHotPlug = false;
                        }

                        finishedNormally = true;
                        return;
                    }

                    Program.rootHub.HotPlug();
                }
            }
            finally
            {
                // Never strand future device notifications if enumeration throws.
                if (!finishedNormally)
                {
                    lock (hotplugCounterLock)
                    {
                        hotplugCounter = 0;
                        inHotPlug = false;
                    }
                }
            }
        }

        private bool QueueHotplugScan(bool queueBehindActiveScan)
        {
            bool startWorker = false;
            lock (hotplugCounterLock)
            {
                if (!Global.runHotPlug)
                {
                    return false;
                }

                if (!queueBehindActiveScan && (inHotPlug || hotplugCounter > 0))
                {
                    return false;
                }

                hotplugCounter++;
                if (!inHotPlug)
                {
                    inHotPlug = true;
                    startWorker = true;
                }
            }

            if (startWorker)
            {
                Task hotplugTask = Task.Run(InnerHotplug2);
                // Log exceptions that might occur.
                Util.LogAssistBackgroundTask(hotplugTask);
            }

            return true;
        }

        /// <summary>
        /// A Sony controller that arrives while a virtual one is being plugged in
        /// may have to wait. Windows does not announce it again, so look again
        /// when the plug is done. Called on other threads, also under
        /// OutputSlotManager's lock: only queue here.
        /// </summary>
        private void QueueOwedDeferredSonyArrivalRescan()
        {
            ControlService service = Program.rootHub;
            if (DS4Devices.TryTakeDeferredSonyArrivalRescan(
                service != null && service.running && Global.runHotPlug))
            {
                QueueHotplugScan(queueBehindActiveScan: true);
            }
        }

        private static bool HasManagedInputController()
        {
            ControlService service = Program.rootHub;
            if (service?.DS4Controllers == null)
            {
                return false;
            }

            DS4Device[] controllers = service.DS4Controllers;
            for (int i = 0; i < controllers.Length; i++)
            {
                DS4Device controller = Volatile.Read(ref controllers[i]);
                if (controller != null && !controller.IsRemoving)
                {
                    return true;
                }
            }

            return false;
        }

        private void StartBoundedHotplugRecovery()
        {
            if (!Program.rootHub.running || !Global.runHotPlug ||
                HasManagedInputController())
            {
                return;
            }

            CancellationTokenSource recoveryCancellation;
            lock (hotplugRecoveryLock)
            {
                // Repeated Windows notifications must not extend the bounded window.
                if (hotplugRecoveryCancellation != null)
                {
                    return;
                }

                recoveryCancellation = new CancellationTokenSource();
                hotplugRecoveryCancellation = recoveryCancellation;
            }

            Task recoveryTask = RunBoundedHotplugRecovery(recoveryCancellation);
            Util.LogAssistBackgroundTask(recoveryTask);
        }

        private async Task RunBoundedHotplugRecovery(
            CancellationTokenSource recoveryCancellation)
        {
            CancellationToken cancellationToken = recoveryCancellation.Token;
            try
            {
                for (int completedAttempts = 0;
                    HotplugRecoveryPolicy.ShouldContinueRecovery(
                        Program.rootHub.running && Global.runHotPlug,
                        HasManagedInputController(), completedAttempts);
                    completedAttempts++)
                {
                    await Task.Delay(
                        HotplugRecoveryPolicy.RecoveryIntervalMilliseconds,
                        cancellationToken).ConfigureAwait(false);

                    if (!HotplugRecoveryPolicy.ShouldContinueRecovery(
                        Program.rootHub.running && Global.runHotPlug,
                        HasManagedInputController(), completedAttempts))
                    {
                        break;
                    }

                    // A fallback tick never queues work behind an active native scan.
                    QueueHotplugScan(queueBehindActiveScan: false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                lock (hotplugRecoveryLock)
                {
                    if (ReferenceEquals(hotplugRecoveryCancellation,
                        recoveryCancellation))
                    {
                        hotplugRecoveryCancellation = null;
                    }
                }

                recoveryCancellation.Dispose();
            }
        }

        private void CancelBoundedHotplugRecovery()
        {
            CancellationTokenSource recoveryCancellation;
            lock (hotplugRecoveryLock)
            {
                recoveryCancellation = hotplugRecoveryCancellation;
                hotplugRecoveryCancellation = null;
            }

            try
            {
                recoveryCancellation?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The bounded task completed between the field swap and cancellation.
            }
        }

        private void HookWindowMessages(HwndSource source)
        {
            Guid hidGuid = new Guid();
            NativeMethods.HidD_GetHidGuid(ref hidGuid);
            bool result = Util.RegisterNotify(source.Handle, hidGuid, ref regHandle);
            if (!result)
            {
                App.Current.Shutdown();
            }
        }

        private void ProfEditSBtn_Click(object sender, RoutedEventArgs e)
        {
            Control temp = sender as Control;
            int idx = Convert.ToInt32(temp.Tag);
            CompositeDeviceModel item = FindController(idx);
            controllerLV.SelectedItem = item;

            if (item != null && item.SelectedIndex != -1)
            {
                ProfileEntity entity = profileListHolder.ProfileListCol[item.SelectedIndex];
                ShowProfileEditor(idx, entity);
            }
        }

        private void NewProfBtn_Click(object sender, RoutedEventArgs e)
        {
            Control temp = sender as Control;
            int idx = Convert.ToInt32(temp.Tag);
            controllerLV.SelectedItem = FindController(idx);
            ShowProfileEditor(idx, null);
            //controllerLV.Focus();
        }

        // Ex Mode Re-Enable
        private async void HideDS4ContCk_Click(object sender, RoutedEventArgs e)
        {
            await RestartServiceForExclusiveModeAsync();
        }

        /// <summary>
        /// Hide DS4 Controller takes effect on the next device open, so the
        /// checkbox and Native PS5 mode's turn-on both restart the service.
        /// </summary>
        private async Task RestartServiceForExclusiveModeAsync()
        {
            await RestartServiceAsync();
        }

        /// <summary>
        /// Stops and starts the service once, in order, with Start/Stop and
        /// Hide DS4 Controller disabled until it finishes.
        /// </summary>
        internal async Task RestartServiceAsync()
        {
            StartStopBtn.IsEnabled = false;
            hideDS4ContCk.IsEnabled = false;
            Task serviceTask = Task.Run(() =>
            {
                App.rootHub.Stop();
                App.rootHub.Start();
            });

            // Log exceptions that might occur
            Util.LogAssistBackgroundTask(serviceTask);
            await serviceTask;

            hideDS4ContCk.IsEnabled = true;
            StartStopBtn.IsEnabled = true;
        }

        // ------------------------------------------------------------------
        // Native PS5 mode (design handoff 2026-09-06). The card on Overview
        // and the setup sheet are both projections of existing settings; every
        // write below goes through the handler that already owned it.
        // ------------------------------------------------------------------

        private bool NativePs5SheetOpen => nativePs5Sheet.Visibility == Visibility.Visible;

        private void NativePs5_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            // Same guard as MainWinVM_SelectedControllerChanged: a refresh
            // started off the UI thread must not read WPF state here.
            if (!Dispatcher.CheckAccess())
            {
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.DataBind,
                        new Action(() => NativePs5_PropertyChanged(sender, e)));
                }

                return;
            }

            if (NativePs5SheetOpen)
            {
                RefreshNativePs5SheetInputs();
            }
        }

        private void RefreshNativePs5SheetInputs()
        {
            if (nativePs5SetupVM != null && NativePs5SheetOpen)
            {
                nativePs5SetupVM.Apply(mainWinVM.BuildNativePs5SetupInputs());
            }
        }

        /// <summary>
        /// Reads the two facts the card cannot read on the UI thread: the
        /// driver validation (cached after first use) and whether the backend
        /// answers, starting it when the package is known. Coalesced: a second
        /// request while one is in flight is dropped, and the next controller
        /// or sheet event asks again.
        /// </summary>
        internal void RefreshNativePs5Prerequisites(bool recheckDriver = false)
        {
            if (Interlocked.CompareExchange(ref nativePs5RefreshRunning, 1, 0) != 0)
            {
                return;
            }

            ViiperDriverStatusViewModel driverStatus = settingsWrapVM?.ViiperDriverStatus;
            Task.Run(() =>
            {
                ViiperDriverReadiness readiness = null;
                bool backendReady = false;
                try
                {
                    readiness = recheckDriver
                        ? ViiperSetupManager.RefreshDriverReadiness()
                        : ViiperSetupManager.DriverReadiness;
                    bool knownPackage =
                        readiness.State == ViiperDriverReadinessState.ValidatedExperimental ||
                        readiness.State == ViiperDriverReadinessState.Approved;
                    backendReady = ViiperSetupManager
                        .GetStatus(tryStartServer: knownPackage).Ready;
                }
                catch (Exception ex)
                {
                    AppLogger.LogToGui(
                        "Native PS5 mode could not check its prerequisites: " +
                        ex.Message, true);
                }
                finally
                {
                    Interlocked.Exchange(ref nativePs5RefreshRunning, 0);
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Dispatcher.HasShutdownStarted)
                    {
                        return;
                    }

                    if (readiness != null && driverStatus != null)
                    {
                        driverStatus.Apply(readiness);
                    }

                    mainWinVM.ApplyNativePs5Prerequisites(readiness, backendReady);
                    RefreshNativePs5SheetInputs();
                }));
            });
        }

        private void ControllerOverview_NativePs5ToggleRequested(object sender, EventArgs e)
        {
            NativePs5ModeViewModel card = mainWinVM.NativePs5;
            if (card.IsOn)
            {
                ConfirmAndTurnOffNativePs5Mode();
                return;
            }

            // Every prerequisite is met: the switch is the whole gesture.
            // Otherwise it walks the user to whichever step is missing.
            if (card.State == NativePs5ModeState.Off)
            {
                TurnOnNativePs5Mode();
                return;
            }

            OpenNativePs5Sheet();
        }

        private void ControllerOverview_NativePs5SetupRequested(object sender, EventArgs e) =>
            OpenNativePs5Sheet();

        private void ControllerOverview_HidHideClientRequested(object sender, EventArgs e)
        {
            string path = Util.GetHidHideClientPath();
            if (!string.IsNullOrEmpty(path))
            {
                HidHideBtn_Click(sender, new RoutedEventArgs());
                return;
            }

            Util.StartProcessHelper(ProductInfo.HidHideDownloadPage);
        }

        private void OpenNativePs5Sheet()
        {
            nativePs5SetupVM.Open(mainWinVM.BuildNativePs5SetupInputs());
            nativePs5Scrim.Visibility = Visibility.Visible;
            nativePs5Sheet.Visibility = Visibility.Visible;
            mainTabCon.IsEnabled = false;
            backendUpdateBanner.IsEnabled = false;
            shellFooterPanel.IsEnabled = false;

            // 160 ms slide from the right edge, ease-out; the only motion
            // the design allows.
            TranslateTransform slide = new TranslateTransform(nativePs5Sheet.Width, 0);
            nativePs5Sheet.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.XProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0,
                    TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
                    },
                });

            nativePs5Sheet.FocusFirstControl();
            RefreshNativePs5Prerequisites();
        }

        private void CloseNativePs5Sheet()
        {
            if (!NativePs5SheetOpen)
            {
                return;
            }

            nativePs5Sheet.Visibility = Visibility.Collapsed;
            nativePs5Scrim.Visibility = Visibility.Collapsed;
            mainTabCon.IsEnabled = true;
            backendUpdateBanner.IsEnabled = true;
            shellFooterPanel.IsEnabled = true;
            mainWinVM.RefreshNativePs5();
            controllerOverviewControl.FocusNativePs5Switch();
        }

        private void NativePs5Scrim_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
            CloseNativePs5Sheet();

        private void NativePs5Sheet_CloseRequested(object sender, EventArgs e) =>
            CloseNativePs5Sheet();

        private void NativePs5Sheet_InstallRequested(object sender, EventArgs e)
        {
            ViiperPrerequisiteStatus status = ViiperSetupManager.GetStatus();
            bool launched = ViiperSetupManager.TryLaunchInstaller(status, this,
                out string message, out _);
            if (launched)
            {
                nativePs5SetupVM.SetInstalling(true);
                nativePs5SetupVM.SetInstallMessage(message ??
                    NativePs5SetupViewModel.ElevationPendingMessage);
            }
            else
            {
                nativePs5SetupVM.SetInstallMessage(message ??
                    "VIIPER setup did not start.");
            }
        }

        private void ViiperSetupManager_InstallerFinished(object sender,
            ViiperInstallerFinishedEventArgs e)
        {
            backendUpdateNotice.IsBusy = false;
            nativePs5SetupVM.SetInstalling(false);
            nativePs5SetupVM.SetInstallMessage(e.Message);
            // The manager refreshed the readiness cache before raising this.
            ViiperDriverReadiness readiness = ViiperSetupManager.DriverReadiness;
            settingsWrapVM?.ViiperDriverStatus.Apply(readiness);
            mainWinVM.ApplyNativePs5Prerequisites(readiness, e.Status?.Ready == true);
            RefreshNativePs5SheetInputs();
            // The rest of the VIIPER section in Settings.
            RefreshViiperStatusText();
        }

        private void NativePs5Sheet_RecheckRequested(object sender, EventArgs e)
        {
            nativePs5SetupVM.SetInstallMessage(string.Empty);
            RefreshNativePs5Prerequisites(recheckDriver: true);
        }

        /// <summary>
        /// Step 2: the checkbox is the acceptance. Ticking it records consent
        /// through the same setter the Settings page uses and saves at once;
        /// unticking withdraws it. No second dialog: the full body is on
        /// screen above the box.
        /// </summary>
        private void NativePs5Sheet_AcknowledgementChanged(object sender,
            NativePs5ConsentEventArgs e)
        {
            settingsWrapVM.ViiperExperimentalAcknowledged = e.Requested;
            AppLogger.LogToGui(e.Requested
                ? "Virtual controller output enabled; the experimental kernel driver notice was accepted (Native PS5 mode setup)."
                : "Virtual controller output disabled (Native PS5 mode setup).", false);
            slotManControl.RefreshGateBanner();
            mainWinVM.RefreshNativePs5();
            RefreshNativePs5SheetInputs();
        }

        /// <summary>
        /// Step 4: the same switch as the Settings checkbox. On by default;
        /// the gate still refuses audio on a release without the upstream fix.
        /// </summary>
        private void NativePs5Sheet_AudioConsentChanged(object sender,
            NativePs5ConsentEventArgs e)
        {
            settingsWrapVM.AllowExperimentalAudioEndpoints = e.Requested;
            AppLogger.LogToGui(e.Requested
                ? "Virtual audio endpoints turned on. Applies to the next controller connection."
                : "Virtual audio endpoints turned off. Endpoints that are already running are left alone.",
                false);
            slotManControl.RefreshGateBanner();
            mainWinVM.RefreshNativePs5();
            RefreshNativePs5SheetInputs();
        }

        private void NativePs5Sheet_TurnOnRequested(object sender, EventArgs e) =>
            TurnOnNativePs5Mode();

        /// <summary>
        /// The MERGE in the interaction map: emulated device to a virtual
        /// DualSense (Edge for an Edge) through the Overview setter - which
        /// records the previous type and runs the VIIPER prompts - then Hide
        /// DS4 Controller on if it was off, with the service restart that
        /// setting always needed.
        /// </summary>
        private void TurnOnNativePs5Mode()
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            if (controller == null || !controller.IsDualSense)
            {
                return;
            }

            int deviceIndex = controller.DevIndex;
            OutContType target = controller.IsDualSenseEdge
                ? OutContType.ViiperDualSenseEdge
                : OutContType.ViiperDualSense;
            mainWinVM.SelectedOutputController = target;
            FlushOverviewQuickSettings(deviceIndex);

            bool hideTurnedOn = false;
            if (!settingsWrapVM.HideDS4Controller)
            {
                hideDS4ContCk.IsChecked = true;
                settingsWrapVM.HideDS4Controller = true;
                Global.Save();
                hideTurnedOn = true;
            }

            AppLogger.LogToGui($"Controller {deviceIndex + 1}: Native PS5 mode on. " +
                $"Games see a virtual {target.ToDisplayName()} on the next connection." +
                (hideTurnedOn ? " Hide DS4 Controller was turned on." : string.Empty),
                false);

            mainWinVM.RefreshRuntimeState(App.rootHub);
            RefreshNativePs5SheetInputs();
            RefreshNativePs5Prerequisites();

            if (hideTurnedOn)
            {
                Util.LogAssistBackgroundTask(RestartServiceForExclusiveModeAsync());
            }
        }

        private void ConfirmAndTurnOffNativePs5Mode()
        {
            CompositeDeviceModel controller = mainWinVM.SelectedController;
            if (controller == null)
            {
                return;
            }

            int deviceIndex = controller.DevIndex;
            OutContType previous = Global.PreviousOutputContType[deviceIndex].Normalize();
            if (previous == OutContType.None ||
                NativePs5ModeViewModel.IsNativeOutput(previous))
            {
                previous = OutContType.ViiperX360;
            }

            NativePs5TurnOffDialog dialog = new NativePs5TurnOffDialog(
                previous.ToDisplayName() + " (virtual)")
            {
                Owner = this,
            };
            bool? result = dialog.ShowDialog();
            if (dialog.OpenOutputSlotsRequested)
            {
                ShowOutputSlotsTab();
                return;
            }

            if (result != true)
            {
                return;
            }

            mainWinVM.SelectedOutputController = previous;
            FlushOverviewQuickSettings(deviceIndex);
            AppLogger.LogToGui($"Controller {deviceIndex + 1}: Native PS5 mode off. " +
                $"Games see a virtual {previous.ToDisplayName()} on the next connection; " +
                "a virtual pad already running is not torn down.", false);
            mainWinVM.RefreshRuntimeState(App.rootHub);
        }

        private void ShowOutputSlotsTab()
        {
            for (DependencyObject node = slotManControl; node != null;
                node = LogicalTreeHelper.GetParent(node))
            {
                if (node is TabItem tab)
                {
                    mainTabCon.SelectedItem = tab;
                    return;
                }
            }
        }

        private void UseOscServerCk_Click(object sender, RoutedEventArgs e)
        {
            bool status = useOscServerCk.IsChecked == true;
            App.rootHub.ChangeOSCListenerStatus(status);
        }

        private void OscServerNetworkCk_Click(object sender, RoutedEventArgs e)
        {
            // Only a new socket listens on the other addresses.
            if (App.rootHub.oscListener != null)
            {
                App.rootHub.ChangeOSCListenerStatus(false);
                App.rootHub.ChangeOSCListenerStatus(true);
            }
        }

        private void UseOscSenderCk_Click(object sender, RoutedEventArgs e)
        {
            bool status = useOscSenderCk.IsChecked == true;
            App.rootHub.ChangeOSCSenderStatus(status);
        }

        private async void UseUdpServerCk_Click(object sender, RoutedEventArgs e)
        {
            bool status = useUdpServerCk.IsChecked == true;
            if (!status)
            {
                App.rootHub.ChangeMotionEventStatus(status);
                await Task.Delay(200).ContinueWith((t) =>
                {
                    App.rootHub.ChangeUDPStatus(status);
                });
            }
            else
            {
                Program.rootHub.ChangeUDPStatus(status);
                await Task.Delay(200).ContinueWith((t) =>
                {
                    App.rootHub.ChangeMotionEventStatus(status);
                });
            }
        }

        private void ProfFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(Global.appdatapath + "\\Profiles");
            startInfo.UseShellExecute = true;
            try
            {
                using (Process temp = Process.Start(startInfo))
                {
                }
            }
            catch { }
        }

        private void DataFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                using Process process = Process.Start(new ProcessStartInfo(
                    Global.appdatapath)
                {
                    UseShellExecute = true,
                });
            }
            catch { }
        }

        private void ImportSettingsBtn_Click(object sender, RoutedEventArgs e) =>
            SettingsImportWorkflow.Run(this);

        private void ControlPanelBtn_Click(object sender, RoutedEventArgs e)
        {
            Process.Start("control", "joy.cpl");
        }

        private async void DriverSetupBtn_Click(object sender, RoutedEventArgs e)
        {
            // The setup window runs in a separate process, not elevated: it
            // only opens download pages, and VIIPER setup asks for
            // administrator rights itself. Running it elevated let it start the
            // user-writable viiper.exe as administrator. Waiting for it used to
            // block this window's message loop for as long as it stayed open
            // ("Not Responding"), and the controller service stayed stopped
            // afterwards.
            driverSetupBtn.IsEnabled = false;
            StartStopBtn.IsEnabled = false;
            bool wasRunning = App.rootHub.running;
            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = Global.exelocation;
                startInfo.Arguments = "-driverinstall";
                startInfo.UseShellExecute = true;

                Process temp = Process.Start(startInfo);
                if (temp == null)
                {
                    return;
                }

                using (temp)
                {
                    if (wasRunning)
                    {
                        await Task.Run(() => App.rootHub.Stop());
                    }

                    await temp.WaitForExitAsync();
                }

                Global.RefreshHidHideInfo();
                Global.RefreshFakerInputInfo();
                settingsWrapVM.DriverCheckRefresh();

                if (wasRunning && !App.rootHub.running)
                {
                    Task restart = Task.Run(() => App.rootHub.Start());
                    // A failed restart is logged by LogAssistBackgroundTask;
                    // it is not a failure to start driver setup.
                    Util.LogAssistBackgroundTask(restart);
                    await restart.ContinueWith(_ => { }, TaskScheduler.Default);
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui("Driver setup could not be started: " + ex.Message, true);
            }
            finally
            {
                driverSetupBtn.IsEnabled = true;
                StartStopBtn.IsEnabled = true;
            }
        }

        private void ViiperSetupBtn_Click(object sender, RoutedEventArgs e)
        {
            ViiperSetupManager.LaunchInstaller(ViiperSetupManager.GetStatus(), this);
        }

        private void BackendUpdateBtn_Click(object sender, RoutedEventArgs e)
        {
            bool launched = ViiperSetupManager.TryLaunchInstaller(
                ViiperSetupManager.GetStatus(), this, out string message,
                out MessageBoxImage image, backendUpdateNotice.BackendOnly);
            // Until ViiperSetupManager_InstallerFinished.
            backendUpdateNotice.IsBusy = launched;
            if (message != null)
            {
                MessageBox.Show(this, message, "VIIPER setup",
                    MessageBoxButton.OK, image);
            }
        }

        private void BackendUpdateLaterBtn_Click(object sender, RoutedEventArgs e) =>
            backendUpdateNotice.Dismiss();

        private void ViiperRefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            RefreshViiperStatusText(recheckDriver: true);
        }

        private void ViiperDriverRecheckBtn_Click(object sender, RoutedEventArgs e)
        {
            RefreshViiperStatusText(recheckDriver: true);
        }

        /// <summary>
        /// Refreshes the whole VIIPER section off the dispatcher thread.
        ///
        /// <para>Everything behind it is slow enough to be felt on the UI
        /// thread: a TCP ping with a one-second timeout, a Task Scheduler
        /// query, and — since the driver gate was wired into readiness — a
        /// SetupAPI enumeration plus catalog trust verification. All of it is
        /// read-only.</para>
        /// </summary>
        /// <param name="recheckDriver">
        /// True for the user-initiated re-check, which discards the session's
        /// cached driver validation. False for the initial load, which uses it.
        /// </param>
        private void RefreshViiperStatusText(bool recheckDriver = false)
        {
            if (viiperStatusText == null)
            {
                return;
            }

            ViiperDriverStatusViewModel driverStatus =
                settingsWrapVM?.ViiperDriverStatus;
            if (driverStatus != null)
            {
                driverStatus.IsBusy = true;
            }

            ViiperBackendStatusViewModel backendStatus =
                settingsWrapVM?.ViiperBackendStatus;
            if (backendStatus != null)
            {
                backendStatus.IsBusy = true;
            }

            Task.Run(() =>
            {
                ViiperDriverReadiness readiness = recheckDriver
                    ? ViiperSetupManager.RefreshDriverReadiness()
                    : ViiperSetupManager.DriverReadiness;
                ViiperPrerequisiteStatus status =
                    ViiperSetupManager.GetStatus(tryStartServer: false);
                ViiperAutostartStatus autostart = ViiperAutostart.Inspect();
                // Reuses the ping GetStatus just took, so the card and the
                // status line describe the same probe.
                ViiperUnownedBackendReport backendReport =
                    ViiperSetupManager.AssessUnownedBackend(status.ServerRunning);
                ViiperInstallerDecision<ViiperBackendUpdateAction> backendUpdate =
                    ViiperBackendUpdate.Inspect(status.ViiperPath, unattended: false);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (backendUpdateNotice.Apply(backendUpdate))
                    {
                        AppLogger.LogToGui(backendUpdateNotice.Headline + ". " +
                            backendUpdateNotice.Text, false);
                    }

                    ApplyViiperStatusText(status);
                    ApplyViiperAutostart(autostart);
                    if (driverStatus != null)
                    {
                        driverStatus.Apply(readiness);
                        driverStatus.IsBusy = false;
                    }

                    if (backendStatus != null)
                    {
                        backendStatus.Apply(backendReport);
                        backendStatus.IsBusy = false;
                    }

                    // The same probe answers the Overview card's two
                    // expensive questions; no second SetupAPI pass.
                    mainWinVM.ApplyNativePs5Prerequisites(readiness, status.Ready);
                    RefreshNativePs5SheetInputs();

                    ApplyViiperConsentText(readiness);
                }));
            });
        }

        /// <summary>
        /// The (d) affordance: stop a backend this session does not own,
        /// with consent. The confirmation body names what the backend is
        /// holding and what happens if that turns out to be another
        /// program's live controller; the commit-time gate inside
        /// <see cref="ViiperSetupManager.StopUnownedBackend"/> re-checks the
        /// state, so a stale card cannot stop a backend that no longer
        /// qualifies.
        /// </summary>
        private void ViiperStopUnownedBtn_Click(object sender, RoutedEventArgs e)
        {
            ViiperBackendStatusViewModel backendStatus =
                settingsWrapVM?.ViiperBackendStatus;
            if (backendStatus == null || !backendStatus.ShowStopButton)
            {
                return;
            }

            bool confirmed = MessageBox.Show(this,
                backendStatus.BuildStopConfirmationBody(),
                "Stop VIIPER backend",
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!confirmed)
            {
                return;
            }

            backendStatus.IsBusy = true;
            Task.Run(() =>
            {
                ViiperUnownedBackendStopOutcome outcome =
                    ViiperSetupManager.StopUnownedBackend(
                        message => AppLogger.LogToGui(message, false));
                ViiperUnownedBackendReport after =
                    ViiperSetupManager.AssessUnownedBackend();

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    backendStatus.Apply(after);
                    backendStatus.ApplyStopOutcome(outcome);
                    backendStatus.IsBusy = false;
                }));
            });
        }

        /// <summary>
        /// Fills the consent card's explanatory lines from the readiness the
        /// same pass produced, so the card names the package the driver-status
        /// card above it just reported.
        /// </summary>
        private void ApplyViiperConsentText(ViiperDriverReadiness readiness)
        {
            if (viiperConsentIntroText == null)
            {
                return;
            }

            viiperConsentIntroText.Text =
                ViiperExperimentalDisclosure.InstalledPackageLine(readiness);
            viiperExperimentalAckText.Text =
                ViiperExperimentalDisclosure.AcknowledgementSummary;
            viiperAudioEndpointsText.Text =
                ViiperExperimentalDisclosure.AudioClassSummary;
        }

        /// <summary>
        /// The one-time acknowledgement, from the switch rather than from a
        /// device-connect path.
        ///
        /// <para>The checkbox binding is <c>OneWay</c>, so nothing is recorded
        /// until this handler says so and the box snaps back on its own if the
        /// user declines. Turning consent <i>off</i> needs no dialog: revoking
        /// permission is never the risky direction.</para>
        /// </summary>
        private void ViiperExperimentalAckCk_Checked(object sender, RoutedEventArgs e)
        {
            bool requested = viiperExperimentalAckCk.IsChecked == true;
            if (!ConsentSwitchMoved(requested,
                settingsWrapVM?.ViiperExperimentalAcknowledged))
            {
                return;
            }

            if (requested && !ConfirmExperimentalAcknowledgement())
            {
                viiperExperimentalAckCk.IsChecked = false;
                AppLogger.LogToGui(
                    "Virtual controller output stays off: the experimental " +
                    "kernel driver notice was declined.", false);
                return;
            }

            settingsWrapVM.ViiperExperimentalAcknowledged = requested;
            // A consent decision is worth one line: it is the record of what
            // the user was shown and what they answered.
            AppLogger.LogToGui(requested
                ? "Virtual controller output enabled; the experimental kernel driver notice was accepted."
                : "Virtual controller output disabled.", false);
            slotManControl.RefreshGateBanner();
        }

        /// <summary>
        /// The audio-class switch. On by default; the gate still refuses audio
        /// endpoints on a usbip-win2 release without the upstream fix, and the
        /// one-time experimental notice says so.
        /// </summary>
        private void ViiperAudioEndpointsCk_Checked(object sender, RoutedEventArgs e)
        {
            bool requested = viiperAudioEndpointsCk.IsChecked == true;
            if (!ConsentSwitchMoved(requested,
                settingsWrapVM?.AllowExperimentalAudioEndpoints))
            {
                return;
            }

            settingsWrapVM.AllowExperimentalAudioEndpoints = requested;
            AppLogger.LogToGui(requested
                ? "Virtual audio endpoints turned on. Applies to the next controller connection."
                : "Virtual audio endpoints turned off. Endpoints that are already running are left alone.",
                false);
            slotManControl.RefreshGateBanner();
        }

        /// <summary>
        /// Whether a <c>Checked</c>/<c>Unchecked</c> notification represents a
        /// user moving a consent switch, rather than the box catching up with
        /// what is already stored.
        ///
        /// <para><b>Why these handlers and not <c>Click</c>.</b> A consent gate
        /// must be impossible to flip without the disclosure, and <c>Click</c>
        /// only covers the input paths WPF routes through <c>OnClick</c>. These
        /// two events fire on the state change itself, whatever moved it, so
        /// there is no way to end up with the box ticked and consent
        /// unrecorded.</para>
        ///
        /// <para>The cost of that is three echoes to filter, all handled by the
        /// same comparison: the binding applying a stored <c>true</c> at
        /// startup, this handler writing the value it just decided, and the
        /// corrective un-tick after a decline. In each case the requested value
        /// already equals the stored one, so nothing is asked twice.</para>
        /// </summary>
        private static bool ConsentSwitchMoved(bool requested, bool? stored) =>
            stored.HasValue && requested != stored.Value;

        private bool ConfirmExperimentalAcknowledgement() =>
            MessageBox.Show(this,
                ViiperExperimentalDisclosure.AcknowledgementBody,
                ViiperExperimentalDisclosure.AcknowledgementTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;

        private void ApplyViiperStatusText(ViiperPrerequisiteStatus status)
        {
            if (viiperStatusText == null)
            {
                return;
            }

            viiperStatusText.Text = $"{status.DisplayText}. {status.ComponentSummary}." +
                backendUpdateNotice.StatusSuffix;
        }

        /// <summary>
        /// Read-only report of VIIPER's own logon entries. Detection runs on
        /// its own; the removal button only becomes visible when there is
        /// something to remove, and removes nothing until it is clicked.
        /// </summary>
        private void RefreshViiperAutostartText()
        {
            if (viiperAutostartText == null)
            {
                return;
            }

            ApplyViiperAutostart(ViiperAutostart.Inspect());
        }

        private void ApplyViiperAutostart(ViiperAutostartStatus autostart)
        {
            if (viiperAutostartText == null)
            {
                return;
            }

            viiperAutostartText.Text = autostart.DisplayText;
            viiperAutostartRemoveBtn.Visibility = autostart.Any
                ? Visibility.Visible
                : Visibility.Collapsed;
            viiperAutostartRemoveBtn.Tag = autostart;
        }

        /// <summary>
        /// Produces exactly the report the <c>-viiperdriverdiagnostic</c>
        /// command produces, saves it under %TEMP%, shows it in a copyable
        /// window, and refreshes the card from the same pass so the two can
        /// never disagree.
        /// </summary>
        private void ViiperDriverDiagnosticBtn_Click(object sender, RoutedEventArgs e)
        {
            ViiperDriverStatusViewModel driverStatus =
                settingsWrapVM?.ViiperDriverStatus;
            if (driverStatus == null)
            {
                return;
            }

            driverStatus.IsBusy = true;
            Task.Run(() =>
            {
                ViiperDriverDiagnosticRun run =
                    ViiperDriverValidationCommand.RunDiagnostic();
                ViiperDriverReadiness readiness = run.Report == null
                    ? null
                    : ViiperDriverReadinessProvider.Default.Adopt(run.Report);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    driverStatus.ApplyDiagnostic(run);
                    if (readiness != null)
                    {
                        driverStatus.Apply(readiness);
                    }

                    driverStatus.IsBusy = false;
                    ViiperDriverValidationCommand.ShowReportWindow(run.Text, this);
                }));
            });
        }

        private void ViiperDriverCopyReportBtn_Click(object sender, RoutedEventArgs e)
        {
            string text = settingsWrapVM?.ViiperDriverStatus?.ReportText;
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                Clipboard.SetText(text);
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui(
                    "Could not copy the VIIPER driver report: " + ex.Message,
                    true);
            }
        }

        private void ViiperDriverOpenReportBtn_Click(object sender, RoutedEventArgs e)
        {
            string path = settingsWrapVM?.ViiperDriverStatus?.ReportFilePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            Util.StartProcessHelper(path);
        }

        private void ViiperAutostartRemoveBtn_Click(object sender, RoutedEventArgs e)
        {
            if (viiperAutostartRemoveBtn.Tag is not ViiperAutostartStatus autostart ||
                !autostart.Any)
            {
                return;
            }

            string entries = string.Join(Environment.NewLine,
                autostart.Entries.Select(entry =>
                    "- " + entry.Description + " -> " + entry.Target));
            MessageBoxResult answer = MessageBox.Show(this,
                "Remove VIIPER's own startup entries?" + Environment.NewLine +
                Environment.NewLine + entries + Environment.NewLine +
                Environment.NewLine +
                "These belong to the VIIPER install, not to " +
                ProductInfo.ProductName + ". Removing them stops VIIPER " +
                "launching at logon; " + ProductInfo.ProductName +
                " will still start it on demand. VIIPER itself is not " +
                "uninstalled.",
                "VIIPER autostart", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            IReadOnlyList<string> outcomes =
                ViiperAutostart.Remove(autostart.Entries);
            foreach (string outcome in outcomes)
            {
                AppLogger.LogToGui("VIIPER autostart: " + outcome, false);
            }

            RefreshViiperAutostartText();
            MessageBox.Show(this,
                string.Join(Environment.NewLine, outcomes),
                "VIIPER autostart", MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void CheckUpdatesBtn_Click(object sender, RoutedEventArgs e)
        {
            Task.Run(() =>
            {
                try
                {
                    if (Changelog.CheckNewerReleaseExists(out string releaseTag, false))
                        DisplayUpdaterWindow(releaseTag);
                    else
                        Dispatcher.Invoke(() => MessageBox.Show(Properties.Resources.UpToDate, ProductInfo.ProductName));
                }
                catch
                {
                    Dispatcher.Invoke(() => MessageBox.Show(Strings.FailedToRetrieveLatestVersion, ProductInfo.ProductName));
                    // bubble the exception up to allow to see what's wrong in the log
                    throw;
                }
            });
        }

        private void ImportProfBtn_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dialog = new OpenFileDialog();
            dialog.AddExtension = true;
            dialog.DefaultExt = ".xml";
            dialog.Filter = $"{ProductInfo.ProductName} Profile (*.xml)|*.xml";
            dialog.Title = "Select Profile to Import File";
            if (Global.appdatapath != Global.exedirpath)
                dialog.InitialDirectory = Path.Combine(Global.appDataPpath, "Profiles");
            else
                dialog.InitialDirectory = Global.exedirpath + @"\Profiles\";

            if (dialog.ShowDialog() == true)
            {
                string[] files = dialog.FileNames;
                for (int i = 0, arlen = files.Length; i < arlen; i++)
                {
                    string profilename = System.IO.Path.GetFileName(files[i]);
                    string basename = System.IO.Path.GetFileNameWithoutExtension(files[i]);
                    string destination = Path.Combine(Global.appdatapath, "Profiles", profilename);
                    // The dialog opens in the Profiles folder; picking a file
                    // there copied it onto itself and closed the app. An
                    // existing profile was replaced without asking.
                    if (string.Equals(Path.GetFullPath(files[i]), Path.GetFullPath(destination),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show(this, $"\"{basename}\" is already one of your profiles.",
                            "Import Profile", MessageBoxButton.OK, MessageBoxImage.Information);
                        continue;
                    }

                    bool replacing = File.Exists(destination);
                    if (replacing && MessageBox.Show(this,
                            $"A profile named \"{basename}\" already exists. Replace it with the imported file?",
                            "Import Profile", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                            MessageBoxResult.No) != MessageBoxResult.Yes)
                    {
                        continue;
                    }

                    // A profile can start a program each time it is selected (from
                    // the controller list or an auto profile). Shared profiles
                    // used to be imported with that program unseen.
                    XmlDocument importedDoc = TryReadImportedProfile(files[i],
                        out string launchProgram);
                    bool removeLaunchProgram = false;
                    if (!string.IsNullOrWhiteSpace(launchProgram))
                    {
                        MessageBoxResult keep = MessageBox.Show(this,
                            $"\"{basename}\" starts this program every time the profile is selected:\n\n" +
                            $"{launchProgram}\n\nKeep it? Choose No to import the profile without it.",
                            "Import Profile", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning,
                            MessageBoxResult.No);
                        if (keep == MessageBoxResult.Cancel)
                        {
                            continue;
                        }

                        removeLaunchProgram = keep == MessageBoxResult.No;
                    }

                    try
                    {
                        if (removeLaunchProgram && importedDoc != null)
                        {
                            importedDoc.SelectSingleNode("/*/LaunchProgram").InnerText = string.Empty;
                            ProfileImport.Write(files[i], destination, importedDoc);
                        }
                        else
                        {
                            ProfileImport.Write(files[i], destination, null);
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                        ex is XmlException)
                    {
                        MessageBox.Show(this, $"Thrum could not import \"{basename}\": {ex.Message}",
                            "Import Profile", MessageBoxButton.OK, MessageBoxImage.Warning);
                        continue;
                    }

                    profileListHolder.AddProfileSort(basename);
                    if (replacing)
                    {
                        // Controllers using the replaced profile would otherwise
                        // keep the old settings and save them back over it.
                        for (int slot = 0; slot < ControlService.CURRENT_DS4_CONTROLLER_LIMIT; slot++)
                        {
                            int deviceIndex = slot;
                            DS4Device device = App.rootHub.DS4Controllers[deviceIndex];
                            if (device != null && !Global.useTempProfile[deviceIndex] &&
                                string.Equals(Global.ProfilePath[deviceIndex], basename, StringComparison.OrdinalIgnoreCase))
                            {
                                device.RunWithReportingPaused(() =>
                                    Global.LoadProfile(deviceIndex, false, App.rootHub));
                            }
                        }
                    }
                }
            }
        }

        private static XmlDocument TryReadImportedProfile(string path, out string launchProgram)
        {
            launchProgram = null;
            try
            {
                XmlDocument doc = new XmlDocument { XmlResolver = null };
                using XmlReader reader = XmlReader.Create(path, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                });
                doc.Load(reader);
                launchProgram = doc.SelectSingleNode("/*/LaunchProgram")?.InnerText;
                return doc;
            }
            catch (Exception ex) when (ex is XmlException || ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                // Imported as before; loading it reports the problem.
                return null;
            }
        }

        private void ExportProfBtn_Click(object sender, RoutedEventArgs e)
        {
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                SaveFileDialog dialog = new SaveFileDialog();
                dialog.AddExtension = true;
                dialog.DefaultExt = ".xml";
                dialog.Filter = $"{ProductInfo.ProductName} Profile (*.xml)|*.xml";
                dialog.Title = "Select Profile to Export File";
                dialog.FileName = entity.Name + ".xml";
                // The profile used to be opened before the dialog and left open
                // on Cancel, which blocked saving, renaming or deleting it.
                if (dialog.ShowDialog() == true)
                {
                    try
                    {
                        File.Copy(Path.Combine(Global.appdatapath, "Profiles", entity.Name + ".xml"),
                            dialog.FileName, true);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        MessageBox.Show(this, $"Thrum could not export \"{entity.Name}\": {ex.Message}",
                            "Export Profile", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
        }

        private void DupProfBtn_Click(object sender, RoutedEventArgs e)
        {
            string filename = "";
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                filename = entity.Name;
                dupBox.OldFilename = filename;
                dupBoxBar.Visibility = Visibility.Visible;
                dupBox.Save -= DupBox_Save;
                dupBox.Cancel -= DupBox_Cancel;
                dupBox.Save += DupBox_Save;
                dupBox.Cancel += DupBox_Cancel;
            }
        }

        private void DupBox_Cancel(object sender, EventArgs e)
        {
            dupBoxBar.Visibility = Visibility.Collapsed;
        }

        private void DupBox_Save(DupBox sender, string profilename)
        {
            profileListHolder.AddProfileSort(profilename);
            dupBoxBar.Visibility = Visibility.Collapsed;
        }

        private void DeleteProfBtn_Click(object sender, RoutedEventArgs e)
        {
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                string filename = entity.Name;
                if (MessageBox.Show(Properties.Resources.ProfileCannotRestore.Replace("*Profile name*", "\"" + filename + "\""),
                    Properties.Resources.DeleteProfile,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    if (!profileListHolder.DeleteProfile(entity))
                    {
                        MessageBox.Show(this,
                            $"The profile \"{filename}\" could not be deleted. Another program may be using its file. Close that program and try again.",
                            Properties.Resources.DeleteProfile, MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
        }

        private void SelectProfCombo_KeyDown(object sender, KeyEventArgs e)
        {
            e.Handled = true;
        }

        private void MainDS4Window_StateChanged(object _sender, EventArgs _e)
        {
            CheckMinStatus();
        }

        public void CheckMinStatus()
        {
            bool minToTask = Global.MinToTaskbar;
            if (WindowState == WindowState.Minimized && !minToTask)
            {
                Hide();
                showAppInTaskbar = false;
            }
            else if (WindowState == WindowState.Normal && !minToTask)
            {
                Show();
                showAppInTaskbar = true;
            }
        }

        private void MainDS4Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (WindowState != WindowState.Minimized && preserveSize && !IsInitialShow)
            {
                if (WindowPlacementHelper.TryGetPlacement(this, out var result))
                {
                    Global.FormWidth = result.Right - result.Left;
                    Global.FormHeight = result.Bottom - result.Top;
                }
            }
        }

        private void MainDS4Window_LocationChanged(object sender, EventArgs e)
        {
            if (WindowPlacementHelper.TryGetPlacement(this, out var result))
            {
                Global.FormLocationX = result.Left;
                Global.FormLocationY = result.Top;
            }
        }

        private void SwipeTouchCk_Click(object sender, RoutedEventArgs e)
        {
            bool status = swipeTouchCk.IsChecked == true;
            ChangeHotkeysStatus(status);
        }

        private void EditProfBtn_Click(object sender, RoutedEventArgs e)
        {
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                ShowProfileEditor(Global.TEST_PROFILE_INDEX, entity);
            }
        }

        private void ProfileEditor_Closed(object sender, EventArgs e)
        {
            ProfileEditor closingEditor = sender as ProfileEditor ?? editor;
            profDockPanel.Children.Remove(closingEditor);
            profilesBrowserPanel.Visibility = Visibility.Visible;
            profOptsToolbar.Visibility = Visibility.Visible;
            profilesListBox.Visibility = Visibility.Visible;
            preserveSize = true;
            if (closingEditor != null && !closingEditor.Keepsize)
            {
                this.Width = oldSize.Width;
                this.Height = oldSize.Height;
            }
            else
            {
                oldSize = new Size(Width, Height);
            }

            editor = null;
            ProfileEditSession.End();
            mainWinVM.ProfileEditorMode = false;
            mainWinVM.EditingProfileName = "Profile";
            mainWinVM.SetEditingControllerContext(null);
            mainWinVM.FullTabsEnabled = true;
            mainTabCon.SelectedIndex = profileEditorReturnTabIndex;
            //Task.Run(() => GC.Collect(0, GCCollectionMode.Forced, false));
        }

        private void NewProfListBtn_Click(object sender, RoutedEventArgs e)
        {
            ShowProfileEditor(Global.TEST_PROFILE_INDEX, null);
        }

        private async void ShowProfileEditor(int device, ProfileEntity entity = null)
        {
            if (editor != null || profileEditorLoading)
            {
                return;
            }

            Stopwatch openTimer = Stopwatch.StartNew();
            long previousPhaseMs = 0;
            void LogOpenPhase(string phase)
            {
                long totalMs = openTimer.ElapsedMilliseconds;
                // Developer timing, not a user-facing event: it was appearing
                // in the Log tab and the status line among real messages.
                // AppLogger.LogToGui is the only path to those, so this goes to
                // the debug listener instead and stays out of both.
                System.Diagnostics.Debug.WriteLine(
                    $"[ProfileEditorTiming] {phase}: " +
                    $"phase={totalMs - previousPhaseMs}ms total={totalMs}ms");
                previousPhaseMs = totalMs;
            }

            int controllerContextDevice =
                device >= 0 && device < ControlService.CURRENT_DS4_CONTROLLER_LIMIT
                    ? device
                    : mainWinVM.SelectedController?.DevIndex ?? -1;
            CompositeDeviceModel editingController = controllerContextDevice >= 0
                ? conLvViewModel.ControllerCol.FirstOrDefault(controller =>
                    controller.DevIndex == controllerContextDevice)
                : null;

            profileEditorLoading = true;
            // The editor reloads the slot from disk, which would lose quick edits
            // still waiting for the save timer.
            FlushOverviewQuickSettings(reloadProfile: false);
            FinishOverviewQuickSettings(device);
            ProfileEditSession.Begin(device);
            profileEditorReturnTabIndex = mainTabCon.SelectedIndex;
            profilesBrowserPanel.Visibility = Visibility.Collapsed;
            profOptsToolbar.Visibility = Visibility.Collapsed;
            profilesListBox.Visibility = Visibility.Collapsed;
            profileEditorLoadingPanel.Visibility = Visibility.Visible;
            mainWinVM.FullTabsEnabled = false;

            preserveSize = false;
            oldSize.Width = Width;
            oldSize.Height = Height;
            if (this.Width < DEFAULT_PROFILE_EDITOR_WIDTH)
            {
                this.Width = DEFAULT_PROFILE_EDITOR_WIDTH;
            }

            if (this.Height < DEFAULT_PROFILE_EDITOR_HEIGHT)
            {
                this.Height = DEFAULT_PROFILE_EDITOR_HEIGHT;
            }

            mainWinVM.EditingProfileName = entity?.Name ?? "New profile";
            mainWinVM.SetEditingControllerContext(editingController);
            mainWinVM.ProfileEditorMode = true;
            mainTabCon.SelectedItem = profilesTab;
            profileEditorNavigationChanging = true;
            mainWinVM.ProfileEditorNavigationIndex = 1;
            profileEditorNavigationChanging = false;
            LogOpenPhase("workspace prepared");

            try
            {
                // Let the editor workspace and loading state render before profile
                // parsing begins. Profile loading is file and XML heavy, and does
                // not need to block WPF's dispatcher.
                await Dispatcher.Yield(DispatcherPriority.Render);
                LogOpenPhase("loading view rendered");

                bool profileAlreadyLoaded = false;
                if (entity != null)
                {
                    if (device == Global.TEST_PROFILE_INDEX)
                    {
                        Global.ProfilePath[Global.TEST_PROFILE_INDEX] = entity.Name;
                    }

                    // Paused like every other reload path: unpaused, the pad was
                    // mapped with reset bindings for the length of the load.
                    DS4Device editedPad = device < ControlService.CURRENT_DS4_CONTROLLER_LIMIT ?
                        App.rootHub.DS4Controllers[device] : null;
                    bool loaded = Global.ProfileFileExists(entity.Name) && await Task.Run(() =>
                    {
                        ProfileEditSession.WaitForRunningLoad(device);
                        bool ran = false;
                        bool result = false;
                        editedPad?.HaltReportingRunAction(() =>
                        {
                            ran = true;
                            result = Global.LoadProfile(device, false, App.rootHub, false);
                        });

                        return ran ? result : Global.LoadProfile(device, false, App.rootHub, false);
                    });
                    if (!loaded)
                    {
                        // The editor would show other settings under this name,
                        // and saving them is refused.
                        throw new IOException($"The file of the profile \"{entity.Name}\" is missing, damaged, or in use by another program.");
                    }

                    profileAlreadyLoaded = true;
                }
                else
                {
                    await Task.Run(() => ProfileEditSession.WaitForRunningLoad(device));
                }
                LogOpenPhase("profile loaded");

                editor = new ProfileEditor(device, controllerContextDevice);
                LogOpenPhase("editor shell constructed");
                editor.CreatedProfile += Editor_CreatedProfile;
                editor.Closed += ProfileEditor_Closed;
                editor.ProfileNameChanged += Editor_ProfileNameChanged;
                editor.NavigationRequested += NavigateProfileEditor;
                editor.ShowAutoProfilesPaused(ProfileEditSession.IsEditingController &&
                    autoProfileHolder.AutoProfileColl.Count > 0);
                editor.Reload(device, entity, profileAlreadyLoaded);
                LogOpenPhase("editor bindings refreshed");

                profileEditorLoadingPanel.Visibility = Visibility.Collapsed;
                profDockPanel.Children.Add(editor);
                mainWinVM.EditingProfileName = editor.ProfileName;
                NavigateProfileEditor(1);
                await Dispatcher.Yield(DispatcherPriority.Render);
                LogOpenPhase("first frame rendered");
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Failed to open profile editor after " +
                    $"{openTimer.ElapsedMilliseconds}ms: {ex.Message}", true);
                profileEditorLoadingPanel.Visibility = Visibility.Collapsed;
                profilesBrowserPanel.Visibility = Visibility.Visible;
                profOptsToolbar.Visibility = Visibility.Visible;
                profilesListBox.Visibility = Visibility.Visible;
                mainWinVM.ProfileEditorMode = false;
                mainWinVM.EditingProfileName = "Profile";
                mainWinVM.SetEditingControllerContext(null);
                mainWinVM.FullTabsEnabled = true;
                mainTabCon.SelectedIndex = profileEditorReturnTabIndex;

                if (!preserveSize)
                {
                    Width = oldSize.Width;
                    Height = oldSize.Height;
                    preserveSize = true;
                }

                if (editor != null)
                {
                    profDockPanel.Children.Remove(editor);
                }

                editor = null;
                ProfileEditSession.End();
                MessageBox.Show(this, "Thrum could not open this profile.\n\n" + ex.Message,
                    ProductInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                profileEditorLoading = false;
            }
        }

        private void Editor_ProfileNameChanged(object sender, EventArgs e)
        {
            if (sender is ProfileEditor activeEditor && mainWinVM.ProfileEditorMode)
            {
                mainWinVM.EditingProfileName = activeEditor.ProfileName;
            }
        }

        private void Editor_CreatedProfile(ProfileEditor sender, string profile)
        {
            profileListHolder.AddProfileSort(profile);
            FindController(sender.DeviceNum)?.SwitchProfile(profile, fromEditor: true);
        }

        private void NotifyIcon_TrayMouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (!showAppInTaskbar)
            {
                Show();
            }

            WindowState = WindowState.Normal;
        }

        private void ProfilesListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                ShowProfileEditor(Global.TEST_PROFILE_INDEX, entity);
            }
        }

        private void Html5GameBtn_Click(object sender, RoutedEventArgs e)
        {
            Util.StartProcessHelper("https://gamepad-tester.com/");
        }

        private void HidHideBtn_Click(object sender, RoutedEventArgs e)
        {
            string path = Util.GetHidHideClientPath();
            if (!string.IsNullOrEmpty(path))
            {
                try
                {
                    ProcessStartInfo startInfo = new ProcessStartInfo(path);
                    startInfo.UseShellExecute = true;
                    using (Process proc = Process.Start(startInfo)) { }
                }
                catch { }
            }
        }

        private void FakeExeNameExplainBtn_Click(object sender, RoutedEventArgs e)
        {
            string message = Translations.Strings.CustomExeNameInfo;
            MessageBox.Show(message, "Custom Exe Name Info", MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void XinputCheckerBtn_Click(object sender, RoutedEventArgs e)
        {
            string path = System.IO.Path.Combine(Global.exedirpath, "Tools",
                "XInputChecker", "XInputChecker.exe");

            if (File.Exists(path))
            {
                try
                {
                    using (Process proc = Process.Start(path)) { }
                }
                catch { }
            }
        }

        private void ChecklogViewBtn_Click(object sender, RoutedEventArgs e)
        {
            ChangelogWindow changelogWin = new ChangelogWindow();
            changelogWin.ShowDialog();
        }

        private void DeviceOptionSettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            ControllerRegisterOptionsWindow optsWindow =
                new ControllerRegisterOptionsWindow(Program.rootHub.DeviceOptions, Program.rootHub);

            optsWindow.Owner = this;
            optsWindow.Show();
        }

        private void ViiperDebuggerBtn_Click(object sender, RoutedEventArgs e)
        {
            if (!Global.VerboseStartupLogging)
            {
                MessageBox.Show(this,
                    "Turn on Verbose logging before opening the VIIPER debugger.",
                    "VIIPER debugger",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            ViiperDebuggerWindow debuggerWindow = new ViiperDebuggerWindow
            {
                Owner = this,
            };
            debuggerWindow.Show();
        }

        private void RenameProfBtn_Click(object sender, RoutedEventArgs e)
        {
            if (profilesListBox.SelectedItem is ProfileEntity entity)
            {
                string filename = Path.Combine(Global.appdatapath,
                    "Profiles", $"{entity.Name}.xml");

                // Disallow renaming Default profile
                if (entity.Name == "Default")
                {
                    MessageBox.Show(this,
                        "The Default profile cannot be renamed. Duplicate it to get a copy with another name.",
                        ProductInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else if (!File.Exists(filename))
                {
                    MessageBox.Show(this,
                        $"The file of the profile \"{entity.Name}\" is missing, so it cannot be renamed.",
                        ProductInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    RenameProfileWindow renameWin = new RenameProfileWindow();
                    renameWin.ChangeProfileName(entity.Name);
                    bool? result = renameWin.ShowDialog();
                    if (result.HasValue && result.Value)
                    {
                        string problem = entity.RenameProfile(renameWin.RenameProfileVM.ProfileName);
                        profilesCollectionView?.Refresh();
                        trayIconVM.PopulateContextMenu();
                        if (problem != null)
                        {
                            MessageBox.Show(this, problem, ProductInfo.ProductName,
                                MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                }
            }
        }

        private bool ProfileMatchesSearch(object value)
        {
            if (value is not ProfileEntity profile)
            {
                return false;
            }

            string query = profilesSearchTextBox?.Text?.Trim();
            return string.IsNullOrEmpty(query) ||
                profile.Name?.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        private void ProfilesSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool hasQuery = !string.IsNullOrWhiteSpace(profilesSearchTextBox.Text);
            clearProfilesSearchBtn.Visibility = hasQuery
                ? Visibility.Visible
                : Visibility.Collapsed;
            profilesEmptyTitle.Text = hasQuery ? "No matching profiles" : "No profiles yet";
            profilesEmptyDescription.Text = hasQuery
                ? "Try a different profile name or clear the search."
                : "Create or import a profile to get started.";
            profilesCollectionView?.Refresh();
        }

        private void ClearProfilesSearchBtn_Click(object sender, RoutedEventArgs e)
        {
            profilesSearchTextBox.Clear();
            profilesSearchTextBox.Focus();
        }

        private void ProcessPriorityComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            using var process = Process.GetCurrentProcess();
            var s = (ComboBox)sender;
            if (s.SelectedItem is not ProcessPriorityClass selectedPriority)
            {
                return;
            }

            process.PriorityClass = selectedPriority;
        }
    }

    public class ImageLocationPaths
    {
        public string NewProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("NewProfileImg")}"; }
        public event EventHandler NewProfileChanged;

        public string EditProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("EditImg")}"; }
        public event EventHandler EditProfileChanged;

        public string DeleteProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("DeleteImg")}"; }
        public event EventHandler DeleteProfileChanged;

        public string DuplicateProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("CopyImg")}"; }
        public event EventHandler DuplicateProfileChanged;

        public string ExportProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("ExportImg")}"; }
        public event EventHandler ExportProfileChanged;

        public string ImportProfile { get => $"{Global.RESOURCES_PREFIX}/{App.Current.FindResource("ImportImg")}"; }
        public event EventHandler ImportProfileChanged;

        public ImageLocationPaths()
        {
            App current = App.Current as App;
            if (current != null)
            {
                current.ThemeChanged += Current_ThemeChanged;
            }
        }

        private void Current_ThemeChanged(object sender, EventArgs e)
        {
            NewProfileChanged?.Invoke(this, EventArgs.Empty);
            EditProfileChanged?.Invoke(this, EventArgs.Empty);
            DeleteProfileChanged?.Invoke(this, EventArgs.Empty);
            DuplicateProfileChanged?.Invoke(this, EventArgs.Empty);
            ExportProfileChanged?.Invoke(this, EventArgs.Empty);
            ImportProfileChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
