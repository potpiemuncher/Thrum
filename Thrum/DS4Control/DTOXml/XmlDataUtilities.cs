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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace DS4WinWPF.DS4Control.DTOXml
{
    internal static class XmlDataUtilities
    {
        public static bool StrToBool(string str)
        {
            bool.TryParse(str, out bool result);
            return result;
        }

        /// <summary>
        /// Reads one decimal number that older versions wrote in the language
        /// of the app, so "1,5" and "1.5" both mean one and a half whatever
        /// the language is now. No grouping: with it, "1,5" reads as 15 in
        /// English and "1.5" as 15 in German.
        /// </summary>
        public static bool TryParseDecimal(string str, out double result)
        {
            // U+066B is the Arabic decimal separator.
            string text = (str ?? string.Empty).Replace(',', '.').Replace('\u066B', '.');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out result) &&
                double.IsFinite(result))
            {
                return true;
            }

            result = 0.0;
            return false;
        }
    }

    /// <summary>
    /// StringWriter derived class used to ensure XML encoding is declared
    /// as utf-8 rather than utf-16
    /// </summary>
    public sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
