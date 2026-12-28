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
using System.IO;
using System.Threading;
using System.Xml.Serialization;
using DS4WinWPF.DS4Control.DTOXml;

namespace DS4Windows
{
    internal enum SettingsFileStatus
    {
        Loaded,
        Missing,

        /// <summary>The file is there, but another program holds it or access
        /// is denied. Its content is unknown and must not be replaced.</summary>
        Unavailable,

        /// <summary>The file was read and its content makes no sense.</summary>
        Damaged,
    }

    /// <summary>
    /// Reads a settings file and tells "cannot be opened right now" apart from
    /// "damaged". Antivirus, backup and sync programs hold files for a moment;
    /// that used to count as damage, so an older backup was loaded and the
    /// healthy file was renamed.
    /// </summary>
    internal static class SettingsFileReader
    {
        internal const int MaxAttempts = 5;

        /// <summary>Time between attempts. Tests shorten it.</summary>
        internal static int RetryDelayMs = 100;

        /// <param name="path">The file to read.</param>
        /// <param name="parse">Gets the whole text. Anything it throws means
        /// the content is damaged.</param>
        /// <param name="error">Why the file could not be read, or null.</param>
        /// <param name="retry">False to try only once, for a file that was
        /// already found locked.</param>
        public static SettingsFileStatus Read(string path, Action<string> parse,
            out string error, bool retry = true)
        {
            error = null;
            if (!File.Exists(path))
            {
                return SettingsFileStatus.Missing;
            }

            string text = null;
            for (int attempt = 1; text == null; attempt++)
            {
                try
                {
                    // No FileShare.Write: a file that is still being written
                    // would read as a truncated, "damaged" one.
                    using FileStream stream = new FileStream(path, FileMode.Open,
                        FileAccess.Read, FileShare.Read | FileShare.Delete);
                    using StreamReader reader = new StreamReader(stream);
                    text = reader.ReadToEnd();
                }
                catch (Exception ex) when (ex is FileNotFoundException ||
                    ex is DirectoryNotFoundException)
                {
                    return SettingsFileStatus.Missing;
                }
                catch (Exception ex) when (ex is IOException ||
                    ex is UnauthorizedAccessException)
                {
                    if (!retry || attempt >= MaxAttempts)
                    {
                        error = ex.Message;
                        return SettingsFileStatus.Unavailable;
                    }

                    Thread.Sleep(RetryDelayMs);
                }
            }

            try
            {
                parse(text);
                return SettingsFileStatus.Loaded;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // XmlSerializer wraps the useful message ("... line 4,
                // position 7") in an InvalidOperationException.
                error = ex.InnerException?.Message ?? ex.Message;
                return SettingsFileStatus.Damaged;
            }
        }
    }

    /// <summary>
    /// Reads and checks a whole profile file without touching any controller
    /// slot. The slot used to be reset first, so a profile that then turned out
    /// to be unreadable left the controller with default settings.
    /// </summary>
    internal sealed class ProfileFile
    {
        public SettingsFileStatus Status { get; private set; }
        public string Error { get; private set; }
        public ProfileDTO Profile { get; private set; }

        /// <summary>The file has an old layout and should be saved again.</summary>
        public bool Migrated { get; private set; }

        /// <summary>
        /// Reads a profile. A damaged one is replaced by its backup when the
        /// backup is good.
        /// </summary>
        public static ProfileFile Read(string path, int device, bool retry = true)
        {
            ProfileFile result = ReadOnly(path, device, retry);
            if (result.Status == SettingsFileStatus.Damaged)
            {
                SettingsFileRecovery.TryRestoreFromBackup(path,
                    $"The profile \"{Path.GetFileNameWithoutExtension(path)}\"",
                    backup =>
                    {
                        ProfileFile previous = ReadOnly(backup, device);
                        if (previous.Status != SettingsFileStatus.Loaded)
                        {
                            return false;
                        }

                        result = previous;
                        return true;
                    });
            }

            return result;
        }

        private static ProfileFile ReadOnly(string path, int device, bool retry = true)
        {
            ProfileFile result = new ProfileFile();
            result.Status = SettingsFileReader.Read(path,
                text => result.Parse(text, device), out string error, retry);
            result.Error = error;
            return result;
        }

        private void Parse(string text, int device)
        {
            ProfileMigration migration = new ProfileMigration(text);
            if (migration.RequiresMigration())
            {
                migration.Migrate();
                Migrated = true;
            }

            text = migration.CurrentMigrationText;
            migration.Close();

            using StringReader reader = new StringReader(text);
            ProfileDTO dto = (ProfileDTO)ProfileDTO.SharedSerializer.Deserialize(reader);
            dto.DeviceIndex = device;

            // Some bad values (a colour of "256,0,0", a macro step that is not a
            // number) only show when they are copied to a slot. Try that on
            // settings that no controller uses.
            dto.MapTo(new BackingStore());
            Profile = dto;
        }
    }
}
