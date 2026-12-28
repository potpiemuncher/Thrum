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

using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace DS4WinWPF
{
    internal static class SingleInstance
    {
        /// <summary>
        /// Makes this copy of the app the only one. Two copies started together
        /// both passed the check for an open event, and the second then opened
        /// the first one's event as if it had created it, so both ran.
        /// </summary>
        /// <returns>False when another copy was first. It has been signalled, and
        /// <paramref name="comEvent"/> is null.</returns>
        internal static bool TryClaim(string eventName, out EventWaitHandle comEvent)
        {
            EventWaitHandleSecurity security = new EventWaitHandleSecurity();
            EventWaitHandleRights appRights = EventWaitHandleRights.Synchronize |
                EventWaitHandleRights.Modify |
                EventWaitHandleRights.ReadPermissions;

            SecurityIdentifier authenticatedUsersSid = new SecurityIdentifier(
                WellKnownSidType.AuthenticatedUserSid, null);
            security.AddAccessRule(new EventWaitHandleAccessRule(authenticatedUsersSid,
                appRights, AccessControlType.Allow));

            SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User;
            if (currentUserSid != null)
            {
                security.AddAccessRule(new EventWaitHandleAccessRule(currentUserSid,
                    EventWaitHandleRights.FullControl, AccessControlType.Allow));
            }

            comEvent = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset,
                eventName, out bool createdNew, security);
            if (createdNew)
            {
                return true;
            }

            comEvent.Set();  // signal the other instance.
            comEvent.Close();
            comEvent = null;
            return false;
        }
    }
}
