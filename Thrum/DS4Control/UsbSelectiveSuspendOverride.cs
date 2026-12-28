using System;
using System.Collections.Generic;

namespace DS4Windows
{
    /// <summary>The power plan calls the override needs. Each returns a
    /// Windows error code, 0 for success.</summary>
    internal interface IUsbSelectiveSuspendPlan
    {
        uint GetActiveScheme(out Guid scheme);
        uint Read(Guid scheme, bool onBattery, out uint value);
        uint Write(Guid scheme, bool onBattery, uint value);
        uint Activate(Guid scheme);
    }

    /// <summary>
    /// Turns USB selective suspend off in the active power plan and puts the
    /// user's values back. It changes a Windows setting that affects every USB
    /// device, so each replaced value is remembered before it is written, a
    /// half-finished change is undone, and nothing is written for a start that
    /// was already cancelled.
    /// </summary>
    internal sealed class UsbSelectiveSuspendOverride
    {
        private const uint Disabled = 0;
        private const uint ErrorSuccess = 0;

        private readonly IUsbSelectiveSuspendPlan plan;
        // Held for a whole Apply or Restore, so a stop cannot run between the
        // start of a change and its record.
        private readonly object gate = new object();
        private readonly Dictionary<Guid, (uint Ac, uint Dc)> originals =
            new Dictionary<Guid, (uint Ac, uint Dc)>();

        internal UsbSelectiveSuspendOverride(IUsbSelectiveSuspendPlan plan)
        {
            this.plan = plan;
        }

        /// <param name="stillWanted">Asked before anything is written; false
        /// when the start this belongs to was cancelled.</param>
        /// <param name="changed">True when a value was replaced.</param>
        /// <param name="failure">Null on success.</param>
        internal bool Apply(Func<bool> stillWanted, out bool changed,
            out string failure)
        {
            changed = false;
            failure = null;
            lock (gate)
            {
                if (stillWanted != null && !stillWanted())
                {
                    return false;
                }

                uint result = plan.GetActiveScheme(out Guid scheme);
                if (result != ErrorSuccess)
                {
                    failure = $"PowerGetActiveScheme returned {result}";
                    return false;
                }

                result = plan.Read(scheme, onBattery: false, out uint acValue);
                if (result != ErrorSuccess)
                {
                    failure = $"PowerReadACValueIndex returned {result}";
                    return false;
                }

                result = plan.Read(scheme, onBattery: true, out uint dcValue);
                if (result != ErrorSuccess)
                {
                    failure = $"PowerReadDCValueIndex returned {result}";
                    return false;
                }

                if (!ShouldApply(acValue, dcValue))
                {
                    return true;
                }

                // Recorded before the first write: with the plugged-in value
                // written and the battery value refused, nothing used to be
                // recorded and the first one stayed off for good.
                bool recorded = originals.TryAdd(scheme, (acValue, dcValue));

                result = plan.Write(scheme, onBattery: false, Disabled);
                if (result != ErrorSuccess)
                {
                    if (recorded)
                    {
                        originals.Remove(scheme);
                    }

                    failure = $"PowerWriteACValueIndex returned {result}";
                    return false;
                }

                result = plan.Write(scheme, onBattery: true, Disabled);
                if (result != ErrorSuccess)
                {
                    // Undo the first write. If that fails too, keep the record
                    // so the next restore tries again.
                    if (plan.Write(scheme, onBattery: false, acValue) ==
                            ErrorSuccess && recorded)
                    {
                        originals.Remove(scheme);
                    }

                    failure = $"PowerWriteDCValueIndex returned {result}";
                    return false;
                }

                changed = true;
                result = plan.Activate(scheme);
                if (result != ErrorSuccess)
                {
                    failure = $"PowerSetActiveScheme returned {result}";
                    return false;
                }

                return true;
            }
        }

        /// <summary>
        /// Puts the replaced values back. <paramref name="idle"/> is asked
        /// inside the lock, so audio that is just starting keeps its setting.
        /// Returns the first error, or 0.
        /// </summary>
        internal uint Restore(Func<bool> idle, out bool restored)
        {
            restored = false;
            lock (gate)
            {
                if (originals.Count == 0 || (idle != null && !idle()))
                {
                    return ErrorSuccess;
                }

                var entries =
                    new List<KeyValuePair<Guid, (uint Ac, uint Dc)>>(originals);
                originals.Clear();
                restored = true;

                Guid active = Guid.Empty;
                if (plan.GetActiveScheme(out Guid current) == ErrorSuccess)
                {
                    active = current;
                }

                uint firstError = ErrorSuccess;
                foreach (KeyValuePair<Guid, (uint Ac, uint Dc)> entry in entries)
                {
                    uint acResult = plan.Write(entry.Key, onBattery: false,
                        entry.Value.Ac);
                    uint dcResult = plan.Write(entry.Key, onBattery: true,
                        entry.Value.Dc);
                    if (entry.Key == active)
                    {
                        plan.Activate(entry.Key);
                    }

                    if (firstError == ErrorSuccess)
                    {
                        firstError = acResult != ErrorSuccess
                            ? acResult : dcResult;
                    }
                }

                return firstError;
            }
        }

        internal static bool ShouldApply(uint acValue, uint dcValue)
        {
            return acValue != Disabled || dcValue != Disabled;
        }
    }
}
