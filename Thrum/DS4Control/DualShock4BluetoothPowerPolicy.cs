using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Keeps the USB-hosted Bluetooth radio out of selective suspend while a
    /// physical DualShock 4 audio lane is being armed. The DS4 speaker has a
    /// very small decoder FIFO; a radio resume pause is audible even when the
    /// application submitted every SBC frame on time.
    /// </summary>
    internal static class DualShock4BluetoothPowerPolicy
    {
        private static readonly Guid UsbSettingsSubgroup =
            new Guid("2a737441-1930-4402-8d77-b2bebba308a3");
        private static readonly Guid UsbSelectiveSuspendSetting =
            new Guid("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
        private const uint ErrorSuccess = 0;
        private static int changedLogWritten;
        private static int failureLogWritten;

        // Remembers the values this app replaced, per power plan, so they can
        // be put back. The setting used to stay disabled for good, on battery
        // too, for every USB device.
        private static readonly UsbSelectiveSuspendOverride suspendOverride =
            new UsbSelectiveSuspendOverride(new WindowsPowerPlan());

        /// <param name="stillWanted">Asked before anything is written; false
        /// when the start this belongs to was cancelled.</param>
        internal static bool EnsureDisabledForActivePowerScheme(
            Func<bool> stillWanted = null)
        {
            try
            {
                bool applied = suspendOverride.Apply(stillWanted,
                    out bool changed, out string failure);
                if (failure != null)
                {
                    LogFailure(failure);
                }
                else if (changed &&
                    Interlocked.Exchange(ref changedLogWritten, 1) == 0)
                {
                    AppLogger.LogToGui(
                        "Turned off USB selective suspend in the active power plan while DualShock 4 Bluetooth audio plays. It is turned back on when the audio stops.",
                        false);
                }

                return applied;
            }
            catch (Exception ex)
            {
                LogFailure(ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Puts back the selective-suspend values this app replaced. Called
        /// when no DualShock 4 audio lane is running any more and when the
        /// service stops. A crash leaves the setting off, as before.
        /// </summary>
        internal static void RestoreIfChanged(Func<bool> idle = null)
        {
            try
            {
                uint error = suspendOverride.Restore(idle, out bool restored);
                if (restored)
                {
                    Interlocked.Exchange(ref changedLogWritten, 0);
                }

                if (error != ErrorSuccess)
                {
                    AppLogger.LogToGui(
                        $"Could not turn USB selective suspend back on in the power plan (error {error}). It can be turned on again in Power Options > USB settings.",
                        true);
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogToGui(
                    $"Could not turn USB selective suspend back on in the power plan ({ex.Message}). It can be turned on again in Power Options > USB settings.",
                    true);
            }
        }

        internal static bool ShouldApply(uint acValue, uint dcValue) =>
            UsbSelectiveSuspendOverride.ShouldApply(acValue, dcValue);

        private sealed class WindowsPowerPlan : IUsbSelectiveSuspendPlan
        {
            public uint GetActiveScheme(out Guid scheme)
            {
                scheme = Guid.Empty;
                IntPtr pointer = IntPtr.Zero;
                try
                {
                    uint result = PowerGetActiveScheme(IntPtr.Zero, out pointer);
                    if (result == ErrorSuccess && pointer != IntPtr.Zero)
                    {
                        scheme = Marshal.PtrToStructure<Guid>(pointer);
                        return ErrorSuccess;
                    }

                    return result != ErrorSuccess ? result : 1u;
                }
                finally
                {
                    if (pointer != IntPtr.Zero)
                    {
                        LocalFree(pointer);
                    }
                }
            }

            public uint Read(Guid scheme, bool onBattery, out uint value)
            {
                Guid subgroup = UsbSettingsSubgroup;
                Guid setting = UsbSelectiveSuspendSetting;
                return onBattery
                    ? PowerReadDCValueIndex(IntPtr.Zero, ref scheme,
                        ref subgroup, ref setting, out value)
                    : PowerReadACValueIndex(IntPtr.Zero, ref scheme,
                        ref subgroup, ref setting, out value);
            }

            public uint Write(Guid scheme, bool onBattery, uint value)
            {
                Guid subgroup = UsbSettingsSubgroup;
                Guid setting = UsbSelectiveSuspendSetting;
                return onBattery
                    ? PowerWriteDCValueIndex(IntPtr.Zero, ref scheme,
                        ref subgroup, ref setting, value)
                    : PowerWriteACValueIndex(IntPtr.Zero, ref scheme,
                        ref subgroup, ref setting, value);
            }

            public uint Activate(Guid scheme) =>
                PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        }

        private static void LogFailure(string reason)
        {
            if (Interlocked.Exchange(ref failureLogWritten, 1) == 0)
            {
                AppLogger.LogToGui(
                    $"Could not disable USB selective suspend for DualShock 4 Bluetooth audio ({reason}). Audio will continue, but the Bluetooth radio may introduce brief gaps.",
                    true);
            }
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey,
            out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey,
            ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid,
            out uint valueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey,
            ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid,
            out uint valueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey,
            ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid,
            uint valueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey,
            ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid settingGuid,
            uint valueIndex);

        [DllImport("powrprof.dll")]
        private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey,
            ref Guid schemeGuid);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
