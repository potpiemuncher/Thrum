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
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DS4WinWPF
{
    /// <summary>
    /// A profile as listed in the UI.
    ///
    /// <para><b>Why this implements <see cref="INotifyPropertyChanged"/>.</b>
    /// The Name/NameChanged pair alone makes WPF bind through a
    /// <c>PropertyDescriptor</c> and hook <c>NameChanged</c> by reflection.
    /// When a bound element's data item then turns into an empty string -
    /// which is what a ComboBox hands its selection box the moment the
    /// selection clears - WPF drills into the string as an empty collection,
    /// keeps the old descriptor, and reflectively adds the handler to its
    /// NullDataItem sentinel: <c>TargetException: Object does not match
    /// target type</c>, and the process dies. Seen on the Overview Active
    /// Profile combo when the service stopped (2026-09-07). With
    /// <see cref="INotifyPropertyChanged"/> WPF uses a plain PropertyInfo and
    /// never takes that path.</para>
    /// </summary>
    public class ProfileEntity : INotifyPropertyChanged
    {
        private string name;
        public string Name
        {
            get => name;
            set
            {
                if (name == value) return;
                name = value;
                NameChanged?.Invoke(this, EventArgs.Empty);
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
            }
        }

        public event EventHandler NameChanged;
        public event PropertyChangedEventHandler PropertyChanged;
        public event EventHandler ProfileSaved;
        public event EventHandler ProfileDeleted;

        /// <summary>
        /// UI Automation uses ToString() as a list item's accessible name, so
        /// screen readers announce the profile name instead of the type name.
        /// </summary>
        public override string ToString() => name;

        /// <returns>False when the file could not be deleted.</returns>
        public bool DeleteFile()
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                string filepath = DS4Windows.Global.appdatapath + @"\Profiles\" + name + ".xml";
                if (File.Exists(filepath))
                {
                    try
                    {
                        File.Delete(filepath);
                    }
                    catch (Exception ex) when (ex is IOException ||
                        ex is UnauthorizedAccessException)
                    {
                        // Nothing above this handles it, so a file held by
                        // another program closed the app.
                        DS4Windows.AppLogger.LogToGui($"The profile \"{name}\" could not be deleted. Another program may be using it. ({ex.Message})", true);
                        return false;
                    }

                    ProfileDeleted?.Invoke(this, EventArgs.Empty);
                }
            }

            return true;
        }

        /// <returns>False when the profile has no name or could not be
        /// written.</returns>
        public bool SaveProfile(int deviceNum)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            bool saved = DS4Windows.Global.SaveProfile(deviceNum, name);
            DS4Windows.Global.CacheExtraProfileInfo(deviceNum);
            return saved;
        }

        public void FireSaved()
        {
            ProfileSaved?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Renames the profile and every reference to it.
        /// </summary>
        /// <returns>Null, or a message for the user when something went wrong.
        /// The message is in the log as well.</returns>
        public string RenameProfile(string newProfileName)
        {
            if (ProfileRenamer.Rename(name, newProfileName,
                AutoProfileHolder.Current, out string problem))
            {
                // Send NameChanged event so controls get updated with new name
                Name = newProfileName;
            }

            if (problem != null)
            {
                DS4Windows.AppLogger.LogToGui(problem, true);
            }

            return problem;
        }
    }
}
