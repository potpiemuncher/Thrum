/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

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
using System.Globalization;
using System.IO;

namespace DS4Windows
{
    /// <summary>
    /// How the backend that is there now relates to the one a virtual device
    /// was created on.
    /// </summary>
    internal enum ViiperBackendMatch
    {
        /// <summary>
        /// The creating process was never identified. Treated like
        /// <see cref="Same"/>: refusing without evidence would leave our own
        /// live device attached to a healthy backend.
        /// </summary>
        Unknown,

        /// <summary>The process that created the device is still there.</summary>
        Same,

        /// <summary>That process has exited and nothing replaced it.</summary>
        Gone,

        /// <summary>Another process answers on the API port now.</summary>
        Different,
    }

    /// <summary>
    /// The virtual device does not exist any more. Trying again cannot help;
    /// it has to be created anew.
    /// </summary>
    internal class ViiperDeviceLostException : IOException
    {
        public ViiperDeviceLostException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// It does not exist because the backend that held it is not there.
    /// </summary>
    internal sealed class ViiperBackendLostException : ViiperDeviceLostException
    {
        public ViiperBackendLostException(ViiperBackendMatch match)
            : base(match == ViiperBackendMatch.Different
                ? "VIIPER was restarted."
                : "VIIPER has stopped.")
        {
        }
    }

    /// <summary>
    /// The backend process a virtual device was created on.
    ///
    /// <para>A bus and device number alone does not identify a device: every
    /// backend numbers its buses from 1, so after a backend restart the
    /// numbers one pad still holds name a different pad's new device. Reopening
    /// them took that pad's stream over, and removing them deleted its virtual
    /// controller. The numbers mean something only together with the process
    /// that handed them out.</para>
    ///
    /// <para>Process id plus start time, for the reason given on
    /// <see cref="ViiperOwnedBackend"/>: Windows reuses process ids. The start
    /// time is unreadable for a process this one may not open; the id alone is
    /// compared then.</para>
    /// </summary>
    internal sealed class ViiperBackendInstance
    {
        public ViiperBackendInstance(int processId, DateTime? startTime)
        {
            ProcessId = processId;
            StartTime = startTime;
        }

        public int ProcessId { get; }

        public DateTime? StartTime { get; }

        public bool Matches(ViiperBackendInstance other) =>
            other != null && ProcessId == other.ProcessId &&
            (StartTime == null || other.StartTime == null ||
                StartTime.Value.Ticks == other.StartTime.Value.Ticks);

        /// <summary>
        /// The process answering on the API port now, or null when there is
        /// none or it could not be established.
        /// </summary>
        public static ViiperBackendInstance ReadCurrent()
        {
            int? processId = ViiperBackendProcessLocator.FindApiListenerProcessId();
            return processId.HasValue ? Describe(processId.Value) : null;
        }

        /// <summary>Compares a recorded instance with the machine as it is now.</summary>
        public static ViiperBackendMatch CompareWithCurrent(
            ViiperBackendInstance recorded) =>
            recorded == null
                ? ViiperBackendMatch.Unknown
                : Compare(recorded, ReadCurrent(), recorded.IsAlive());

        /// <summary>
        /// The comparison itself. Pure, so every answer is testable.
        /// <paramref name="listener"/> is null both for "nothing listens" and
        /// for "the socket table could not be read"; whether the recorded
        /// process is alive settles either case.
        /// </summary>
        public static ViiperBackendMatch Compare(ViiperBackendInstance recorded,
            ViiperBackendInstance listener, bool recordedProcessAlive)
        {
            if (recorded == null)
            {
                return ViiperBackendMatch.Unknown;
            }

            if (listener != null)
            {
                return recorded.Matches(listener)
                    ? ViiperBackendMatch.Same
                    : ViiperBackendMatch.Different;
            }

            return recordedProcessAlive
                ? ViiperBackendMatch.Same
                : ViiperBackendMatch.Gone;
        }

        /// <summary>
        /// True when the numbers recorded with this match no longer belong to
        /// the device they were recorded for: do not reopen, remove or detach
        /// anything by them.
        /// </summary>
        public static bool IsStale(ViiperBackendMatch match) =>
            match == ViiperBackendMatch.Gone ||
            match == ViiperBackendMatch.Different;

        /// <summary>Whether the recorded process itself still runs.</summary>
        public bool IsAlive()
        {
            try
            {
                using Process process = Process.GetProcessById(ProcessId);
                return !process.HasExited &&
                    Matches(new ViiperBackendInstance(ProcessId,
                        ReadStartTime(process)));
            }
            catch (ArgumentException)
            {
                // No process has this id.
                return false;
            }
            catch
            {
                // It could not be opened. Not proof of an exit.
                return true;
            }
        }

        public static ViiperBackendInstance Describe(int processId)
        {
            DateTime? startTime = null;
            try
            {
                using Process process = Process.GetProcessById(processId);
                startTime = ReadStartTime(process);
            }
            catch
            {
            }

            return new ViiperBackendInstance(processId, startTime);
        }

        public override string ToString() => string.Format(
            CultureInfo.InvariantCulture, "process {0}", ProcessId);

        private static DateTime? ReadStartTime(Process process)
        {
            try
            {
                return process.StartTime;
            }
            catch
            {
                return null;
            }
        }
    }
}
