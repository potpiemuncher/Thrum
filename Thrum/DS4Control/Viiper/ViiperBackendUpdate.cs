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
using System.Diagnostics;

namespace DS4Windows
{
    /// <summary>
    /// Brings the installed VIIPER backend to the build this version pins.
    ///
    /// <para>A new version of the app used to change only the pin. The backend
    /// lives in the user's folder, outside the program folder, so an earlier
    /// one stayed until somebody ran Install / Repair, and nothing said so.
    /// Now the installer updates it after replacing the program files
    /// (<see cref="RunForInstaller"/>), and the main window offers the same to
    /// everybody else (<c>ViiperBackendUpdateNoticeViewModel</c>).</para>
    ///
    /// <para>Both run the setup script with <c>-BackendOnly</c>, which touches
    /// neither the driver nor anything that needs administrator rights.</para>
    /// </summary>
    internal static class ViiperBackendUpdate
    {
        /// <param name="unattended">
        /// Nobody was asked, so a backend that may be serving virtual
        /// controllers is not replaced.
        /// </param>
        internal static ViiperInstallerDecision<ViiperBackendUpdateAction> Inspect(
            string viiperPath, bool unattended) =>
            ViiperInstallerPolicy.DecideBackendUpdate(
                ViiperInstallerPolicyCommand.Observe(viiperPath,
                    requireAuthenticode: false),
                ViiperInstallerPins.ViiperBackend,
                ViiperInstallerPins.EarlierViiperBackends,
                ViiperInstallerPins.UsbipWin2,
                () => ViiperSetupManager.DriverReadiness,
                unattended
                    ? () => MayServeControllers(IsBackendRunning(),
                        () => new ViiperApiBackendCensusSource().TakeCensus())
                    : null);

        /// <summary>
        /// The <c>-viiperbackendupdate</c> switch. Zero when the backend is up
        /// to date afterwards or there was nothing to do.
        /// </summary>
        internal static int RunForInstaller() => RunForInstaller(
            () => Inspect(ViiperSetupManager.GetViiperExePath(), unattended: true),
            ViiperSetupManager.RunUnattendedBackendUpdate);

        /// <summary>
        /// Never throws: a backend that could not be updated must not make the
        /// installation of the app fail. The main window offers it again.
        /// </summary>
        internal static int RunForInstaller(
            Func<ViiperInstallerDecision<ViiperBackendUpdateAction>> inspect,
            Func<int> runSetup)
        {
            try
            {
                switch (inspect().Action)
                {
                    case ViiperBackendUpdateAction.NotInstalled:
                    case ViiperBackendUpdateAction.Current:
                        return ViiperInstallerPolicy.ScriptExitSuccess;
                    case ViiperBackendUpdateAction.Update:
                        return runSetup();
                    default:
                        return ViiperInstallerPolicy.ScriptExitBackendNotUpdated;
                }
            }
            catch (Exception)
            {
                return ViiperInstallerPolicy.ScriptExitFailed;
            }
        }

        /// <summary>
        /// A running backend that does not say what it holds counts as in use.
        /// </summary>
        internal static bool MayServeControllers(bool running,
            Func<ViiperBackendCensus> takeCensus)
        {
            if (!running)
            {
                return false;
            }

            ViiperBackendCensus census = takeCensus();
            return census?.Succeeded != true || census.Devices.Count > 0;
        }

        private static bool IsBackendRunning()
        {
            Process[] processes = Process.GetProcessesByName("viiper");
            foreach (Process process in processes)
            {
                process.Dispose();
            }

            return processes.Length > 0;
        }
    }
}
