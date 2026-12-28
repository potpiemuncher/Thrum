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
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using DS4Windows;
using DS4Windows.InputDevices;

namespace DS4WinWPF.DS4Forms.ViewModels
{
    internal static class ControllerCardStatusFormatter
    {
        internal static string ChargingState(bool charging) =>
            charging ? "Charging" : "On battery";
    }

    public class ControllerListViewModel
    {
        //private object _colLockobj = new object();
        private ReaderWriterLockSlim _colListLocker = new ReaderWriterLockSlim();
        private ObservableCollection<CompositeDeviceModel> controllerCol =
            new ObservableCollection<CompositeDeviceModel>();
        private Dictionary<int, CompositeDeviceModel> controllerDict =
            new Dictionary<int, CompositeDeviceModel>();

        public ObservableCollection<CompositeDeviceModel> ControllerCol
        { get => controllerCol; set => controllerCol = value; }

        /// <summary>
        /// A copy of the controller list for code running off the UI thread.
        /// Enumerating <see cref="ControllerCol"/> there while a hot-plug changes
        /// it threw, and the timer doing so stopped for the rest of the session.
        /// </summary>
        public CompositeDeviceModel[] SnapshotControllers()
        {
            _colListLocker.EnterReadLock();
            try
            {
                return controllerCol.ToArray();
            }
            finally
            {
                _colListLocker.ExitReadLock();
            }
        }

        private ProfileList profileListHolder;
        private ControlService controlService;
        private int currentIndex;
        public int CurrentIndex { get => currentIndex; set => currentIndex = value; }
        public CompositeDeviceModel CurrentItem {
            get
            {
                if (currentIndex == -1) return null;
                controllerDict.TryGetValue(currentIndex, out CompositeDeviceModel item);
                return item;
            }
        }

        public Dictionary<int, CompositeDeviceModel> ControllerDict { get => controllerDict; set => controllerDict = value; }

        //public ControllerListViewModel(Tester tester, ProfileList profileListHolder)
        public ControllerListViewModel(ControlService service, ProfileList profileListHolder)
        {
            this.profileListHolder = profileListHolder;
            this.controlService = service;
            service.ServiceStarted += ControllersChanged;
            service.PreServiceStop += ClearControllerList;
            service.HotplugController += Service_HotplugController;
            //tester.StartControllers += ControllersChanged;
            //tester.ControllersRemoved += ClearControllerList;

            int idx = 0;
            foreach (DS4Device currentDev in controlService.slotManager.ControllerColl)
            {
                CompositeDeviceModel temp = new CompositeDeviceModel(currentDev,
                    idx, Global.ProfilePath[idx], profileListHolder);
                controllerCol.Add(temp);
                controllerDict.Add(idx, temp);
                currentDev.Removal += Controller_Removal;
                idx++;
            }

            //BindingOperations.EnableCollectionSynchronization(controllerCol, _colLockobj);
            BindingOperations.EnableCollectionSynchronization(controllerCol, _colListLocker,
                ColLockCallback);
        }

        private void ColLockCallback(IEnumerable collection, object context,
            Action accessMethod, bool writeAccess)
        {
            if (writeAccess)
            {
                using (WriteLocker locker = new WriteLocker(_colListLocker))
                {
                    accessMethod?.Invoke();
                }
            }
            else
            {
                using (ReadLocker locker = new ReadLocker(_colListLocker))
                {
                    accessMethod?.Invoke();
                }
            }
        }

        private void Service_HotplugController(ControlService sender,
            DS4Device device, int index)
        {
            // Engage write lock pre-maturely
            using (WriteLocker readLock = new WriteLocker(_colListLocker))
            {
                // Look if device exists. Also, check if disconnect might be occurring
                if (!controllerDict.ContainsKey(index) && !device.IsRemoving)
                {
                    CompositeDeviceModel temp = new CompositeDeviceModel(device,
                        index, Global.ProfilePath[index], profileListHolder);
                    controllerCol.Add(temp);
                    controllerDict.Add(index, temp);

                    device.Removal += Controller_Removal;
                }
            }
        }

