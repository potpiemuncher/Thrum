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
using System.Globalization;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Writes down how long the backend takes to create each virtual
    /// controller. It went from 0.1 to 2 seconds with one backend update and
    /// nothing in the log showed it.
    /// </summary>
    internal sealed class VirtualOutputConnectTiming
    {
        internal static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(1);

        internal static readonly VirtualOutputConnectTiming Shared =
            new VirtualOutputConnectTiming(
                (message, warning) => AppLogger.LogToGui(message, warning));

        private readonly Action<string, bool> log;
        private int warned;

        public VirtualOutputConnectTiming(Action<string, bool> log)
        {
            this.log = log;
        }

        /// <summary>One line each time; a warning the first time it is slow.</summary>
        public void Report(string deviceName, TimeSpan elapsed)
        {
            string seconds = elapsed.TotalSeconds.ToString("0.0",
                CultureInfo.InvariantCulture);
            log($"VIIPER created virtual {deviceName} in {seconds} s", false);
            if (elapsed > SlowAfter &&
                Interlocked.Exchange(ref warned, 1) == 0)
            {
                log($"Creating a virtual controller took {seconds} s, which is slow. " +
                    "If your controllers take long to appear, use " +
                    "\"Install / Repair VIIPER\" in Settings.", true);
            }
        }
    }
}
