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
using System.Collections.Generic;
using System.IO;
using DS4Windows;
using DS4WinWPF.DS4Control.DTOXml;

namespace DS4WinWPF.DS4Forms
{
    public enum UnsavedChangesChoice
    {
        Cancel,
        Save,
        Discard,
    }

    internal enum WindowCloseOutcome
    {
        StayOpen,
        Minimize,
        Close,
    }

    /// <summary>
    /// What happens to a profile being edited when the editor or the whole
    /// window is closed. Closing the window used to drop the editor without
    /// asking and leave the abandoned edits running on the controller, where the
    /// next quick setting saved them.
    /// </summary>
    internal static class UnsavedChangesFlow
    {
        /// <summary>
        /// Used by Cancel, Back to Profiles, the window's X and Exit in the tray.
        /// </summary>
        /// <param name="hasChanges">Whether closing now would lose anything.</param>
        /// <param name="ask">Shows the question. Only called with changes.</param>
        /// <param name="save">Saves and closes. False when saving failed.</param>
        /// <param name="discard">Reloads the saved profile and closes.</param>
        /// <returns>True when the editor has closed.</returns>
        internal static bool LeaveEditor(bool hasChanges,
            Func<UnsavedChangesChoice> ask, Func<bool> save, Action discard)
        {
            switch (hasChanges ? ask() : UnsavedChangesChoice.Discard)
            {
                case UnsavedChangesChoice.Save:
                    return save();
                case UnsavedChangesChoice.Discard:
                    discard();
                    return true;
                default:
                    return false;
            }
        }

        /// <param name="windowsSigningOut">Windows is signing out or shutting
        /// down. Nothing may ask a question or hold it up.</param>
        /// <param name="leaveEditor">Closes an open editor. False when the person
        /// chose to stay in it.</param>
        /// <param name="exitRequested">Exit in the tray, which skips the settings
        /// and questions that belong to the window's X.</param>
        /// <param name="closeMinimizes">The "Close minimizes" setting.</param>
        /// <param name="confirmClose">Asks before disconnecting controllers.</param>
        internal static WindowCloseOutcome CloseWindow(bool windowsSigningOut,
            Func<bool> leaveEditor, bool exitRequested, bool closeMinimizes,
            Func<bool> confirmClose)
        {
            if (windowsSigningOut)
            {
                return WindowCloseOutcome.Close;
            }

            if (!leaveEditor())
            {
                return WindowCloseOutcome.StayOpen;
            }

            if (exitRequested)
            {
                return WindowCloseOutcome.Close;
            }

            if (closeMinimizes)
            {
                return WindowCloseOutcome.Minimize;
            }

            return confirmClose() ? WindowCloseOutcome.Close : WindowCloseOutcome.StayOpen;
        }
    }

    /// <summary>
    /// Tells whether the profile in the editor differs from the saved one, by
    /// comparing what would be written to the file.
    /// </summary>
    internal sealed class ProfileChangeTracker
    {
        private string saved;

        /// <param name="outputType">The emulated controller chosen in the editor.
        /// It and the polling rate reach the profile only when it is saved.</param>
        internal static string Capture(BackingStore store, int device,
            OutContType outputType, int pollRateIndex)
        {
            ProfileDTO profile = new ProfileDTO { DeviceIndex = device };
            profile.MapFrom(store);
            using StringWriter writer = new StringWriter();
            ProfileDTO.SharedSerializer.Serialize(writer, profile);
            return $"{outputType}|{pollRateIndex}|{writer}";
        }

        internal void MarkSaved(string state) => saved = state;

        internal bool HasChanged(string state) => saved != null && saved != state;
    }

    /// <summary>
    /// Remembers which controllers have a quick edit that could not be written,
    /// so a slider dragged while the disk is full reports it once and not with
    /// every step.
    /// </summary>
    internal sealed class QuickSaveFailures
    {
        private readonly HashSet<int> failed = new HashSet<int>();

        /// <returns>True when this failure has not been reported yet.</returns>
        internal bool Record(int device, bool wasSaved)
        {
            if (wasSaved)
            {
                failed.Remove(device);
                return false;
            }

            return failed.Add(device);
        }

        internal void Forget(int device) => failed.Remove(device);
    }
}