        private void ClearControllerList(object sender, EventArgs e)
        {
            _colListLocker.EnterReadLock();
            foreach (CompositeDeviceModel temp in controllerCol)
            {
                temp.Device.Removal -= Controller_Removal;
                temp.Detach();
            }
            _colListLocker.ExitReadLock();

            _colListLocker.EnterWriteLock();
            controllerCol.Clear();
            controllerDict.Clear();
            _colListLocker.ExitWriteLock();
        }

        private void ControllersChanged(object sender, EventArgs e)
        {
            //IEnumerable<DS4Device> devices = DS4Windows.DS4Devices.getDS4Controllers();
            using (ReadLocker locker = new ReadLocker(controlService.slotManager.CollectionLocker))
            {
                foreach (DS4Device currentDev in controlService.slotManager.ControllerColl)
                {
                    bool found = false;
                    _colListLocker.EnterReadLock();
                    foreach (CompositeDeviceModel temp in controllerCol)
                    {
                        if (temp.Device == currentDev)
                        {
                            found = true;
                            break;
                        }
                    }
                    _colListLocker.ExitReadLock();

                    // Check for new device. Also, check if disconnect might be occurring
                    if (!found && !currentDev.IsRemoving)
                    {
                        //int idx = controllerCol.Count;
                        _colListLocker.EnterWriteLock();
                        int idx = controlService.slotManager.ReverseControllerDict[currentDev];
                        CompositeDeviceModel temp = new CompositeDeviceModel(currentDev,
                            idx, Global.ProfilePath[idx], profileListHolder);
                        controllerCol.Add(temp);
                        controllerDict.Add(idx, temp);
                        _colListLocker.ExitWriteLock();

                        currentDev.Removal += Controller_Removal;
                    }
                }
            }
        }

