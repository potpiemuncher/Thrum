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

using DS4Windows;
using DS4WinWPF.DS4Forms.ViewModels.Util;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DS4WinWPF.DS4Forms.ViewModels
{
    public class AutoProfilesViewModel
    {
        private object _colLockobj = new object();
        private ObservableCollection<ProgramItem> programColl;
        private AutoProfileHolder autoProfileHolder;
        private ProfileList profileList;
        private int selectedIndex = -1;
        private ProgramItem selectedItem;
        private HashSet<string> existingapps;

        public ObservableCollection<ProgramItem> ProgramColl { get => programColl; }
        
        public AutoProfileHolder AutoProfileHolder { get => autoProfileHolder; }

        public int SelectedIndex { get => selectedIndex; set => selectedIndex = value; }
        public ProgramItem SelectedItem
        {
            get => selectedItem;
            set
            {
                selectedItem = value;
                CurrentItemChange?.Invoke(this, value);
            }
        }

        public ProfileList ProfileList { get => profileList; }

        public delegate void CurrentItemChangeHandler(AutoProfilesViewModel sender, ProgramItem item);
        public event CurrentItemChangeHandler CurrentItemChange;

        public event EventHandler SearchFinished;
        public event EventHandler<string> ScanProblem;
        public delegate void AutoProfileStateHandler(AutoProfilesViewModel sender, bool state);
        public event AutoProfileStateHandler AutoProfileSystemChange;

        public bool RevertDefaultProfileOnUnknown
        {
            get => Global.AutoProfileRevertDefaultProfile;
            set => Global.AutoProfileRevertDefaultProfile = value;
        }

        public bool UsingExpandedControllers
        {
            get => ControlService.USING_MAX_CONTROLLERS;
        }

        private List<EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>> displayProfileSwitchList =
            new List<EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>>()
            {
                new EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>(Translations.Strings.None, AutoProfileDisplayProfileSwitchChoices.None),
                new EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>(Translations.Strings.Log, AutoProfileDisplayProfileSwitchChoices.Log),
                new EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>(Translations.Strings.Notification, AutoProfileDisplayProfileSwitchChoices.Notification),
                new EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>(Translations.Strings.AutoProfiles_LogAndNotification, AutoProfileDisplayProfileSwitchChoices.LogAndNotification),
            };

        public List<EnumChoiceSelection<AutoProfileDisplayProfileSwitchChoices>> DisplayProfileSwitchList => displayProfileSwitchList;

        private List<EnumChoiceSelection<AutoProfileDeviceOption>> deviceOptionList =
            new List<EnumChoiceSelection<AutoProfileDeviceOption>>()
            {
                new EnumChoiceSelection<AutoProfileDeviceOption>("Any", AutoProfileDeviceOption.Any),
                new EnumChoiceSelection<AutoProfileDeviceOption>("DualSense", AutoProfileDeviceOption.DualSense),
                new EnumChoiceSelection<AutoProfileDeviceOption>("DS4", AutoProfileDeviceOption.DS4),
                new EnumChoiceSelection<AutoProfileDeviceOption>("DS3", AutoProfileDeviceOption.DS3),
                new EnumChoiceSelection<AutoProfileDeviceOption>("Switch Pro", AutoProfileDeviceOption.SwitchPro),
                new EnumChoiceSelection<AutoProfileDeviceOption>("JoyCons", AutoProfileDeviceOption.JoyCons),
            };

        public List<EnumChoiceSelection<AutoProfileDeviceOption>> DeviceOptionList => deviceOptionList;

        public AutoProfileDisplayProfileSwitchChoices ProfileSwitchChoice
        {
            get => Global.autoProfileSwitchNotifyChoice;
            set => Global.autoProfileSwitchNotifyChoice = value;
        }

        public AutoProfilesViewModel(AutoProfileHolder autoProfileHolder, ProfileList profileList)
        {
            programColl = new ObservableCollection<ProgramItem>();
            existingapps = new HashSet<string>();
            this.autoProfileHolder = autoProfileHolder;
            this.profileList = profileList;
            PopulateCurrentEntries();

            BindingOperations.EnableCollectionSynchronization(programColl, _colLockobj);
        }

        private void PopulateCurrentEntries()
        {
            foreach(AutoProfileEntity entry in autoProfileHolder.AutoProfileColl)
            {
                ProgramItem item = new ProgramItem(entry.Path, entry);

                programColl.Add(item);
                existingapps.Add(entry.Path);
            }
        }

        public void RemoveUnchecked()
        {
            AutoProfileSystemChange?.Invoke(this, false);
            programColl.Clear();
            existingapps.Clear();
            PopulateCurrentEntries();
            AutoProfileSystemChange?.Invoke(this, true);
        }

        public void AddProgramsFromStartMenu()
        {
            RunScan(() =>
            {
                AddFromStartMenu(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu) + "\\Programs");
            });
        }

        public void AddProgramsFromSteam(string location)
        {
            RunScan(() =>
            {
                AddAppsFromLocation(location);
            });
        }

        public void AddProgramsFromDir(string location)
        {
            RunScan(() =>
            {
                AddAppsFromLocation(location);
            });
        }

        public void AddProgramExeLocation(string location)
        {
            RunScan(() =>
            {
                AddAppExeLocation(location);
            });
        }

        // An exception here used to escape the async void method onto the
        // dispatcher and close the app, and SearchFinished never fired, so the
        // page stayed disabled. Folders below the chosen one that cannot be
        // read are skipped by ScanOptions; this catches the chosen folder
        // itself being unreadable or gone (removed drive, offline share), and
        // everything else: reading shortcuts goes through Windows Script Host,
        // which has errors of its own.
        internal async void RunScan(Action scan)
        {
            AutoProfileSystemChange?.Invoke(this, false);
            try
            {
                await Task.Run(scan);
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui($"Auto Profiles could not finish looking for programs: {ex.Message}", true);
                ScanProblem?.Invoke(this,
                    "Thrum could not read everything it was asked to look through, so some programs " +
                    "may be missing from the list. For a folder, try a more specific one, such as " +
                    "the folder your games are installed in.");
            }
            finally
            {
                SearchFinished?.Invoke(this, EventArgs.Empty);
                AutoProfileSystemChange?.Invoke(this, true);
            }
        }

        // Directory.GetFiles(..., SearchOption.AllDirectories) stops with an
        // exception at the first folder it cannot list, such as
        // C:\Program Files\WindowsApps or a drive's System Volume Information.
        // These are the same options with unreadable folders skipped.
        private static readonly EnumerationOptions ScanOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            MatchType = MatchType.Win32,
        };

        public void AddWindowTitleRule()
        {
            ProgramItem item = new ProgramItem(string.Empty);
            programColl.Add(item);
            SelectedItem = item;
            SelectedIndex = programColl.IndexOf(item);
        }

        private void AddFromStartMenu(string path)
        {
            List<string> lnkpaths = new List<string>();
            lnkpaths.AddRange(Directory.EnumerateFiles(path, "*.lnk", ScanOptions));
            lnkpaths.AddRange(Directory.EnumerateFiles(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) + "\\Programs", "*.lnk", ScanOptions));
            List<string> exepaths = ReadShortcuts(lnkpaths, GetTargetPath, out Exception failure);
            ScanApps(exepaths);
            if (failure != null)
            {
                throw new IOException($"a shortcut could not be read. {failure.Message}", failure);
            }
        }

        /// <summary>
        /// The programs that shortcuts point at. One that cannot be read does not
        /// stop the others.
        /// </summary>
        internal static List<string> ReadShortcuts(IEnumerable<string> links,
            Func<string, string> readTarget, out Exception failure)
        {
            failure = null;
            List<string> targets = new List<string>();
            foreach (string link in links)
            {
                try
                {
                    targets.Add(readTarget(link));
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }

            return targets;
        }

        private void AddAppsFromLocation(string path)
        {
            List<string> exepaths = new List<string>();
            exepaths.AddRange(Directory.EnumerateFiles(path, "*.exe", ScanOptions));
            ScanApps(exepaths);
        }

        private void AddAppExeLocation(string path)
        {
            List<string> exepaths = new List<string>();
            exepaths.Add(path);
            ScanApps(exepaths, checkexisting: false, skipsetupapps: false);
        }

        private void ScanApps(List<string> exepaths, bool checkexisting = true,
            bool skipsetupapps = true)
        {
            foreach (string target in exepaths)
            {
                bool skip = !File.Exists(target) || Path.GetExtension(target).ToLower() != ".exe";
                skip = skip || (skipsetupapps && (target.Contains("etup") || target.Contains("dotnet") || target.Contains("SETUP")
                    || target.Contains("edist") || target.Contains("nstall") || string.IsNullOrEmpty(target)));
                skip = skip || (checkexisting && existingapps.Contains(target));
                if (!skip)
                {
                    ProgramItem item = new ProgramItem(target);
                    /*if (autoProfileHolder.AutoProfileDict.TryGetValue(target, out AutoProfileEntity autoEntity))
                    {
                        item.MatchedAutoProfile = autoEntity;
                    }
                    */

                    // Scans run on a worker thread; the collection is
                    // synchronized with the UI through this lock.
                    lock (_colLockobj)
                    {
                        programColl.Add(item);
                    }
                    existingapps.Add(target);
                }
            }
        }

        public void CreateAutoProfileEntry(ProgramItem item)
        {
            if (item.MatchedAutoProfile == null)
            {
                AutoProfileEntity tempEntry = new AutoProfileEntity(item.Path, item.Title);
                tempEntry.Turnoff = item.Turnoff;
                tempEntry.DeviceOption = item.DeviceOption;
                tempEntry.ApplyToAllControllers = item.ApplyToAllControllers;
                int tempindex = item.SelectedIndexCon1;
                tempEntry.ProfileNames[0] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon2;
                tempEntry.ProfileNames[1] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon3;
                tempEntry.ProfileNames[2] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon4;
                tempEntry.ProfileNames[3] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                if (UsingExpandedControllers)
                {
                    tempindex = item.SelectedIndexCon5;
                    tempEntry.ProfileNames[4] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon6;
                    tempEntry.ProfileNames[5] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon7;
                    tempEntry.ProfileNames[6] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon8;
                    tempEntry.ProfileNames[7] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;
                }

                item.MatchedAutoProfile = tempEntry;
                autoProfileHolder.AutoProfileColl.Add(item.MatchedAutoProfile);
            }
        }

        public void PersistAutoProfileEntry(ProgramItem item)
        {
            if (item.MatchedAutoProfile != null)
            {
                AutoProfileEntity tempEntry = item.MatchedAutoProfile;
                tempEntry.DeviceOption = item.DeviceOption;
                tempEntry.ApplyToAllControllers = item.ApplyToAllControllers;
                int tempindex = item.SelectedIndexCon1;
                tempEntry.ProfileNames[0] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon2;
                tempEntry.ProfileNames[1] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon3;
                tempEntry.ProfileNames[2] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                tempindex = item.SelectedIndexCon4;
                tempEntry.ProfileNames[3] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                    AutoProfileEntity.NONE_STRING;

                if (UsingExpandedControllers)
                {
                    tempindex = item.SelectedIndexCon5;
                    tempEntry.ProfileNames[4] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon6;
                    tempEntry.ProfileNames[5] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon7;
                    tempEntry.ProfileNames[6] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;

                    tempindex = item.SelectedIndexCon8;
                    tempEntry.ProfileNames[7] = tempindex > 0 ? profileList.ProfileListCol[tempindex - 1].Name :
                        AutoProfileEntity.NONE_STRING;
                }
            }
        }

        public ProgramItem DuplicateAutoProfileEntry(ProgramItem item)
        {
            if (item == null)
            {
                return null;
            }

            if (item.MatchedAutoProfile == null)
            {
                CreateAutoProfileEntry(item);
            }
            else
            {
                PersistAutoProfileEntry(item);
            }

            AutoProfileEntity source = item.MatchedAutoProfile;
            AutoProfileEntity duplicate = new AutoProfileEntity(source.Path, source.Title)
            {
                Turnoff = source.Turnoff,
                DeviceOption = source.DeviceOption,
                ApplyToAllControllers = source.ApplyToAllControllers,
            };
            source.EnsureProfileNames();
            duplicate.EnsureProfileNames();
            Array.Copy(source.ProfileNames, duplicate.ProfileNames,
                Math.Min(source.ProfileNames.Length, duplicate.ProfileNames.Length));

            ProgramItem duplicateItem = new ProgramItem(duplicate.Path, duplicate);
            int sourceProfileIndex = autoProfileHolder.AutoProfileColl.IndexOf(source);
            int duplicateProfileIndex = sourceProfileIndex + 1;
            if (duplicateProfileIndex > 0 && duplicateProfileIndex <= autoProfileHolder.AutoProfileColl.Count)
            {
                autoProfileHolder.AutoProfileColl.Insert(duplicateProfileIndex, duplicate);
            }
            else
            {
                autoProfileHolder.AutoProfileColl.Add(duplicate);
            }

            int insertIndex = programColl.IndexOf(item) + 1;
            if (insertIndex > 0 && insertIndex <= programColl.Count)
            {
                programColl.Insert(insertIndex, duplicateItem);
            }
            else
            {
                programColl.Add(duplicateItem);
            }

            SelectedItem = duplicateItem;
            SelectedIndex = programColl.IndexOf(duplicateItem);
            return duplicateItem;
        }

        public void RemoveAutoProfileEntry(ProgramItem item)
        {
            if (item?.MatchedAutoProfile != null)
            {
                autoProfileHolder.AutoProfileColl.Remove(item.MatchedAutoProfile);
                item.MatchedAutoProfile = null;
            }
        }

        private string GetTargetPath(string filePath)
        {
            string targetPath = ResolveMsiShortcut(filePath);
            if (targetPath == null)
            {
                targetPath = ResolveShortcut(filePath);
            }

            return targetPath;
        }

        public string ResolveShortcutAndArgument(string filePath)
        {
            Type t = Type.GetTypeFromCLSID(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8")); // Windows Script Host Shell Object
            dynamic shell = Activator.CreateInstance(t);
            string result;

            try
            {
                var shortcut = shell.CreateShortcut(filePath);
                result = shortcut.TargetPath + " " + shortcut.Arguments;
                Marshal.FinalReleaseComObject(shortcut);
            }
            catch (COMException)
            {
                // A COMException is thrown if the file is not a valid shortcut (.lnk) file 
                result = null;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }

            return result;
        }

        public string ResolveMsiShortcut(string file)
        {
            StringBuilder product = new StringBuilder(NativeMethods2.MaxGuidLength + 1);
            StringBuilder feature = new StringBuilder(NativeMethods2.MaxFeatureLength + 1);
            StringBuilder component = new StringBuilder(NativeMethods2.MaxGuidLength + 1);

            NativeMethods2.MsiGetShortcutTarget(file, product, feature, component);

            int pathLength = NativeMethods2.MaxPathLength;
            StringBuilder path = new StringBuilder(pathLength);

            NativeMethods2.InstallState installState = NativeMethods2.MsiGetComponentPath(product.ToString(), component.ToString(), path, ref pathLength);
            if (installState == NativeMethods2.InstallState.Local)
            {
                return path.ToString();
            }
            else
            {
                return null;
            }
        }

        public string ResolveShortcut(string filePath)
        {
            Type t = Type.GetTypeFromCLSID(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8")); // Windows Script Host Shell Object
            dynamic shell = Activator.CreateInstance(t);
            string result;

            try
            {
                var shortcut = shell.CreateShortcut(filePath);
                result = shortcut.TargetPath;
                Marshal.FinalReleaseComObject(shortcut);
            }
            catch (COMException)
            {
                // A COMException is thrown if the file is not a valid shortcut (.lnk) file 
                result = null;
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }

            return result;
        }

        public bool MoveItemUpDown(ProgramItem item, int moveDirection)
        {
            // Move autoprofile item up (-1) or down (1) both in listView (programColl) and in autoProfileHolder data structure (will be written into AutoProfiles.xml file)
            bool itemMoved = true;
            int oldIdx = programColl.IndexOf(item);
            int oldProfileIdx = item?.MatchedAutoProfile != null ?
                autoProfileHolder.AutoProfileColl.IndexOf(item.MatchedAutoProfile) : -1;

            if (moveDirection == -1 && oldIdx > 0 && oldProfileIdx > 0)
            {
                programColl.Move(oldIdx, oldIdx - 1);
                autoProfileHolder.AutoProfileColl.Move(oldProfileIdx, oldProfileIdx - 1);
            }
            else if (moveDirection == 1 && oldIdx >= 0 && oldIdx < programColl.Count - 1 &&
                oldProfileIdx >= 0 && oldProfileIdx < autoProfileHolder.AutoProfileColl.Count - 1)
            {    
                programColl.Move(oldIdx, oldIdx + 1);
                autoProfileHolder.AutoProfileColl.Move(oldProfileIdx, oldProfileIdx + 1);
            }
            else
                itemMoved = false;

            return itemMoved;
        }
        
        public void AddExeToHIDHideWhenSaving(ProgramItem autoProf, bool addExe)
        {
            if (Path.GetExtension(autoProf.Path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) //Filter out autoprofiles that do not lead to EXEs.
            {
                App.rootHub.CheckHidHidePresence(autoProf.Path, autoProf.Filename, addExe);
            }
        }
    }

    public class ProgramItem
    {
        private string path;
        private string path_lowercase;
        private string filename;
        private string title;
        private string title_lowercase;
        private AutoProfileEntity matchedAutoProfile;
        private ImageSource exeicon;
        private bool turnoff;
        private AutoProfileDeviceOption deviceOption = AutoProfileDeviceOption.Any;
        private bool applyToAllControllers;

        public string Path { get => path;
            set
            {
                if (path == value) return;
                path = value;
                if (matchedAutoProfile != null)
                {
                    matchedAutoProfile.Path = value;
                }
            }
        }

        public string Title { get => title;
            set
            {
                if (title == value) return;
                title = value;
                if (matchedAutoProfile != null)
                {
                    matchedAutoProfile.Title = value;
                }

                TitleChanged?.Invoke(this, EventArgs.Empty);
                FilenameChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler TitleChanged;
        public AutoProfileEntity MatchedAutoProfile
        {
            get => matchedAutoProfile;
            set
            {
                matchedAutoProfile = value;
                if (matchedAutoProfile != null)
                {
                    title = matchedAutoProfile.Title ?? string.Empty;
                    title_lowercase = title.ToLower();
                    deviceOption = matchedAutoProfile.DeviceOption;
                    applyToAllControllers = matchedAutoProfile.ApplyToAllControllers;
                }

                MatchedAutoProfileChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler MatchedAutoProfileChanged;
        //public delegate void AutoProfileHandler(ProgramItem sender, bool added);
        //public event AutoProfileHandler AutoProfileAction;
        public string Filename
        {
            get
            {
                if (!string.IsNullOrEmpty(filename))
                {
                    return filename;
                }

                return string.IsNullOrEmpty(title) ? Translations.Strings.WindowTitleRule : title;
            }
        }
        public event EventHandler FilenameChanged;
        public ImageSource Exeicon { get => exeicon; }

        /// <summary>
        /// UI Automation uses ToString() as a list item's accessible name, so
        /// screen readers announce the rule's program instead of the type name.
        /// </summary>
        public override string ToString() => Filename;

        public bool Turnoff
        {
            get
            {
                bool result = turnoff;
                if (matchedAutoProfile != null)
                {
                    result = matchedAutoProfile.Turnoff;
                }

                return result;
            }
            set
            {
                turnoff = value;
                if (matchedAutoProfile != null)
                {
                    matchedAutoProfile.Turnoff = value;
                }

                TurnoffChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler TurnoffChanged;

        public AutoProfileDeviceOption DeviceOption
        {
            get
            {
                AutoProfileDeviceOption result = deviceOption;
                if (matchedAutoProfile != null)
                {
                    result = matchedAutoProfile.DeviceOption;
                }

                return result;
            }
            set
            {
                deviceOption = value;
                if (matchedAutoProfile != null)
                {
                    matchedAutoProfile.DeviceOption = value;
                }

                DeviceOptionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler DeviceOptionChanged;

        public bool ApplyToAllControllers
        {
            get
            {
                bool result = applyToAllControllers;
                if (matchedAutoProfile != null)
                {
                    result = matchedAutoProfile.ApplyToAllControllers;
                }

                return result;
            }
            set
            {
                applyToAllControllers = value;
                if (matchedAutoProfile != null)
                {
                    matchedAutoProfile.ApplyToAllControllers = value;
                }

                ApplyToAllControllersChanged?.Invoke(this, EventArgs.Empty);
                ControllerSpecificProfilesVisibleChanged?.Invoke(this, EventArgs.Empty);
                ExpandedControllerSpecificProfilesVisibleChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        public event EventHandler ApplyToAllControllersChanged;

        public Visibility ControllerSpecificProfilesVisible
        {
            get => ApplyToAllControllers ? Visibility.Collapsed : Visibility.Visible;
        }
        public event EventHandler ControllerSpecificProfilesVisibleChanged;

        public Visibility ExpandedControllerSpecificProfilesVisible
        {
            get
            {
                if (!ControlService.USING_MAX_CONTROLLERS || ApplyToAllControllers)
                {
                    return Visibility.Collapsed;
                }

                return Visibility.Visible;
            }
        }
        public event EventHandler ExpandedControllerSpecificProfilesVisibleChanged;

        public bool Exists
        {
            get => matchedAutoProfile != null;
        }
        public event EventHandler ExistsChanged;

        private int selectedIndexCon1 = 0;
        private int selectedIndexCon2 = 0;
        private int selectedIndexCon3 = 0;
        private int selectedIndexCon4 = 0;
        private int selectedIndexCon5 = 0;
        private int selectedIndexCon6 = 0;
        private int selectedIndexCon7 = 0;
        private int selectedIndexCon8 = 0;

        public int SelectedIndexCon1
        {
            get => selectedIndexCon1;
            set
            {
                if (selectedIndexCon1 == value) return;
                selectedIndexCon1 = value;
            }
        }

        public int SelectedIndexCon2
        {
            get => selectedIndexCon2;
            set
            {
                if (selectedIndexCon2 == value) return;
                selectedIndexCon2 = value;
            }
        }
        public int SelectedIndexCon3
        {
            get => selectedIndexCon3;
            set
            {
                if (selectedIndexCon3 == value) return;
                selectedIndexCon3 = value;
            }
        }
        public int SelectedIndexCon4
        {
            get => selectedIndexCon4;
            set
            {
                if (selectedIndexCon4 == value) return;
                selectedIndexCon4 = value;
            }
        }

        public int SelectedIndexCon5
        {
            get => selectedIndexCon5;
            set
            {
                if (selectedIndexCon5 == value) return;
                selectedIndexCon5 = value;
            }
        }

        public int SelectedIndexCon6
        {
            get => selectedIndexCon6;
            set
            {
                if (selectedIndexCon6 == value) return;
                selectedIndexCon6 = value;
            }
        }

        public int SelectedIndexCon7
        {
            get => selectedIndexCon7;
            set
            {
                if (selectedIndexCon7 == value) return;
                selectedIndexCon7 = value;
            }
        }

        public int SelectedIndexCon8
        {
            get => selectedIndexCon8;
            set
            {
                if (selectedIndexCon8 == value) return;
                selectedIndexCon8 = value;
            }
        }

        public Visibility ExpandedControllersVisible
        {
            get
            {
                Visibility temp = Visibility.Visible;
                if (!ControlService.USING_MAX_CONTROLLERS)
                {
                    temp = Visibility.Collapsed;
                }

                return temp;
            }
        }

        public ProgramItem(string path, AutoProfileEntity autoProfileEntity = null)
        {
            this.path = path;
            this.path_lowercase = path.ToLower();
            filename = System.IO.Path.GetFileNameWithoutExtension(path);
            this.matchedAutoProfile = autoProfileEntity;
            if (autoProfileEntity != null)
            {
                title = autoProfileEntity.Title;
                title_lowercase = title.ToLower();
                turnoff = autoProfileEntity.Turnoff;
                deviceOption = autoProfileEntity.DeviceOption;
                applyToAllControllers = autoProfileEntity.ApplyToAllControllers;
            }

            if (File.Exists(path))
            {
                using (Icon ico = Icon.ExtractAssociatedIcon(path))
                {
                    exeicon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    exeicon.Freeze();
                }
            }

            MatchedAutoProfileChanged += ProgramItem_MatchedAutoProfileChanged;
        }

        private void ProgramItem_MatchedAutoProfileChanged(object sender, EventArgs e)
        {
            if (matchedAutoProfile == null)
            {
                selectedIndexCon1 = 0;
                selectedIndexCon2 = 0;
                selectedIndexCon3 = 0;
                selectedIndexCon4 = 0;
                selectedIndexCon5 = 0;
                selectedIndexCon6 = 0;
                selectedIndexCon7 = 0;
                selectedIndexCon8 = 0;
            }

            ExistsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [SuppressUnmanagedCodeSecurity]
    class NativeMethods2
    {
        [DllImport("msi.dll", CharSet = CharSet.Auto)]
        public static extern uint MsiGetShortcutTarget(string targetFile, StringBuilder productCode, StringBuilder featureID, StringBuilder componentCode);

        [DllImport("msi.dll", CharSet = CharSet.Auto)]
        public static extern InstallState MsiGetComponentPath(string productCode, string componentCode, StringBuilder componentPath, ref int componentPathBufferSize);

        public const int MaxFeatureLength = 38;
        public const int MaxGuidLength = 38;
        public const int MaxPathLength = 1024;

        public enum InstallState
        {
            NotUsed = -7,
            BadConfig = -6,
            Incomplete = -5,
            SourceAbsent = -4,
            MoreData = -3,
            InvalidArg = -2,
            Unknown = -1,
            Broken = 0,
            Advertised = 1,
            Removed = 1,
            Absent = 2,
            Local = 3,
            Source = 4,
            Default = 5
        }
    }
}
