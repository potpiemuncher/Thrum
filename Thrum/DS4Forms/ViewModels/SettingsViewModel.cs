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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using DS4Windows;
using static DS4Windows.Util;
using Microsoft.Win32;

namespace DS4WinWPF.DS4Forms.ViewModels
{
    public class SettingsViewModel
    {
        /// <summary>
        /// The usbip-win2 driver-status card. Constructed empty: it reads
        /// nothing until the view calls Load, so opening Settings never pays
        /// for a driver enumeration on the dispatcher thread.
        /// </summary>
        public ViiperDriverStatusViewModel ViiperDriverStatus { get; } =
            new ViiperDriverStatusViewModel();

        /// <summary>
        /// The backend-process card: who the running backend belongs to, what
        /// it is holding, and — for one it can prove unowned and not serving
        /// this session — the stop affordance. Same lazy construction as the
        /// driver card, for the same reason.
        /// </summary>
        public ViiperBackendStatusViewModel ViiperBackendStatus { get; } =
            new ViiperBackendStatusViewModel();

        // Re-Enable Ex Mode
        public bool HideDS4Controller
        {
            get => DS4Windows.Global.UseExclusiveMode;
            set => DS4Windows.Global.UseExclusiveMode = value;
        }

        public bool SwipeTouchSwitchProfile { get => DS4Windows.Global.SwipeProfiles;
            set => DS4Windows.Global.SwipeProfiles = value; }

