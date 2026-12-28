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
using DS4Windows;

namespace DS4WinWPF
{
    /// <summary>
    /// Renames a profile together with everything that points at it by name.
    /// Only the file used to be renamed, so controllers, linked profiles, Auto
    /// Profiles rules and "Load a Profile" actions kept a name that no longer
    /// existed.
    /// </summary>
    internal static class ProfileRenamer
    {
        /// <param name="rules">The Auto Profiles list the app uses, or null.
        /// </param>
        /// <param name="problem">A message for the user, or null when everything
        /// was renamed and saved.</param>
        /// <returns>True when the profile has its new name. The new name may
        /// still be missing from a file that could not be saved; the message
        /// says which.</returns>
        public static bool Rename(string oldName, string newName,
            AutoProfileHolder rules, out string problem)
        {
            problem = null;
            if (string.IsNullOrWhiteSpace(newName) ||
                newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                problem = "This name cannot be used for a profile. Enter another name.";
                return false;
            }

            if (oldName == newName)
            {
                return true;
            }

            string folder = Path.Combine(Global.appdatapath, "Profiles");
            string oldPath = Path.Combine(folder, $"{oldName}.xml");
            string newPath = Path.Combine(folder, $"{newName}.xml");
            // Changing only upper and lower case finds the profile itself.
            if (!IsSame(oldName, newName) && File.Exists(newPath))
            {
                problem = $"A profile named \"{newName}\" already exists. Enter another name.";
                return false;
            }

            try
            {
                File.Move(oldPath, newPath);
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                problem = $"The profile \"{oldName}\" could not be renamed. Another program may be using it. Nothing was changed, so you can try again. ({ex.Message})";
                return false;
            }

            // Names in memory first: a controller can load its profile at any
            // moment, and a name without a file leaves it with nothing.
            bool slots = RenameInSlots(oldName, newName);
            bool links = RenameLinks(oldName, newName);
            bool actions = RenameInActions(oldName, newName);
            bool ruleNames = RenameInRules(rules, oldName, newName);

            MoveBackup(oldPath + ".bak", newPath + ".bak");

            List<string> failed = RenameInProfileFiles(folder, oldName, newName);
            if (slots && !Global.Save())
            {
                failed.Add("Profiles.xml");
            }

            if (links && !Global.store.SaveLinkedProfiles())
            {
                failed.Add("LinkedProfiles.xml");
            }

            if (actions && !Global.store.SaveActions())
            {
                failed.Add("Actions.xml");
            }

            if (ruleNames && !rules.Save(Path.Combine(Global.appdatapath, "Auto Profiles.xml")))
            {
                failed.Add("Auto Profiles.xml");
            }

            if (failed.Count > 0)
            {
                problem = $"The profile was renamed to \"{newName}\", but the new name could not be saved in: {string.Join(", ", failed)}. After a restart these can still use the old name. Check them then and choose \"{newName}\" again.";
            }

            return true;
        }

        private static bool IsSame(string first, string second) =>
            string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        private static bool Replace(string[] names, string oldName, string newName)
        {
            bool changed = false;
            for (int i = 0; i < names.Length; i++)
            {
                if (IsSame(names[i], oldName))
                {
                    names[i] = newName;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool RenameInSlots(string oldName, string newName)
        {
            BackingStore store = Global.store;
            Replace(Global.tempprofilename, oldName, newName);
            Replace(store.loadedProfile, oldName, newName);
            Replace(store.unreadProfile, oldName, newName);
            Replace(store.dualSenseMuteOnProfileName, oldName, newName);
            Replace(store.dualSenseMuteOffProfileName, oldName, newName);

            bool changed = Replace(store.profilePath, oldName, newName);
            changed |= Replace(store.olderProfilePath, oldName, newName);

            string[] swipe = store.swipeProfileList.ToArray();
            if (Replace(swipe, oldName, newName))
            {
                store.swipeProfileList = swipe.ToList();
                changed = true;
            }

            return changed;
        }

        private static bool RenameLinks(string oldName, string newName)
        {
            Dictionary<string, string> links = Global.store.linkedProfiles;
            List<string> controllers = links.Where(link => IsSame(link.Value, oldName))
                .Select(link => link.Key).ToList();
            foreach (string controller in controllers)
            {
                links[controller] = newName;
            }

            return controllers.Count > 0;
        }

        private static bool RenameInActions(string oldName, string newName)
        {
            bool changed = false;
            foreach (SpecialAction action in Global.store.actions)
            {
                if (IsSame(action.prevProfileName, oldName))
                {
                    action.prevProfileName = newName;
                }

                if (action.typeID == SpecialAction.ActionTypeId.Profile &&
                    IsSame(action.details, oldName))
                {
                    action.details = newName;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool RenameInRules(AutoProfileHolder rules, string oldName,
            string newName)
        {
            bool changed = false;
            if (rules != null)
            {
                foreach (AutoProfileEntity rule in rules.AutoProfileColl)
                {
                    changed |= Replace(rule.ProfileNames, oldName, newName);
                }
            }

            return changed;
        }

        /// <summary>
        /// The profiles a DualSense mute button switches to are stored in the
        /// profile files themselves.
        /// </summary>
        private static List<string> RenameInProfileFiles(string folder, string oldName,
            string newName)
        {
            List<string> failed = new List<string>();
            foreach (string path in Directory.GetFiles(folder, "*.xml"))
            {
                XmlDocument doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
                if (SettingsFileReader.Read(path, doc.LoadXml, out _) != SettingsFileStatus.Loaded)
                {
                    // Loading that profile reports the problem.
                    continue;
                }

                bool changed = false;
                foreach (string element in new[] { "DualSenseMuteOnProfileName", "DualSenseMuteOffProfileName" })
                {
                    XmlNode node = doc.DocumentElement[element];
                    if (node != null && IsSame(node.InnerText, oldName))
                    {
                        node.InnerText = newName;
                        changed = true;
                    }
                }

                if (changed && !SafeFileWriter.TryWriteAllText(path, doc.OuterXml))
                {
                    failed.Add(Path.GetFileName(path));
                }
            }

            return failed;
        }

        // The backup belongs to the renamed profile. Left behind, it would be
        // restored for a later profile that happens to get the old name.
        private static void MoveBackup(string oldPath, string newPath)
        {
            try
            {
                if (File.Exists(oldPath))
                {
                    File.Move(oldPath, newPath, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                AppLogger.LogToGui($"The backup of a renamed profile was not renamed: {ex.Message}", false);
            }
        }
    }
}
