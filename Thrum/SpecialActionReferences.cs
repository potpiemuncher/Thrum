/*
Thrum
Copyright (C) 2026  Thrum contributors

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
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using DS4Windows;
using DS4WinWPF.DS4Control.DTOXml;

namespace DS4WinWPF
{
    /// <summary>
    /// Special actions are shared by all profiles, and a profile refers to them
    /// by name. Finds and updates those names in the profile files and in the
    /// controller slots that have a profile loaded.
    /// </summary>
    internal static class SpecialActionReferences
    {
        private const string ActionsElement = "ProfileActions";

        /// <summary>
        /// The profiles that have the action switched on. A file that cannot be
        /// read is left out.
        /// </summary>
        internal static List<string> ProfilesUsing(string profilesDirectory, string actionName)
        {
            List<string> names = new List<string>();
            foreach (string file in ProfileFiles(profilesDirectory))
            {
                if (TryLoad(file, out XDocument profile) &&
                    ActionNames(profile).Contains(actionName))
                {
                    names.Add(Path.GetFileNameWithoutExtension(file));
                }
            }

            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }

        /// <summary>
        /// Runs a change to the list of special actions, and takes it back when
        /// the list could not be saved. Otherwise a second try would find its own
        /// name taken, and the change would be gone after a restart.
        /// </summary>
        internal static bool TryChange(Func<bool> change)
        {
            List<SpecialAction> actions = Global.GetActions();
            SpecialAction[] before = actions.ToArray();
            if (change())
            {
                return true;
            }

            for (int i = 0; i < before.Length; i++)
            {
                if (i == actions.Count)
                {
                    actions.Add(before[i]);
                }
                else if (!ReferenceEquals(actions[i], before[i]))
                {
                    actions[i] = before[i];
                }
            }

            actions.RemoveRange(before.Length, actions.Count - before.Length);
            return false;
        }

        /// <summary>
        /// Saves an action that was edited, with its new name in every profile
        /// when it has one.
        /// </summary>
        /// <param name="oldName">The name it had, or null when it has not been
        /// renamed.</param>
        /// <param name="failedProfiles">The profiles that still have the old
        /// name.</param>
        /// <returns>False when the action could not be saved. Nothing has changed
        /// then.</returns>
        internal static bool SaveEdited(Func<bool> save, string profilesDirectory,
            string oldName, string newName, out List<string> failedProfiles)
        {
            failedProfiles = new List<string>();
            if (!TryChange(save))
            {
                return false;
            }

            if (oldName != null)
            {
                // Only once the renamed action is saved: the other way round, a
                // failure in between lost it. If this one cannot be written, the
                // old name stays in the file, unused, until the next save.
                Global.RemoveAction(oldName);
                failedProfiles = RenameInProfiles(profilesDirectory, oldName, newName);
            }

            return true;
        }

        /// <summary>
        /// Gives every profile that uses the action its new name. Without this
        /// the action silently stopped working in all of them.
        /// </summary>
        /// <returns>The profiles that could not be changed.</returns>
        internal static List<string> RenameInProfiles(string profilesDirectory,
            string oldName, string newName)
        {
            List<string> failed = new List<string>();
            foreach (string file in ProfileFiles(profilesDirectory))
            {
                if (!TryLoad(file, out XDocument profile) ||
                    !ActionNames(profile).Contains(oldName))
                {
                    continue;
                }

                XElement element = profile.Root.Element(ActionsElement);
                element.Value = string.Join("/",
                    ActionNames(profile).Select(name => name == oldName ? newName : name));
                try
                {
                    SafeFileWriter.WriteAllText(file, ToText(profile));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    failed.Add(Path.GetFileNameWithoutExtension(file));
                }
            }

            return failed;
        }

        /// <summary>
        /// Call after any change to the list of special actions. Every slot keeps
        /// the actions of its profile and their position in the list, so the
        /// other controllers went on running the old version.
        /// </summary>
        /// <param name="oldName">Set together with <paramref name="newName"/> when
        /// an action was renamed.</param>
        internal static void RefreshSlots(string oldName = null, string newName = null)
        {
            for (int i = 0; i < Global.ProfileActions.Length; i++)
            {
                int slot = i;
                void Refresh()
                {
                    int index = oldName == null ? -1 : Global.ProfileActions[slot].IndexOf(oldName);
                    if (index >= 0)
                    {
                        Global.ProfileActions[slot][index] = newName;
                    }

                    Global.CacheExtraProfileInfo(slot);
                }

                // The controller's input thread reads these lists.
                DS4Device device = slot < ControlService.CURRENT_DS4_CONTROLLER_LIMIT
                    ? App.rootHub?.DS4Controllers[slot]
                    : null;
                if (device != null)
                {
                    device.RunWithReportingPaused(Refresh);
                }
                else
                {
                    Refresh();
                }
            }
        }

        private static IEnumerable<string> ProfileFiles(string directory) =>
            Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*.xml")
                : Array.Empty<string>();

        private static string[] ActionNames(XDocument profile) =>
            ((string)profile.Root.Element(ActionsElement) ?? string.Empty).Split('/');

        private static bool TryLoad(string file, out XDocument profile)
        {
            try
            {
                profile = XDocument.Load(file, LoadOptions.PreserveWhitespace);
                return true;
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException || ex is XmlException)
            {
                profile = null;
                return false;
            }
        }

        private static string ToText(XDocument profile)
        {
            using Utf8StringWriter text = new Utf8StringWriter();
            // Keeps the file's own layout; line ends are read as \n and have to
            // become Windows ones again.
            using (XmlWriter writer = XmlWriter.Create(text, new XmlWriterSettings
            {
                Indent = false,
                NewLineChars = "\r\n",
                NewLineHandling = NewLineHandling.Replace,
            }))
            {
                profile.Save(writer);
            }

            return text.ToString();
        }
    }
}
