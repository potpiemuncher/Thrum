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
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace DS4Windows
{
    /// <summary>
    /// The renamed copy of the program that Settings can keep beside it, for
    /// games that look for a known name. Only the exe is copied: it carries
    /// the name of the DLL it starts, and that finds its own .json files.
    /// </summary>
    internal static class CustomExeFile
    {
        private static readonly string[] DeviceNames =
            { "CON", "PRN", "AUX", "NUL" };

        /// <summary>The name without spaces around it and without ".exe".</summary>
        internal static string Normalize(string name)
        {
            name = (name ?? string.Empty).Trim();
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4).TrimEnd() : name;
        }

        /// <summary>
        /// Makes the copy <paramref name="newName"/> and then removes
        /// <paramref name="oldName"/>; either may be empty. Returns null when
        /// the new name is in place, else what is wrong, for the user. Nothing
        /// has changed in that case.
        /// </summary>
        /// <param name="ownExe">Full path of the running program.</param>
        /// <param name="oldLeft">Why the old copy is still there, or null.</param>
        internal static string Change(string ownExe, string oldName,
            string newName, out string oldLeft)
        {
            oldLeft = null;
            if (newName.Length > 0)
            {
                string problem = GetProblem(ownExe, newName);
                if (problem != null)
                {
                    return problem;
                }

                try
                {
                    File.Copy(ownExe, PathOf(ownExe, newName), overwrite: true);
                }
                catch (UnauthorizedAccessException ex)
                {
                    return ex.Message + " A custom exe name needs a program folder " +
                        "you can write to, such as an installation for your account only.";
                }
                catch (IOException ex)
                {
                    return ex.Message;
                }
            }

            if (!string.IsNullOrEmpty(oldName) &&
                !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            {
                oldLeft = RemoveOld(ownExe, oldName);
            }

            return null;
        }

        private static string GetProblem(string ownExe, string name)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.EndsWith('.') || IsDeviceName(name))
            {
                return "Windows does not allow this as a file name.";
            }

            // Such a copy would be started, or taken for malware, in place of
            // the real one.
            if (File.Exists(Path.Combine(Environment.SystemDirectory, name + ".exe")) ||
                File.Exists(Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.Windows), name + ".exe")))
            {
                return "Windows has a program with this name. Choose another one.";
            }

            string path = PathOf(ownExe, name);
            if (string.Equals(path, ownExe, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ProductInfo.ExeBaseName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return "This is the name of the program itself. Choose another one.";
            }

            return File.Exists(path) && !IsCopy(ownExe, path)
                ? "The program folder already has another file with this name." : null;
        }

        private static string RemoveOld(string ownExe, string name)
        {
            string path = PathOf(ownExe, name);
            try
            {
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    string.Equals(name, ProductInfo.ExeBaseName,
                        StringComparison.OrdinalIgnoreCase) ||
                    !File.Exists(path) || !IsCopy(ownExe, path))
                {
                    return null;
                }

                File.Delete(path);

                // Earlier versions meant to copy these two as well.
                foreach (string extension in new[] { ".runtimeconfig.json", ".deps.json" })
                {
                    File.Delete(Path.ChangeExtension(path, null) + extension);
                }

                return null;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException ||
                ex is IOException)
            {
                return ex.Message;
            }
        }

        private static string PathOf(string ownExe, string name) =>
            Path.Combine(Path.GetDirectoryName(ownExe), name + ".exe");

        private static bool IsDeviceName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd();
            return DeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase) ||
                stem.Length == 4 && char.IsDigit(stem[3]) &&
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Whether this is a copy of the program, of this version or another.
        /// </summary>
        private static bool IsCopy(string ownExe, string path)
        {
            string own = FileVersionInfo.GetVersionInfo(ownExe).OriginalFilename;
            return !string.IsNullOrEmpty(own) && string.Equals(own,
                FileVersionInfo.GetVersionInfo(path).OriginalFilename,
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
