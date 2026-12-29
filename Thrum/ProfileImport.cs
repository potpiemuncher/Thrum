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

using System.IO;
using System.Xml;
using DS4Windows;

namespace DS4WinWPF
{
    /// <summary>
    /// Writes an imported profile. It was copied straight over a profile of the
    /// same name: a copy that failed halfway left neither of the two, and the
    /// replaced one was gone. Now it stays as <c>&lt;name&gt;.xml.bak</c>.
    /// </summary>
    internal static class ProfileImport
    {
        /// <param name="changed">The profile to write in place of the file's
        /// contents, or null to copy the file as it is.</param>
        public static void Write(string source, string destination,
            XmlDocument changed)
        {
            byte[] contents;
            if (changed == null)
            {
                contents = File.ReadAllBytes(source);
            }
            else
            {
                using MemoryStream stream = new MemoryStream();
                changed.Save(stream);
                contents = stream.ToArray();
            }

            SafeFileWriter.WriteAllBytes(destination, contents);
        }
    }
}
