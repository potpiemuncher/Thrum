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

using System.Linq;

namespace DS4Windows
{
    /// <summary>
    /// Copies the settings out of a folder that cannot be written to, and says
    /// what really happened. The message used to be "Copy complete ... remove
    /// settings from Program Directory" even when nothing was copied, and
    /// following it deleted the only copy.
    /// </summary>
    internal static class UnwritableSettingsCopy
    {
        /// <param name="from">The folder in use now.</param>
        /// <param name="to">The user data folder.</param>
        /// <param name="message">What to tell the user.</param>
        /// <returns>True when every settings file was copied.</returns>
        public static bool Run(string from, string to, out string message)
        {
            const string next = "Start it again and choose the user data folder when it asks where to store settings.";
            ImportPlan plan = new ImportPlanner().CreatePlan(from, to);
            if (plan.IsEmpty)
            {
                message = $"There were no settings to copy in {from}. {ProductInfo.ProductName} will now close. {next}";
                return false;
            }

            ImportResult result = new ImportExecutor().Execute(plan);
            string[] notCopied = result.Items
                .Where(item => item.Outcome != ImportItemOutcome.Copied)
                .Select(item => item.Outcome == ImportItemOutcome.SkippedExisting
                    ? $"{item.Item.RelativePath}: already in the user data folder, left as it is"
                    : $"{item.Item.RelativePath}: {item.FailureMessage}")
                .ToArray();
            if (notCopied.Length == 0)
            {
                message = $"Your settings were copied to {to}. {ProductInfo.ProductName} will now close. {next}";
                return true;
            }

            const int shown = 10;
            string more = notCopied.Length > shown ?
                $"\nand {notCopied.Length - shown} more" : string.Empty;
            message = $"Not all settings were copied. Do not delete anything in {from}: it may hold the only copy.\n\n" +
                $"Not copied:\n{string.Join("\n", notCopied.Take(shown))}{more}\n\n" +
                $"{ProductInfo.ProductName} will now close.";
            return false;
        }
    }
}
