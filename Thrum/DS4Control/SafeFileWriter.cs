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
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Writes settings files so that a crash, a killed process or a power cut
    /// leaves either the old file or the new one, never a truncated one, and
    /// keeps the previous version as <c>&lt;name&gt;.bak</c>.
    ///
    /// <para>Settings used to be written with <c>new StreamWriter(path,
    /// false)</c>, which empties the file first. Losing power during a save
    /// (it runs on every settings change and on exit) left an empty or partial
    /// Profiles.xml; the next launch silently used defaults and the next save
    /// overwrote what was left.</para>
    /// </summary>
    internal static class SafeFileWriter
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>
        /// Writes a settings file and logs why when that fails.
        /// </summary>
        /// <returns>False when the file was not written.</returns>
        public static bool TryWriteAllText(string path, string contents)
        {
            if (!SettingsFileRecovery.MaySave(path))
            {
                return false;
            }

            try
            {
                WriteAllText(path, contents);
                return true;
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                AppLogger.LogToGui($"Could not save {path}: {ex.Message}", true);
                return false;
            }
        }

        public static void WriteAllText(string path, string contents) =>
            WriteAllBytes(path, Utf8NoBom.GetBytes(contents));

        public static void WriteAllBytes(string path, byte[] contents)
        {
            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath);
            // The temporary name must not end in .xml: profile folders are
            // listed with "*.xml".
            string temporaryPath = Path.Combine(directory,
                "." + Path.GetFileName(fullPath) + "." +
                Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream stream = new FileStream(temporaryPath,
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                    FileOptions.WriteThrough))
                {
                    stream.Write(contents, 0, contents.Length);
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(fullPath))
                {
                    try
                    {
                        File.Replace(temporaryPath, fullPath, fullPath + ".bak",
                            ignoreMetadataErrors: true);
                    }
                    catch (IOException) when (File.Exists(temporaryPath))
                    {
                        // ReplaceFile is not available on every volume (some
                        // network shares and non-NTFS drives used for portable
                        // copies). Same result in two steps. ReplaceFile can
                        // also fail after it has already moved the target to
                        // the backup name; then there is nothing left to copy.
                        if (File.Exists(fullPath))
                        {
                            File.Copy(fullPath, fullPath + ".bak", overwrite: true);
                        }

                        File.Move(temporaryPath, fullPath, overwrite: true);
                    }
                }
                else
                {
                    File.Move(temporaryPath, fullPath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>
    /// What to do when a settings file cannot be read: use the backup that
    /// <see cref="SafeFileWriter"/> keeps, set the damaged file aside so the
    /// next save cannot overwrite it, and tell the user once, in plain words,
    /// after the main window is up. A damaged Profiles.xml used to be logged
    /// only to the log file and replaced with defaults on the next save.
    /// </summary>
    internal static class SettingsFileRecovery
    {
        private static string pendingNotice;

        // Files that exist but could not be opened. The app runs on empty or
        // default values then, and saving those would replace the real file.
        private static readonly ConcurrentDictionary<string, bool> unopened =
            new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A message for the user, or null. Read once by the app after the
        /// main window is shown.
        /// </summary>
        public static string TakePendingNotice() =>
            Interlocked.Exchange(ref pendingNotice, null);

        /// <summary>
        /// Loads a file that the app keeps in memory and later writes back as a
        /// whole. A file that another program holds is left alone and is not
        /// saved over either; only a damaged one is replaced by its backup.
        /// </summary>
        /// <param name="path">The file to load.</param>
        /// <param name="description">Plain name of the file.</param>
        /// <param name="parse">Gets the text; throws if it makes no sense.
        /// </param>
        /// <param name="setAsideDamaged">True to move a damaged file away even
        /// without a good backup, so the app can start a new one.</param>
        /// <param name="error">Why the file was not loaded, or null.</param>
        public static SettingsFileStatus Load(string path, string description,
            Action<string> parse, bool setAsideDamaged, out string error)
        {
            SettingsFileStatus status = SettingsFileReader.Read(path, parse, out error);
            unopened.TryRemove(Path.GetFullPath(path), out _);
            if (status == SettingsFileStatus.Unavailable)
            {
                unopened[Path.GetFullPath(path)] = true;
                Announce($"{description} could not be opened, because another program is using it or access was denied. {ProductInfo.ProductName} runs without it for now, and changes to it will not be saved. Close the other program, then start {ProductInfo.ProductName} again.");
            }
            else if (status == SettingsFileStatus.Damaged)
            {
                Func<string, bool> tryLoad = backup =>
                    SettingsFileReader.Read(backup, parse, out _) == SettingsFileStatus.Loaded;
                if (setAsideDamaged ? Recover(path, description, tryLoad) :
                    TryRestoreFromBackup(path, description, tryLoad))
                {
                    status = SettingsFileStatus.Loaded;
                }
            }

            return status;
        }

        /// <summary>
        /// False, with a log message, for a file that could not be opened when
        /// it was loaded.
        /// </summary>
        public static bool MaySave(string path)
        {
            if (!unopened.ContainsKey(Path.GetFullPath(path)))
            {
                return true;
            }

            AppLogger.LogToGui($"{Path.GetFileName(path)} was not saved, because it could not be opened when {ProductInfo.ProductName} started. Start {ProductInfo.ProductName} again.", true);
            return false;
        }

        private static void Announce(string message)
        {
            AppLogger.LogToGui(message, true);
            Interlocked.Exchange(ref pendingNotice,
                pendingNotice == null ? message : pendingNotice + "\n\n" + message);
        }

        /// <param name="path">The file that failed to load.</param>
        /// <param name="description">Plain name of the file, for example
        /// "Thrum's settings".</param>
        /// <param name="tryLoad">Loads a given path; false if it cannot be
        /// read.</param>
        /// <returns>True if the backup was loaded.</returns>
        public static bool Recover(string path, string description,
            Func<string, bool> tryLoad)
        {
            string backupPath = path + ".bak";
            string keptAs = SetAside(path);
            bool restored = false;
            if (File.Exists(backupPath))
            {
                try
                {
                    restored = tryLoad(backupPath);
                    if (restored)
                    {
                        File.Copy(backupPath, path, overwrite: true);
                    }
                }
                catch (Exception ex) when (ex is IOException ||
                    ex is UnauthorizedAccessException)
                {
                }
            }

            string kept = keptAs != null
                ? $" The damaged file was kept as {Path.GetFileName(keptAs)}."
                : string.Empty;
            string message = restored
                ? $"{description} could not be read, so the previous copy was restored. Changes made since the last save may be missing.{kept}"
                : $"{description} could not be read, so default settings are being used.{kept}";
            Announce(message);
            return restored;
        }

        /// <summary>
        /// For files where using defaults would lose data the user can still
        /// fix by hand (a profile, the Auto Profiles list): restore the backup
        /// only if it loads, and otherwise leave the damaged file where it is.
        /// Profile files and Auto Profiles.xml used to load empty, and the next
        /// save rotated the damaged file into .bak, destroying the good copy.
        /// </summary>
        /// <returns>True if the backup was loaded and put back.</returns>
        public static bool TryRestoreFromBackup(string path, string description,
            Func<string, bool> tryLoad)
        {
            string backupPath = path + ".bak";
            if (!File.Exists(backupPath))
            {
                return false;
            }

            bool loaded;
            try
            {
                loaded = tryLoad(backupPath);
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                loaded = false;
            }

            if (!loaded)
            {
                return false;
            }

            string keptAs = SetAside(path);
            try
            {
                File.Copy(backupPath, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
            }

            string kept = keptAs != null
                ? $" The damaged file was kept as {Path.GetFileName(keptAs)}."
                : string.Empty;
            string message = $"{description} could not be read, so the previous copy was restored. Changes made since the last save may be missing.{kept}";
            Announce(message);
            return true;
        }

        private static string SetAside(string path)
        {
            try
            {
                string stem = path + ".damaged-" +
                    DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string target = stem;
                for (int attempt = 2; File.Exists(target); attempt++)
                {
                    target = stem + "-" + attempt.ToString(CultureInfo.InvariantCulture);
                }

                File.Move(path, target);
                return target;
            }
            catch (Exception ex) when (ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
}
