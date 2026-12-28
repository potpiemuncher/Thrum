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
using System.Threading;
using DS4WinWPF.DS4Control;

namespace DS4Windows
{
    /// <summary>
    /// Brings virtual controllers back after the backend was lost. When and
    /// what is decided in <see cref="VirtualOutputRecovery"/> and
    /// <see cref="OutputRecoveryPlanner"/>; this only looks and acts.
    /// </summary>
    public partial class ControlService
    {
        private static readonly TimeSpan InputThreadPatience =
            TimeSpan.FromSeconds(5);

        private VirtualOutputRecovery outputRecovery;
        private OutputRecoveryPlanner outputRecoveryPlanner =
            new OutputRecoveryPlanner();

        private void CreateOutputRecovery()
        {
            outputRecovery = new VirtualOutputRecovery(GetOutputRecoveryReadiness,
                RestoreLostOutputs, SayOutputsStayLost);
        }

        private void VirtualOutput_Failed(ViiperOutDevice device)
        {
            StartupDiag($"Virtual output failed type={device.OutputType} sidecar={device.IsAudioOnlySidecar}");
            outputRecovery.Request();
        }

        /// <summary>
        /// Called when Stop begins. Afterwards no recovery creates anything
        /// that Stop would then miss.
        /// </summary>
        private void StopOutputRecovery()
        {
            // At sign-out Windows gives the whole shutdown only seconds.
            TimeSpan patience = TimeSpan.FromSeconds(
                ViiperOutDevice.ShutdownInProgress ? 1 : 5);
            if (!outputRecovery.StopAndWait(patience))
            {
                StartupDiag("Virtual output recovery still running while the service stops");
            }

            outputRecoveryPlanner = new OutputRecoveryPlanner();
        }

        private VirtualOutputRecovery.Readiness GetOutputRecoveryReadiness()
        {
            if (ServiceStopping || suspending || ViiperOutDevice.ShutdownInProgress)
            {
                return VirtualOutputRecovery.Readiness.Stop;
            }

            if (!running)
            {
                return inServiceTask ? VirtualOutputRecovery.Readiness.Wait
                    : VirtualOutputRecovery.Readiness.Stop;
            }

            // Setup stops the backend to replace it. Starting the old one
            // again in the middle would lock the file it wants to write.
            return ViiperSetupManager.IsSetupRunning
                ? VirtualOutputRecovery.Readiness.Wait
                : VirtualOutputRecovery.Readiness.Ready;
        }

        private VirtualOutputRecovery.Result RestoreLostOutputs(
            CancellationToken token)
        {
            OutputRecoveryPlanner planner = outputRecoveryPlanner;
            try
            {
                OutputRecoveryPlan plan = PlanOutputRecovery(planner);
                if (plan.IsEmpty)
                {
                    return VirtualOutputRecovery.Result.NothingLost;
                }

                StartupDiag($"Virtual output recovery: companions={plan.DropCompanion.Count} unplug={plan.Unplug.Count} rebuild={plan.Rebuild.Count} plug={plan.Plug.Count} refresh={plan.Refresh.Count}");
                if (!EnsureBackendAnswers(token))
                {
                    return VirtualOutputRecovery.Result.Failed;
                }

                foreach (int index in plan.DropCompanion)
                {
                    DeactivateGameBarCompatibilityOutput(index);
                }

                // Everything dead goes before anything new comes, so that a
                // reserved slot is free again when its device is rebuilt.
                foreach (int index in plan.Unplug)
                {
                    RunOnInputThread(index, token, device =>
                    {
                        if (outputDevices[index]?.IsLost == true)
                        {
                            UnplugOutDev(index, device, immediate: true, force: true);
                        }
                    });
                }

                foreach (var slot in plan.Rebuild)
                {
                    if (GetOutputRecoveryReadiness() !=
                        VirtualOutputRecovery.Readiness.Ready)
                    {
                        return VirtualOutputRecovery.Result.Failed;
                    }

                    OutSlotDevice slotDevice = outputslotMan.OutputSlots[slot.Key];
                    if (slotDevice.OutputDevice == null ||
                        slotDevice.OutputDevice.IsLost)
                    {
                        ReplaceLostSlotDevice(slotDevice, slot.Value);
                    }
                }

                foreach (int index in plan.Plug)
                {
                    RunOnInputThread(index, token, device =>
                    {
                        if (outputDevices[index] == null && Global.useDInputOnly[index])
                        {
                            PluginOutDev(index, device);
                            ShareOutputWithJoinedController(index);
                        }
                    });
                }

                foreach (int index in plan.Refresh)
                {
                    RunOnInputThread(index, token, device =>
                        CheckProfileOptions(index, device, true));
                }

                if (!PlanOutputRecovery(planner).IsEmpty)
                {
                    return VirtualOutputRecovery.Result.Failed;
                }

                LogDebug("Virtual controllers are working again.");
                return VirtualOutputRecovery.Result.Restored;
            }
            catch (Exception ex)
            {
                LogDebug($"Could not bring the virtual controllers back: {ex.Message}", true);
                StartupDiag($"Virtual output recovery exception: {ex}");
                return VirtualOutputRecovery.Result.Failed;
            }
        }