        private bool runAtStartup;
        public bool RunAtStartup
        {
            get => runAtStartup;
            set
            {
                runAtStartup = value;
                RunAtStartupChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler RunAtStartupChanged;

        private bool runStartProg;
        public bool RunStartProg
        {
            get => runStartProg;
            set
            {
                runStartProg = value;
                RunStartProgChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler RunStartProgChanged;

        public ImageSource questionMarkSource;
        public ImageSource QuestionMarkSource { get => questionMarkSource; }

        private Visibility _isProfileChangedCheckVisible;

        public Visibility IsProfileChangedCheckVisible
        {
            get => _isProfileChangedCheckVisible;
            private set
            {
                _isProfileChangedCheckVisible = value;
                IsProfileChangedCheckVisibleChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler IsProfileChangedCheckVisibleChanged;

        public bool ProfileChangedNotification
        {
            get => Global.ProfileChangedNotification;
            set => Global.ProfileChangedNotification = value;
        }

        public int ShowNotificationsIndex
        {
            get => DS4Windows.Global.Notifications;
            set
            {
                Global.Notifications = value;
                // display only when all notifications are on
                IsProfileChangedCheckVisible = value == 2 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public bool DisconnectBTStop { get => DS4Windows.Global.DCBTatStop; set => DS4Windows.Global.DCBTatStop = value; }
        public bool FlashHighLatency { get => DS4Windows.Global.FlashWhenLate; set => DS4Windows.Global.FlashWhenLate = value; }
        public int FlashHighLatencyAt { get => DS4Windows.Global.FlashWhenLateAt; set => DS4Windows.Global.FlashWhenLateAt = value; }
        public bool StartMinimize { get => DS4Windows.Global.StartMinimized; set => DS4Windows.Global.StartMinimized = value; }
        public bool MinimizeToTaskbar { get => DS4Windows.Global.MinToTaskbar; set => DS4Windows.Global.MinToTaskbar = value; }
        public bool CloseMinimizes { get => DS4Windows.Global.CloseMini; set => DS4Windows.Global.CloseMini = value; }
        public bool QuickCharge { get => DS4Windows.Global.QuickCharge; set => DS4Windows.Global.QuickCharge = value; }
        public bool VerboseStartupLogging
        {
            get => DS4Windows.Global.VerboseStartupLogging;
            set
            {
                if (DS4Windows.Global.VerboseStartupLogging == value)
                {
                    return;
                }

                DS4Windows.Global.VerboseStartupLogging = value;
                DS4Windows.Global.Save();
            }
        }

        /// <summary>
        /// Saved on change rather than on exit, because the setting is read
        /// during exit: relying on save-on-exit would mean a change made in
        /// this session governs the session after it, not this one.
        /// </summary>
        public bool StopViiperBackendOnExit
        {
            get => DS4Windows.Global.StopViiperBackendOnExit;
            set
            {
                if (DS4Windows.Global.StopViiperBackendOnExit == value)
                {
                    return;
                }

                DS4Windows.Global.StopViiperBackendOnExit = value;
                DS4Windows.Global.Save();
            }
        }

        /// <summary>
        /// Recorded consent that virtual controllers run on an experimental
        /// third-party kernel driver.
        ///
        /// <para>Saved immediately, like the setting above and for the same
        /// reason: the gate reads it on the next device connection, which can
        /// happen long before this session's settings would otherwise be
        /// written. The view is responsible for having shown
        /// <see cref="DS4Windows.ViiperExperimentalDisclosure.AcknowledgementBody"/>
        /// before setting this to true; a silent set records consent nobody
        /// gave.</para>
        /// </summary>
        public bool ViiperExperimentalAcknowledged
        {
            get => DS4Windows.Global.ViiperExperimentalAcknowledged;
            set
            {
                if (DS4Windows.Global.ViiperExperimentalAcknowledged == value)
                {
                    return;
                }

                DS4Windows.Global.ViiperExperimentalAcknowledged = value;
                DS4Windows.Global.Save();
                ViiperGateConsentChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Whether virtual USB audio and microphone endpoints may be created.
        /// Default on; see
        /// <see cref="DS4Windows.Global.AllowExperimentalAudioEndpoints"/>.
        ///
        /// <para>Turning this off is a decision about future connections only.
        /// Nothing here disconnects a live endpoint, because tearing one down is
        /// precisely the operation the kernel defect is reached through.</para>
        /// </summary>
        public bool AllowExperimentalAudioEndpoints
        {
            get => DS4Windows.Global.AllowExperimentalAudioEndpoints;
            set
            {
                if (DS4Windows.Global.AllowExperimentalAudioEndpoints == value)
                {
                    return;
                }

                DS4Windows.Global.AllowExperimentalAudioEndpoints = value;
                DS4Windows.Global.Save();
                ViiperGateConsentChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Raised when either consent flag moves, so views showing the gate's
        /// answer (the Output Slots banner) can re-ask instead of going stale.
        /// </summary>
        public event EventHandler ViiperGateConsentChanged;

        public int IconChoiceIndex
        {
            get => (int)DS4Windows.Global.UseIconChoice;
            set
            {
                int temp = (int)DS4Windows.Global.UseIconChoice;
                if (temp == value) return;
                DS4Windows.Global.UseIconChoice = (DS4Windows.TrayIconChoice)value;
                IconChoiceIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler IconChoiceIndexChanged;

        public int AppChoiceIndex
        {
            get => (int)DS4Windows.Global.UseCurrentTheme;
            set
            {
                int temp = (int)DS4Windows.Global.UseCurrentTheme;
                if (temp == value) return;
                DS4Windows.Global.UseCurrentTheme = (DS4Windows.AppThemeChoice)value;
                AppChoiceIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler AppChoiceIndexChanged;

        public bool CheckForUpdates
        {
            get => DS4Windows.Global.CheckWhen > 0;
            set
            {
                DS4Windows.Global.CheckWhen = value ? 24 : 0;
                CheckForNoUpdatesWhen();
            }
        }
        public event EventHandler CheckForUpdatesChanged;

        public int CheckEvery
        {
            get
            {
                int temp = DS4Windows.Global.CheckWhen;
                if (temp > 23)
                {
                    temp = temp / 24;
                }
                return temp;
            }
            set
            {
                int temp;
                if (checkEveryUnitIdx == 0 && value < 24)
                {
                    temp = DS4Windows.Global.CheckWhen;
                    if (temp != value)
                    {
                        DS4Windows.Global.CheckWhen = value;
                        CheckForNoUpdatesWhen();
                    }
                }
                else if (checkEveryUnitIdx == 1)
                {
                    temp = DS4Windows.Global.CheckWhen / 24;
                    if (temp != value)
                    {
                        DS4Windows.Global.CheckWhen = value * 24;
                        CheckForNoUpdatesWhen();
                    }
                }
            }
        }
        public event EventHandler CheckEveryChanged;

        private int checkEveryUnitIdx = 1;
        public int CheckEveryUnit
        {
            get
            {
                return checkEveryUnitIdx;
            }
            set
            {
                if (checkEveryUnitIdx == value) return;
                checkEveryUnitIdx = value;
                CheckEveryUnitChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler CheckEveryUnitChanged;

        public bool UseOSCServer
        {
            get => DS4Windows.Global.isUsingOSCServer();
            set
            {
                if (DS4Windows.Global.isUsingOSCServer() == value) return;
                DS4Windows.Global.setUsingOSCServer(value);
                UseOSCServerChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UseOSCServerChanged;
        public int OscPort { get => DS4Windows.Global.getOSCServerPortNum(); set => DS4Windows.Global.setOSCServerPort(value); }
        public bool OscServerOpenToNetwork { get => DS4Windows.Global.isOSCServerOpenToNetwork(); set => DS4Windows.Global.setOSCServerOpenToNetwork(value); }
        
        public bool InterpretingOscMonitoring { get => DS4Windows.Global.isInterpretingOscMonitoring(); set => DS4Windows.Global.setInterpretingOscMonitoring(value); }

        public bool UseOSCSender
        {
            get => DS4Windows.Global.isUsingOSCSender();
            set
            {
                if (DS4Windows.Global.isUsingOSCSender() == value) return;
                DS4Windows.Global.setUsingOSCSender(value);
                UseOSCSenderChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UseOSCSenderChanged;
        public int OscSendPort { get => DS4Windows.Global.getOSCSenderPortNum(); set => DS4Windows.Global.setOSCSenderPort(value); }

        public string OscSenderAddress
        {
            get => DS4Windows.Global.getOSCSenderAddress();
            set => DS4Windows.Global.setOSCSenderAddress(value);
        }


        public bool UseUDPServer
        {
            get => DS4Windows.Global.isUsingUDPServer();
            set
            {
                if (DS4Windows.Global.isUsingUDPServer() == value) return;
                DS4Windows.Global.setUsingUDPServer(value);
                UseUDPServerChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UseUDPServerChanged;

        public string UdpIpAddress { get => DS4Windows.Global.getUDPServerListenAddress();
            set => DS4Windows.Global.setUDPServerListenAddress(value); }
        public int UdpPort { get => DS4Windows.Global.getUDPServerPortNum(); set => DS4Windows.Global.setUDPServerPort(value); }

        public bool UseUdpSmoothing
        {
            get => DS4Windows.Global.UseUDPSeverSmoothing;
            set
            {
                bool temp = DS4Windows.Global.UseUDPSeverSmoothing;
                if (temp == value) return;
                DS4Windows.Global.UseUDPSeverSmoothing = value;
                UseUdpSmoothingChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UseUdpSmoothingChanged;

        public Visibility UdpServerOneEuroPanelVisibility
        {
            get => DS4Windows.Global.isUsingUDPServer() && DS4Windows.Global.UseUDPSeverSmoothing ? Visibility.Visible : Visibility.Collapsed;
        }
        public event EventHandler UdpServerOneEuroPanelVisibilityChanged;

        public double UdpSmoothMinCutoff
        {
            get => DS4Windows.Global.UDPServerSmoothingMincutoff;
            set
            {
                double temp = DS4Windows.Global.UDPServerSmoothingMincutoff;
                if (temp == value) return;
                DS4Windows.Global.UDPServerSmoothingMincutoff = value;
                UdpSmoothMinCutoffChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UdpSmoothMinCutoffChanged;

        public double UdpSmoothBeta
        {
            get => DS4Windows.Global.UDPServerSmoothingBeta;
            set
            {
                double temp = DS4Windows.Global.UDPServerSmoothingBeta;
                if (temp == value) return;
                DS4Windows.Global.UDPServerSmoothingBeta = value;
                UdpSmoothBetaChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UdpSmoothBetaChanged;

        public bool UseCustomSteamFolder
        {
            get => DS4Windows.Global.UseCustomSteamFolder;
            set
            {
                DS4Windows.Global.UseCustomSteamFolder = value;
                UseCustomSteamFolderChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler UseCustomSteamFolderChanged;

        public string CustomSteamFolder
        {
            get => DS4Windows.Global.CustomSteamFolder;
            set
            {
                string temp = DS4Windows.Global.CustomSteamFolder;
                if (temp == value) return;
                if (Directory.Exists(value) || value == string.Empty)
                {
                    DS4Windows.Global.CustomSteamFolder = value;
                }
            }
        }

        private bool viewEnabled = true;
        public bool ViewEnabled
        {
            get => viewEnabled;
            set
            {
                viewEnabled = value;
                ViewEnabledChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler ViewEnabledChanged;

        public string FakeExeName
        {
            get => DS4Windows.Global.FakeExeName;
            set
            {
                string temp = DS4Windows.Global.FakeExeName;
                if (temp == value) return;
                DS4Windows.Global.FakeExeName = value;
                FakeExeNameChanged?.Invoke(this, EventArgs.Empty);
                FakeExeNameChangeCompare?.Invoke(this, temp, value);
            }
        }
        public event EventHandler FakeExeNameChanged;
        public event FakeExeNameChangeHandler FakeExeNameChangeCompare;
        public delegate void FakeExeNameChangeHandler(SettingsViewModel sender,
            string oldvalue, string newvalue);


        public bool HidHideClientFound
        {
            get
            {
                bool result = DS4Windows.Global.hidHideInstalled &&
                    !string.IsNullOrEmpty(DS4Windows.Util.GetHidHideClientPath());

                return result;
            }
        }
        public event EventHandler HidHideClientFoundChanged;

        private List<MonitorChoiceListing> absMonitorChoices = new List<MonitorChoiceListing>();
        public List<MonitorChoiceListing> AbsMonitorChoices => absMonitorChoices;
        public event EventHandler AbsMonitorChoicesChanged;

        //private string absMonitorSettingEDID = string.Empty;
        public string AbsMonitorSettingEDID
        {
            get => Global.AbsoluteDisplayEDID;
            set => Global.AbsoluteDisplayEDID = value;
        }

        public int ProcessPriorityIndex
        {
            get => Global.ProcessPriority;
            set
            {
                Global.ProcessPriority = value;
                ProcessPriorityIndexChanged?.Invoke(this, EventArgs.Empty);
            }

        }

        public event EventHandler ProcessPriorityIndexChanged;

        public SettingsViewModel()
        {
            checkEveryUnitIdx = 1;
            IsProfileChangedCheckVisible = Global.Notifications == 2 ? Visibility.Visible : Visibility.Collapsed;

            int checklapse = DS4Windows.Global.CheckWhen;
            if (checklapse < 24 && checklapse > 0)
            {
                checkEveryUnitIdx = 0;
            }

            CheckStartupOptions();

            Icon img = SystemIcons.Question;
            ImageSource wpfBitmap =
                 Imaging.CreateBitmapSourceFromHBitmap(
                      img.ToBitmap().GetHbitmap(), IntPtr.Zero, Int32Rect.Empty,
                      BitmapSizeOptions.FromEmptyOptions());
            questionMarkSource = wpfBitmap;

            runStartProg = StartupMethods.HasStartProgEntry();
            bool legacyTaskRemains = RemoveLegacyStartupTask();
            runAtStartup = runStartProg || legacyTaskRemains;

            if (runStartProg)
            {
                bool locChange = StartupMethods.CheckStartupExeLocation();
                if (locChange)
                {
                    if (StartupMethods.CanWriteStartEntry())
                    {
                        StartupMethods.DeleteStartProgEntry();
                        StartupMethods.WriteStartProgEntry();
                    }
                    else
                    {
                        runAtStartup = legacyTaskRemains;
                    }
                }
            }

            RefreshMonitorChoices();

            RunAtStartupChanged += SettingsViewModel_RunAtStartupChanged;
            RunStartProgChanged += SettingsViewModel_RunStartProgChanged;
            FakeExeNameChanged += SettingsViewModel_FakeExeNameChanged;
            FakeExeNameChangeCompare += SettingsViewModel_FakeExeNameChangeCompare;
            UseUdpSmoothingChanged += SettingsViewModel_UseUdpSmoothingChanged;
            UseUDPServerChanged += SettingsViewModel_UseUDPServerChanged;
            SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;

            //CheckForUpdatesChanged += SettingsViewModel_CheckForUpdatesChanged;
        }

        private void SystemEvents_DisplaySettingsChanged(object sender, EventArgs e)
        {
            RefreshMonitorChoices();
        }

        private void SettingsViewModel_UseUDPServerChanged(object sender, EventArgs e)
        {
            UdpServerOneEuroPanelVisibilityChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SettingsViewModel_UseUdpSmoothingChanged(object sender, EventArgs e)
        {
            UdpServerOneEuroPanelVisibilityChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SettingsViewModel_FakeExeNameChangeCompare(SettingsViewModel sender,
            string oldvalue, string newvalue)
        {
            string old_exefile = Path.Combine(DS4Windows.Global.exedirpath, $"{oldvalue}.exe");
            string old_conf_file = Path.Combine(DS4Windows.Global.exedirpath, $"{oldvalue}.runtimeconfig.json");
            string old_deps_file = Path.Combine(DS4Windows.Global.exedirpath, $"{oldvalue}.deps.json");

            if (!string.IsNullOrEmpty(oldvalue))
            {
                try
                {
                    if (File.Exists(old_exefile))
                    {
                        File.Delete(old_exefile);
                    }

                    if (File.Exists(old_conf_file))
                    {
                        File.Delete(old_conf_file);
                    }

                    if (File.Exists(old_deps_file))
                    {
                        File.Delete(old_deps_file);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
                {
                    DS4Windows.AppLogger.LogToGui(
                        $"Could not remove the old custom exe \"{oldvalue}.exe\": {ex.Message}", true);
                }
            }
        }

        private void SettingsViewModel_FakeExeNameChanged(object sender, EventArgs e)
        {
            string temp = FakeExeName;
            if (!string.IsNullOrEmpty(temp))
            {
                // The copy goes into the program folder, which an installation
                // in Program Files cannot write without administrator rights.
                // This ran from a binding, which swallowed the exception: the
                // name was saved and nothing said the copy was never made.
                try
                {
                    CreateFakeExe(FakeExeName);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
                {
                    DS4Windows.AppLogger.LogToGui(
                        $"Could not create the custom exe \"{temp}.exe\" in {DS4Windows.Global.exedirpath}: {ex.Message} " +
                        "A custom exe name needs a program folder you can write to, such as an installation for your account only.",
                        true);
                }
            }
        }

        /// <summary>
        /// Removes the logon task that the "Task" startup mode created. That
        /// mode started Thrum with administrator rights at sign-in from a batch
        /// file in the (user-writable) program folder, and was removed; the
        /// Startup-folder shortcut replaces it.
        /// </summary>
        /// <returns>True if the task is still there.</returns>
        private bool RemoveLegacyStartupTask()
        {
            bool hasTask;
            try
            {
                hasTask = StartupMethods.HasTaskEntry();
            }
            catch (COMException ex)
            {
                DS4Windows.AppLogger.LogToGui(string.Format("Error in TaskService. Check WinOS TaskScheduler service functionality. {0}", ex.Message), true);
                return false;
            }

            if (!hasTask)
            {
                return false;
            }

            if (!StartupMethods.TryDeleteTaskEntry())
            {
                // Created with administrator rights, so only an elevated Thrum
                // can remove it: the next sign-in, when the task itself starts
                // Thrum that way, replaces it.
                DS4Windows.AppLogger.LogToGui(
                    $"Thrum's old startup task still starts it as administrator at sign-in. It is replaced with a normal startup shortcut the next time it runs. To remove it now, delete the task \"{DS4Windows.ProductInfo.StartupTaskName}\" in Task Scheduler.",
                    false);
                return true;
            }

            if (!runStartProg && StartupMethods.CanWriteStartEntry())
            {
                StartupMethods.WriteStartProgEntry();
                runStartProg = true;
            }

            DS4Windows.AppLogger.LogToGui(
                "Run at startup now uses a Startup-folder shortcut. Thrum no longer starts as administrator at sign-in.",
                false);
            return false;
        }

        private void SettingsViewModel_RunStartProgChanged(object sender, EventArgs e)
        {
            if (runStartProg)
            {
                StartupMethods.WriteStartProgEntry();
            }
            else
            {
                StartupMethods.DeleteStartProgEntry();
            }
        }

        private void SettingsViewModel_RunAtStartupChanged(object sender, EventArgs e)
        {
            if (runAtStartup)
            {
                RunStartProg = true;
            }
            else
            {
                StartupMethods.DeleteStartProgEntry();
                bool hasTask;
                try
                {
                    hasTask = StartupMethods.HasTaskEntry();
                }
                catch (COMException)
                {
                    hasTask = false;
                }

                if (hasTask && !StartupMethods.TryDeleteTaskEntry())
                {
                    DS4Windows.AppLogger.LogToGui(
                        $"Thrum could not remove its old startup task because it was created with administrator rights. Delete the task \"{DS4Windows.ProductInfo.StartupTaskName}\" in Task Scheduler to stop Thrum starting at sign-in.",
                        true);
                }
            }
        }

        private void SettingsViewModel_CheckForUpdatesChanged(object sender, EventArgs e)
        {
            if (!CheckForUpdates)
            {
                CheckEveryChanged?.Invoke(this, EventArgs.Empty);
                CheckEveryUnitChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private void CheckStartupOptions()
        {
            // StartupMethods owns the path. This used to compose its own copy
            // of it, which is how a rename can leave the settings page looking
            // for a shortcut nobody writes.
            bool lnkExists = File.Exists(StartupMethods.lnkpath);
            if (lnkExists)
            {
                runAtStartup = true;
            }
            else
            {
                runAtStartup = false;
            }
        }

        private void CheckForNoUpdatesWhen()
        {
            if (DS4Windows.Global.CheckWhen == 0)
            {
                checkEveryUnitIdx = 1;
            }

            CheckForUpdatesChanged?.Invoke(this, EventArgs.Empty);
            CheckEveryChanged?.Invoke(this, EventArgs.Empty);
            CheckEveryUnitChanged?.Invoke(this, EventArgs.Empty);
        }

        public void CreateFakeExe(string filename)
        {
            string exefile = Path.Combine(DS4Windows.Global.exedirpath, $"{filename}.exe");
            string current_conf_file_path = $"{DS4Windows.Global.exelocation}.runtimeconfig.json";
            string current_deps_file_path = $"{DS4Windows.Global.exelocation}.deps.json";

            string fake_conf_file = Path.Combine(DS4Windows.Global.exedirpath, $"{filename}.runtimeconfig.json");
            string fake_deps_file = Path.Combine(DS4Windows.Global.exedirpath, $"{filename}.deps.json");

            File.Copy(DS4Windows.Global.exelocation, exefile); // Copy exe

            // Copy needed app config and deps files
            File.Copy(current_conf_file_path, fake_conf_file);
            File.Copy(current_deps_file_path, fake_deps_file);
        }

        public void DriverCheckRefresh()
        {
            HidHideClientFoundChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RefreshMonitorChoices()
        {
            absMonitorChoices.Clear();
            absMonitorChoices.Add(new MonitorChoiceListing()
            {
                DisplayName = "All Monitors",
                EDID = string.Empty,
                Index = 0,
            });

            int idx = 1;
            foreach(DISPLAY_DEVICE tempDis in Global.GrabCurrentMonitors())
            {
                absMonitorChoices.Add(new MonitorChoiceListing()
                {
                    DisplayName = tempDis.DeviceString,
                    EDID = tempDis.DeviceID,
                    Index = idx,
                });

                idx++;
            }

            AbsMonitorChoicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public struct MonitorChoiceListing
    {
        private int idx;
        public int Index
        {
            get => idx;
            set => idx = value;
        }

        private string edid;
        public string EDID
        {
            get => edid;
            set => edid = value;
        }

        private string displayName;
        public string DisplayName
        {
            get => displayName;
            set => displayName = value;
        }

        public string DisplayItemString
        {
            get => $"{idx}: {displayName}";
        }
    }
}