        private void Controller_Removal(object sender, EventArgs e)
        {
            DS4Device currentDev = sender as DS4Device;
            CompositeDeviceModel found = null;
            _colListLocker.EnterReadLock();
            foreach (CompositeDeviceModel temp in controllerCol)
            {
                if (temp.Device == currentDev)
                {
                    found = temp;
                    break;
                }
            }
            _colListLocker.ExitReadLock();

            if (found != null)
            {
                _colListLocker.EnterWriteLock();
                controllerCol.Remove(found);
                controllerDict.Remove(found.DevIndex);
                Global.linkedProfileCheck[found.DevIndex] = false;
                _colListLocker.ExitWriteLock();
                found.Detach();

                // After the lock is released, and without waiting: the UI thread
                // takes this lock for the bound collection, and the controller's
                // input thread used to wait on the UI while holding it.
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    Global.Save();
                });
            }
        }
    }

    public class CompositeDeviceModel
    {
        private DS4Device device;
        private ControllerUiCapabilities uiCapabilities;
        private string selectedProfile;
        private ProfileList profileListHolder;
        private ProfileEntity selectedEntity;
        private int selectedIndex = -1;
        private int devIndex;
        private bool identifyInProgress;

        public bool IsSynchronizingRuntimeProfile { get; private set; }

        private ControllerUiCapabilities UiCapabilities =>
            uiCapabilities ??= ControllerUiCapabilities.ForDevice(device);

        public DS4Device Device
        {
            get => device;
            set
            {
                device = value;
                uiCapabilities = ControllerUiCapabilities.ForDevice(device);
            }
        }
        public string SelectedProfile
        {
            get => selectedProfile;
            private set
            {
                if (selectedProfile == value) return;
                selectedProfile = value;
                SelectedProfileChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler SelectedProfileChanged;

        public string ControllerDisplayName => device.DisplayName;

        public string ConnectionText => device.ConnectionType switch
        {
            ConnectionType.USB => "USB",
            ConnectionType.BT => "Bluetooth",
            ConnectionType.SONYWA => "Wireless adapter",
            _ => "Connected",
        };

        public string LatencyText => $"{device.Latency:0.00} ms";

        public bool IsWireless => device.ConnectionType != ConnectionType.USB;

        public bool SupportsControllerAudio =>
            UiCapabilities.SupportsControllerAudio;
        public bool SupportsLightbar => UiCapabilities.SupportsLightbar;
        public bool UsesDualSenseHapticPowerLevels =>
            UiCapabilities.UsesDualSenseHapticPowerLevels;
        public ProfileList ProfileEntities { get => profileListHolder; set => profileListHolder = value; }
        public ObservableCollection<ProfileEntity> ProfileListCol => profileListHolder.ProfileListCol;

        public string LightColor
        {
            get
            {
                DS4Color color;
                if (Global.LightbarSettingsInfo[devIndex].ds4winSettings.useCustomLed)
                {
                    color = Global.LightbarSettingsInfo[devIndex].ds4winSettings.m_CustomLed; //Global.CustomColor[devIndex];
                }
                else
                {
                    color = Global.LightbarSettingsInfo[devIndex].ds4winSettings.m_Led;
                }
                return $"#FF{color.red.ToString("X2")}{color.green.ToString("X2")}{color.blue.ToString("X2")}";
            }
        }

        public event EventHandler LightColorChanged;

        public Color CustomLightColor
        {
            get
            {
                DS4Color color;
                color = Global.LightbarSettingsInfo[devIndex].ds4winSettings.m_CustomLed;
                return new Color() { R = color.red, G = color.green, B = color.blue, A = 255 };
            }
        }

        public string BatteryState
        {
            get
            {
                string temp = $"{device.Battery}%{(device.Charging ? "+" : "")}";
                return temp;
            }
        }
        public event EventHandler BatteryStateChanged;

        public string ChargingState =>
            ControllerCardStatusFormatter.ChargingState(device.Charging);
        public event EventHandler ChargingStateChanged;

        public bool HasControllerArtwork => UiCapabilities.HasControllerArtwork;

        public bool IsDualShock4 => UiCapabilities.IsDualShock4;

        public bool IsDualSense => UiCapabilities.IsDualSense;

        /// <summary>
        /// A DualSense Edge by product id. Native PS5 mode presents an Edge
        /// as a virtual Edge and every other DualSense as a virtual DualSense.
        /// </summary>
        public bool IsDualSenseEdge => UiCapabilities.IsDualSenseEdge;

        public bool SupportsAdaptiveTriggers =>
            UiCapabilities.SupportsAdaptiveTriggers;

        public bool SupportsAdvancedHaptics =>
            UiCapabilities.SupportsAdvancedHaptics;

        public bool SupportsMuteButton => UiCapabilities.SupportsMuteButton;

        public string FeedbackControlLabel => UiCapabilities.FeedbackLabel;

        public string ControllerAudioHeader => UiCapabilities.AudioHeader;

        public string ControllerAudioDescription =>
            UiCapabilities.AudioDescription;

        public string MicrophoneToggleLabel =>
            UiCapabilities.MicrophoneToggleLabel;

        public string MicrophoneDescription =>
            UiCapabilities.MicrophoneDescription;

        public string ControllerImageSource
        {
            get
            {
                string imageName = UiCapabilities.ImageResourceName;

                return imageName == null ? null : $"{Global.RESOURCES_PREFIX}/{imageName}";
            }
        }

        public int SelectedIndex
        {
            get => selectedIndex;
            set
            {
                if (selectedIndex == value) return;
                selectedIndex = value;
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler SelectedIndexChanged;

        public string StatusSource
        {
            get
            {
                string imgName = (string)App.Current.FindResource(device.ConnectionType == ConnectionType.USB ? "UsbImg" : "BtImg");
                string source = $"{Global.RESOURCES_PREFIX}/{imgName}";
                return source;
            }
        }

        public string ExclusiveSource
        {
            get
            {
                string imgName = (string)App.Current.FindResource("CancelImg");
                string source = $"{Global.RESOURCES_PREFIX}/{imgName}";
                switch(device.CurrentExclusiveStatus)
                {
                    case DS4Device.ExclusiveStatus.Exclusive:
                        imgName = (string)App.Current.FindResource("CheckedImg");
                        source = $"{Global.RESOURCES_PREFIX}/{imgName}";
                        break;
                    case DS4Device.ExclusiveStatus.HidHideAffected:
                    case DS4Device.ExclusiveStatus.HidGuardAffected:
                        imgName = (string)App.Current.FindResource("KeyImageImg");
                        source = $"{Global.RESOURCES_PREFIX}/{imgName}";
                        break;
                    default:
                        break;
                }

                return source;
            }
        }

        public bool LinkedProfile
        {
            get
            {
                return Global.linkedProfileCheck[devIndex];
            }
            set
            {
                bool temp = Global.linkedProfileCheck[devIndex];
                if (temp == value) return;
                Global.linkedProfileCheck[devIndex] = value;
                SaveLinked(value);
            }
        }

        public int DevIndex { get => devIndex; }
        public int DisplayDevIndex { get => devIndex + 1; }

        public string TooltipIDText
        {
            get
            {
                string temp = string.Format(Properties.Resources.InputDelay, device.Latency);
                return temp;
            }
        }

        public event EventHandler TooltipIDTextChanged;

        private bool useCustomColor;
        public bool UseCustomColor { get => useCustomColor; set => useCustomColor = value; }

        private ContextMenu lightContext;
        public ContextMenu LightContext { get => lightContext; set => lightContext = value; }

        public string IdText
        {
            get => $"{device.DisplayName} ({device.MacAddress})";
        }
        public event EventHandler IdTextChanged;

        /// <summary>
        /// UI Automation uses ToString() as a list item's accessible name, so
        /// screen readers announce the controller identity instead of the raw
        /// type name (Controllers tab cards and the sidebar controller list).
        /// </summary>
        public override string ToString() => IdText;

        public string IsExclusiveText
        {
            get
            {
                string temp = Translations.Strings.SharedAccess;
                switch(device.CurrentExclusiveStatus)
                {
                    case DS4Device.ExclusiveStatus.Exclusive:
                        temp = Translations.Strings.ExclusiveAccess;
                        break;
                    case DS4Device.ExclusiveStatus.HidHideAffected:
                        temp = Translations.Strings.HidHideAccess;
                        break;
                    case DS4Device.ExclusiveStatus.HidGuardAffected:
                        temp = Translations.Strings.HidGuardianAccess;
                        break;
                    default:
                        break;
                }

                return temp;
            }
        }

        public bool PrimaryDevice
        {
            get => device.PrimaryDevice;
        }

        public delegate void CustomColorHandler(CompositeDeviceModel sender);
        public event CustomColorHandler RequestColorPicker;

        public CompositeDeviceModel(DS4Device device, int devIndex, string profile,
            ProfileList collection)
        {
            this.device = device;
            uiCapabilities = ControllerUiCapabilities.ForDevice(device);
            device.BatteryChanged += (sender, e) => BatteryStateChanged?.Invoke(this, e);
            device.ChargingChanged += (sender, e) =>
            {
                BatteryStateChanged?.Invoke(this, e);
                ChargingStateChanged?.Invoke(this, e);
            };
            device.MacAddressChanged += (sender, e) => IdTextChanged?.Invoke(this, e);
            this.devIndex = devIndex;
            this.selectedProfile = profile;
            ProfileLoader = LoadAssignedProfile;
            profileListHolder = collection;
            if (!string.IsNullOrEmpty(selectedProfile))
            {
                this.selectedEntity = profileListHolder.ProfileListCol.SingleOrDefault(x => x.Name == selectedProfile);
            }

            if (this.selectedEntity != null)
            {
                selectedIndex = profileListHolder.ProfileListCol.IndexOf(this.selectedEntity);
                HookEvents(true);
            }

            useCustomColor = Global.LightbarSettingsInfo[devIndex].ds4winSettings.useCustomLed;
        }

        /// <summary>
        /// Raised before another profile takes this controller over, while the
        /// current one is still active, so waiting quick edits are saved to the
        /// profile they were made in.
        /// </summary>
        public event EventHandler ProfileSwitching;

        /// <summary>Raised once another profile is running.</summary>
        public event EventHandler ProfileSwitched;

        /// <summary>
        /// Loads this controller's assigned profile, and returns false when it
        /// could not be read and the controller goes on as it was. Tests replace
        /// it: they have no controller to load a profile into.
        /// </summary>
        internal Func<bool> ProfileLoader { get; set; }

        private ProfileEntity FindProfile(string profileName) =>
            profileListHolder.ProfileListCol.FirstOrDefault(x =>
                string.Equals(x.Name, profileName, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The ComboBox on the Controllers page calls this for every selection
        /// change. The box also changes when it is first built and when it
        /// follows a switch made elsewhere; neither is a choice, and neither may
        /// load the profile again or end an auto profile.
        /// </summary>
        public bool SwitchToSelectedIndex()
        {
            if (selectedIndex < 0 || selectedIndex >= ProfileListCol.Count ||
                ProfileListCol[selectedIndex].Name == Global.ProfilePath[devIndex])
            {
                return false;
            }

            return SwitchProfile(ProfileListCol[selectedIndex].Name);
        }

        /// <summary>
        /// The one way a person changes this controller's profile: the tray, a
        /// touchpad swipe, the command line, Overview and Controllers all come
        /// here. The tray, swipe and command line used to set an index and leave
        /// the load to a ComboBox on the Controllers page, which does not exist
        /// until that page has been opened, so nothing happened.
        /// </summary>
        /// <param name="profileName">The profile to run.</param>
        /// <param name="fromEditor">True when the editor open on this controller
        /// has just saved this profile as a new one.</param>
        /// <returns>True when the profile was loaded. False when it does not
        /// exist, cannot be read, is already the one running, or the
        /// controller's profile is open in the editor. Nothing has changed
        /// then.</returns>
        public bool SwitchProfile(string profileName, bool fromEditor = false)
        {
            ProfileEntity target = FindProfile(profileName);
            if (target == null || IsSynchronizingRuntimeProfile)
            {
                return false;
            }

            if (!fromEditor && ProfileEditSession.Holds(devIndex))
            {
                DS4Windows.AppLogger.LogToGui($"Controller {devIndex + 1} kept the profile that is open in the editor. Close the editor before switching profiles.", true);
                ShowRunningProfile();
                return false;
            }

            Global.ActiveProfileName(devIndex, out bool temporaryProfile);
            if (!temporaryProfile && target.Name == Global.ProfilePath[devIndex] &&
                target.Name == SelectedProfile)
            {
                return false;
            }

            ProfileSwitching?.Invoke(this, EventArgs.Empty);

            string previous = Global.ProfilePath[devIndex];
            string prof = Global.ProfilePath[devIndex] = target.Name;
            if (!ProfileLoader())
            {
                // The controller still runs what it had. LoadProfile puts that
                // name back, except while an auto profile is active.
                if (Global.ProfilePath[devIndex] == prof)
                {
                    Global.ProfilePath[devIndex] = previous;
                }

                ShowRunningProfile();
                return false;
            }

            if (this.selectedEntity != null)
            {
                HookEvents(false);
            }

            if (LinkedProfile)
            {
                Global.changeLinkedProfile(device.getMacAddress(), Global.ProfilePath[devIndex]);
                Global.SaveLinkedProfiles();
            }
            else
            {
                Global.OlderProfilePath[devIndex] = Global.ProfilePath[devIndex];
            }

            //Global.Save();
            string prolog = string.Format(Properties.Resources.UsingProfile, (devIndex + 1).ToString(), prof, $"{device.Battery}");
            DS4Windows.AppLogger.LogToGui(prolog, false);

            this.selectedEntity = target;
            HookEvents(true);
            SelectedProfile = prof;
            // The profile boxes on Overview and Controllers follow this. Their
            // selection events find the profile already assigned and stop.
            SelectedIndex = profileListHolder.ProfileListCol.IndexOf(target);

            LightColorChanged?.Invoke(this, EventArgs.Empty);
            ProfileSwitched?.Invoke(this, EventArgs.Empty);
            return true;
        }

        // The profile boxes on Overview and Controllers have already moved to
        // the refused choice.
        private void ShowRunningProfile() =>
            SelectedIndex = selectedEntity == null
                ? -1
                : profileListHolder.ProfileListCol.IndexOf(selectedEntity);

        private bool LoadAssignedProfile()
        {
            // Loading a missing file leaves the controller without settings and
            // unplugs its virtual controller.
            string name = Global.ProfilePath[devIndex];
            if (!Global.ProfileFileExists(name))
            {
                DS4Windows.AppLogger.LogToGui($"Controller {devIndex + 1} kept its profile. The file of the profile \"{name}\" is missing.", true);
                return false;
            }

            bool loaded = false;
            // Run profile loading in Task. Need to still wait for Task to finish
            Task.Run(() =>
            {
                if (device != null)
                {
                    device.RunWithReportingPaused(() =>
                    {
                        loaded = Global.LoadProfile(devIndex, true, App.rootHub);
                    });
                }

            }).Wait();
            return loaded;
        }

        public bool SynchronizeRuntimeProfile()
        {
            string runtimeProfile = Global.ProfilePath[devIndex] ?? string.Empty;
            // The index is checked too: adding or removing a profile moves the
            // others, and only a ComboBox that has been built corrects for that.
            if (SelectedProfile == runtimeProfile &&
                ((string.IsNullOrEmpty(runtimeProfile) &&
                    selectedEntity == null && selectedIndex == -1) ||
                 (selectedEntity?.Name == runtimeProfile &&
                    selectedIndex == profileListHolder.ProfileListCol.IndexOf(selectedEntity))))
            {
                return false;
            }

            ProfileEntity runtimeEntity = profileListHolder.ProfileListCol
                .SingleOrDefault(item => item.Name == runtimeProfile);
            int runtimeIndex = runtimeEntity == null
                ? -1
                : profileListHolder.ProfileListCol.IndexOf(runtimeEntity);
            if (SelectedProfile == runtimeProfile &&
                ReferenceEquals(selectedEntity, runtimeEntity) &&
                selectedIndex == runtimeIndex)
            {
                return false;
            }

            IsSynchronizingRuntimeProfile = true;
            try
            {
                if (selectedEntity != null)
                {
                    HookEvents(false);
                }

                selectedEntity = runtimeEntity;
                SelectedProfile = runtimeProfile;
                SelectedIndex = runtimeIndex;
                if (selectedEntity != null)
                {
                    HookEvents(true);
                }

                LightColorChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            finally
            {
                IsSynchronizingRuntimeProfile = false;
            }
        }

        /// <summary>
        /// Called when the controller is gone. The profile's Saved/Deleted
        /// events otherwise kept every disconnected controller's model (and its
        /// device) alive for the session, and each later Save of that profile
        /// waited 500 ms per stale model on the UI thread.
        /// </summary>
        internal void Detach()
        {
            if (selectedEntity != null)
            {
                HookEvents(false);
            }

            selectedEntity = null;
        }

        private void HookEvents(bool state)
        {
            if (state)
            {
                selectedEntity.ProfileSaved += SelectedEntity_ProfileSaved;
                selectedEntity.ProfileDeleted += SelectedEntity_ProfileDeleted;
            }
            else
            {
                selectedEntity.ProfileSaved -= SelectedEntity_ProfileSaved;
                selectedEntity.ProfileDeleted -= SelectedEntity_ProfileDeleted;
            }
        }

        private void SelectedEntity_ProfileDeleted(object sender, EventArgs e)
        {
            // The list still holds the deleted profile at this point, so the
            // first entry could be the one that just went away.
            foreach (ProfileEntity entity in profileListHolder.ProfileListCol
                .Where(x => !ReferenceEquals(x, sender)).ToList())
            {
                if (SwitchProfile(entity.Name))
                {
                    return;
                }
            }

            Detach();
        }

        private void SelectedEntity_ProfileSaved(object sender, EventArgs e)
        {
            if (selectedEntity != null)
            {
                SelectedProfile = selectedEntity.Name;
            }

            // Run profile loading in Task. Need to still wait for Task to finish
            Task.Run(() =>
            {
                device.RunWithReportingPaused(() =>
                {
                    Global.LoadProfile(devIndex, false, App.rootHub);
                });
            }).Wait();

            LightColorChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RequestUpdatedTooltipID()
        {
            TooltipIDTextChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SaveLinked(bool status)
        {
            if (device != null && device.isSynced())
            {
                if (status)
                {
                    if (device.isValidSerial())
                    {
                        Global.changeLinkedProfile(device.getMacAddress(), Global.ProfilePath[devIndex]);
                    }
                }
                else
                {
                    Global.removeLinkedProfile(device.getMacAddress());
                    // The profile used before the link comes back. Only its name
                    // used to, with the linked profile's settings still running,
                    // and the next quick edit saved those over it.
                    SwitchProfile(Global.OlderProfilePath[devIndex]);
                }

                Global.SaveLinkedProfiles();
            }
        }

        public void AddLightContextItems()
        {
            MenuItem thing = new MenuItem() { Header = "Use Profile Controls", IsChecked = !useCustomColor };
            thing.Click += ProfileColorMenuClick;
            lightContext.Items.Add(thing);
            thing = new MenuItem() { Header = "Use Custom Color", IsChecked = useCustomColor };
            thing.Click += CustomColorItemClick;
            lightContext.Items.Add(thing);
        }

        private void ProfileColorMenuClick(object sender, System.Windows.RoutedEventArgs e)
        {
            useCustomColor = false;
            RefreshLightContext();
            Global.LightbarSettingsInfo[devIndex].ds4winSettings.useCustomLed = false;
            LightColorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void CustomColorItemClick(object sender, System.Windows.RoutedEventArgs e)
        {
            RequestCustomColorPicker();
        }

        public void RequestCustomColorPicker()
        {
            useCustomColor = true;
            if (lightContext?.Items.Count >= 2)
            {
                RefreshLightContext();
            }
            Global.LightbarSettingsInfo[devIndex].ds4winSettings.useCustomLed = true;
            LightColorChanged?.Invoke(this, EventArgs.Empty);
            RequestColorPicker?.Invoke(this);
        }

        private void RefreshLightContext()
        {
            (lightContext.Items[0] as MenuItem).IsChecked = !useCustomColor;
            (lightContext.Items[1] as MenuItem).IsChecked = useCustomColor;
        }

        public void UpdateCustomLightColor(Color color)
        {
            Global.LightbarSettingsInfo[devIndex].ds4winSettings.m_CustomLed = new DS4Color() { red = color.R, green = color.G, blue = color.B };
            LightColorChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RequestDisconnect()
        {
            if (device.Synced && !device.Charging)
            {
                if (device.ConnectionType == ConnectionType.BT)
                {
                    //device.StopUpdate();
                    device.queueEvent(() =>
                    {
                        device.DisconnectBT();
                    });
                }
                else if (device.ConnectionType == ConnectionType.SONYWA)
                {
                    device.DisconnectDongle();
                }
            }
        }

        public async Task IdentifyLightbarAsync()
        {
            // Keep the capability check at the action boundary as well as in
            // XAML so automation cannot force output data onto a pad without
            // a writable lightbar. One live lease also prevents repeated
            // clicks from capturing the identify flash as the prior state.
            if (!SupportsLightbar || identifyInProgress)
            {
                return;
            }

            identifyInProgress = true;
            ControllerLightbarIdentify lease =
                ControllerLightbarIdentify.Begin(devIndex);
            try
            {
                await Task.Delay(ControllerLightbarIdentify.Duration);
            }
            finally
            {
                // The lease restores the prior forced state only if no newer
                // lightbar effect has replaced this flash in the meantime.
                lease.Restore();
                identifyInProgress = false;
            }
        }
    }
}
