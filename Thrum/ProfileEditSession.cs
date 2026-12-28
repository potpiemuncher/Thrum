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
using DS4Windows;

namespace DS4WinWPF
{
    /// <summary>
    /// Remembers which controller slot the profile editor is using.
    ///
    /// The editor has no copy of its own: every change is written straight into
    /// the slot the controller runs from. Anything else that loads a profile
    /// into that slot meanwhile (an Auto Profiles rule, a swipe, the tray, a
    /// special action) throws the unsaved edits away, and Save then writes the
    /// other profile's settings into the one being edited.
    ///
    /// Editing from the Profiles page uses the spare slot
    /// (<see cref="Global.TEST_PROFILE_INDEX"/>), which nothing else loads.
    /// </summary>
    internal static class ProfileEditSession
    {
        private const int NoSlot = -1;

        // One per controller, so a slow load on one pad (plugging a virtual
        // controller takes seconds) never holds up another.
        private static readonly object[] loadGates = CreateGates();
        private static volatile int slot = NoSlot;

        /// <summary>True while a live controller's profile is open in the
        /// editor.</summary>
        internal static bool IsEditingController => slot != NoSlot;

        internal static bool Holds(int device) => device != NoSlot && device == slot;

        /// <summary>Marks the slot as being edited. Does not wait.</summary>
        internal static void Begin(int device) =>
            slot = device >= 0 && device < loadGates.Length ? device : NoSlot;

        /// <summary>
        /// Waits for a load that had already started when <see cref="Begin"/>
        /// was called. Call it off the UI thread, before the editor loads the
        /// profile itself.
        /// </summary>
        internal static void WaitForRunningLoad(int device)
        {
            if (device >= 0 && device < loadGates.Length)
            {
                lock (loadGates[device]) { }
            }
        }

        internal static void End() => slot = NoSlot;

        /// <summary>
        /// Runs <paramref name="load"/> unless the editor is using the slot.
        /// </summary>
        /// <returns>False when the slot is being edited and nothing was
        /// loaded.</returns>
        internal static bool RunUnlessEditing(int device, Action load)
        {
            if (device < 0 || device >= loadGates.Length)
            {
                load();
                return true;
            }

            lock (loadGates[device])
            {
                if (Holds(device))
                {
                    return false;
                }

                load();
                return true;
            }
        }

        private static object[] CreateGates()
        {
            object[] gates = new object[ControlService.MAX_DS4_CONTROLLER_COUNT];
            for (int i = 0; i < gates.Length; i++)
            {
                gates[i] = new object();
            }

            return gates;
        }
    }
}
