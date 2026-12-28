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

namespace DS4WinWPF
{
    /// <summary>
    /// How long each part of the shutdown may take. Closing the app can wait
    /// for a slow virtual pad. Signing out cannot: Windows ends a process that
    /// has not answered within about five seconds, wherever it happens to be.
    /// </summary>
    internal sealed class ShutdownBudget
    {
        /// <summary>
        /// The time Windows gives a process to answer a sign-out, restart or
        /// shutdown before it may end it (the HungAppTimeout default).
        /// </summary>
        internal static readonly TimeSpan WindowsSessionEndLimit =
            TimeSpan.FromSeconds(5);

        internal static readonly ShutdownBudget AppExit = new ShutdownBudget(
            serviceStop: TimeSpan.FromSeconds(8),
            singleInstanceThread: TimeSpan.FromSeconds(2),
            stopsBackend: true);

        // Windows ends the backend itself at sign-out, so waiting for it here
        // only uses up time.
        internal static readonly ShutdownBudget SessionEnd = new ShutdownBudget(
            serviceStop: TimeSpan.FromSeconds(3),
            singleInstanceThread: TimeSpan.FromMilliseconds(250),
            stopsBackend: false);

        private ShutdownBudget(TimeSpan serviceStop,
            TimeSpan singleInstanceThread, bool stopsBackend)
        {
            ServiceStop = serviceStop;
            SingleInstanceThread = singleInstanceThread;
            StopsBackend = stopsBackend;
        }

        /// <summary>Longest wait for controllers and virtual pads to be
        /// released.</summary>
        internal TimeSpan ServiceStop { get; }

        /// <summary>Longest wait for the thread that owns the single-instance
        /// event.</summary>
        internal TimeSpan SingleInstanceThread { get; }

        internal bool StopsBackend { get; }

        internal TimeSpan LongestWait => ServiceStop + SingleInstanceThread;
    }
}