        private void SayOutputsStayLost()
        {
            const string message = "The virtual controllers stopped working and could not be started again. " +
                "Press Stop, then Start. If that does not help, use \"Install / Repair VIIPER\" " +
                "in Settings.";
            LogDebug(message, true);
            AppLogger.LogToTray(message, true);
        }

        private static bool EnsureBackendAnswers(CancellationToken token)
        {
            if (ViiperSetupManager.GetStatus(tryStartServer: true).Ready)
            {
                return true;
            }

            // It may have been started just now and need another moment.
            return !token.IsCancellationRequested &&
                ViiperSetupManager.WaitForRecentlyStartedServer(
                    TimeSpan.FromSeconds(3)) &&
                ViiperSetupManager.GetStatus().Ready;
        }

        private OutputRecoveryPlan PlanOutputRecovery(OutputRecoveryPlanner planner)
        {
            var pads = new PadOutputState[CURRENT_DS4_CONTROLLER_LIMIT];
            for (int i = 0; i < pads.Length; i++)
            {
                DS4Device device = DS4Controllers[i];
                pads[i] = new PadOutputState
                {
                    Ready = device != null && device.PrimaryDevice &&
                        device.isSynced() && !device.IsRemoving && !device.IsRemoved,
                    WantsOutput = !Global.getDInputOnly(i),
                    Output = GetOutputHealth(outputDevices[i]),
                    Sidecar = GetOutputHealth(GetPlayStationFeatureOutput(i)),
                    Companion = GetOutputHealth(
                        Volatile.Read(ref gameBarCompatibilityOutputDevices[i])),
                };
            }

            OutSlotDevice[] slotDevices = outputslotMan.OutputSlots;
            var slots = new SlotOutputState[slotDevices.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                OutSlotDevice slot = slotDevices[i];
                OutputDevice output = slot.OutputDevice;
                slots[i] = new SlotOutputState
                {
                    Output = GetOutputHealth(output),
                    Type = slot.CurrentType,
                    PermanentType = slot.CurrentReserveStatus ==
                        OutSlotDevice.ReserveStatus.Permanent
                            ? slot.PermanentType : OutContType.None,
                    InUse = output != null &&
                        (Array.IndexOf(outputDevices, output) >= 0 ||
                        Array.IndexOf(gameBarCompatibilityOutputDevices, output) >= 0),
                };
            }

            return planner.Plan(pads, slots);
        }

        private static OutputHealth GetOutputHealth(OutputDevice device) =>
            device == null ? OutputHealth.None :
            device.IsLost ? OutputHealth.Lost : OutputHealth.Live;

        /// <summary>
        /// Plugging and unplugging for a controller happens on its input
        /// thread, as it does for a profile change, so the two cannot cross.
        /// </summary>
        private void RunOnInputThread(int index, CancellationToken token,
            Action<DS4Device> action)
        {
            DS4Device device = DS4Controllers[index];
            if (device == null)
            {
                return;
            }

            VirtualOutputRecovery.RunQueued(device.queueEvent, () =>
            {
                // Checked here because Stop waits for the input threads.
                if (GetOutputRecoveryReadiness() ==
                        VirtualOutputRecovery.Readiness.Ready &&
                    ReferenceEquals(DS4Controllers[index], device) &&
                    !device.IsRemoving)
                {
                    action(device);
                }
            }, InputThreadPatience, token);
        }

        /// <summary>
        /// The second half of a joined pair sends to the device of the first.
        /// </summary>
        private void ShareOutputWithJoinedController(int index)
        {
            for (int i = 0; i < CURRENT_DS4_CONTROLLER_LIMIT; i++)
            {
                DS4Device other = DS4Controllers[i];
                if (i != index && other != null && !other.PrimaryDevice &&
                    other.JointDeviceSlotNumber == index)
                {
                    outputDevices[i] = outputDevices[index];
                    Global.activeOutDevType[i] = Global.activeOutDevType[index];
                }
            }
        }
    }
}
