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
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;
using DS4Windows;
using DS4WinWPF.DS4Control.DTOXml;

namespace DS4WinWPF.DS4Control
{
    public static class OutputSlotPersist
    {
        private const string CONFIG_FILENAME = "OutputSlots.xml";

        public static bool ReadConfig(OutputSlotManager slotManager)
        {
            string output_path = Path.Combine(Global.appdatapath, CONFIG_FILENAME);
            return SettingsFileRecovery.Load(output_path,
                "The output slot settings file (OutputSlots.xml)",
                text =>
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(OutputSlotPersistDTO));
                    using StringReader sr = new StringReader(text);
                    OutputSlotPersistDTO dto = serializer.Deserialize(sr) as OutputSlotPersistDTO;
                    dto.MapTo(slotManager);
                }, setAsideDamaged: false, out _) == SettingsFileStatus.Loaded;
        }

        public static bool WriteConfig(OutputSlotManager slotManager)
        {
            bool result = false;

            string output_path = Path.Combine(Global.appdatapath, CONFIG_FILENAME);
            if (!SettingsFileRecovery.MaySave(output_path))
            {
                return false;
            }

            string testStr = string.Empty;
            XmlSerializer serializer = new XmlSerializer(typeof(OutputSlotPersistDTO));
            using (Utf8StringWriter strWriter = new Utf8StringWriter())
            {
                using XmlWriter xmlWriter = XmlWriter.Create(strWriter,
                    new XmlWriterSettings()
                    {
                        Encoding = Encoding.UTF8,
                        Indent = true,
                    });

                // Write header explicitly
                xmlWriter.WriteStartDocument();
                xmlWriter.WriteComment(string.Format(" Made with " + ProductInfo.ProductName + " version {0} ", Global.exeversion));
                xmlWriter.WriteWhitespace("\r\n");
                xmlWriter.WriteWhitespace("\r\n");

                // Write root element and children
                OutputSlotPersistDTO dto = new OutputSlotPersistDTO();
                dto.MapFrom(slotManager);
                // Omit xmlns:xsi and xmlns:xsd from output
                serializer.Serialize(xmlWriter, dto,
                    new XmlSerializerNamespaces(new[] { XmlQualifiedName.Empty }));
                xmlWriter.Flush();
                xmlWriter.Close();

                testStr = strWriter.ToString();
                //Trace.WriteLine("TEST OUTPUT");
                //Trace.WriteLine(testStr);
            }

            // Written at every exit, including sign-out: an in-place truncating
            // write cut short there left an empty file and every Permanent slot
            // reservation was silently dropped at the next start.
            try
            {
                SafeFileWriter.WriteAllText(output_path, testStr);
                result = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException ||
                ex is IOException)
            {
                AppLogger.LogToGui(
                    $"Could not save the output slot settings to {output_path}: {ex.Message}",
                    true);
                result = false;
            }

            return result;
        }
    }
}