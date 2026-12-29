/*
DS4Windows
Copyright (C) 2026  DS4Windows contributors

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using System.Collections.Generic;
using System.Threading;

namespace DS4Windows
{
    /// <summary>Where a Sony HID sits relative to usbip-win2's host controller.</summary>
    internal enum UsbipAncestryKind
    {
        /// <summary>
        /// The PnP walk did not complete: the tree was not ready, the interface
        /// vanished mid-query, or the lookup failed. Proves nothing either way.
        /// </summary>
        Unknown,

        /// <summary>
        /// The walk reached the root without passing usbip-win2: a physical USB
        /// or Bluetooth device. Never one of our outputs.
        /// </summary>
        NotUsbip,

        /// <summary>
        /// Under usbip-win2. <see cref="UsbipAncestry.Port"/> stays -1 until
        /// PnP publishes the hub location, which can lag the HID itself.
        /// </summary>
        Usbip,
    }

    internal readonly struct UsbipAncestry
    {
        private UsbipAncestry(UsbipAncestryKind kind, int port)
        {
            Kind = kind;
            Port = port;
        }

        public UsbipAncestryKind Kind { get; }

        public int Port { get; }

        public static UsbipAncestry Unknown =>
            new UsbipAncestry(UsbipAncestryKind.Unknown, -1);

        public static UsbipAncestry NotUsbip =>
            new UsbipAncestry(UsbipAncestryKind.NotUsbip, -1);

        public static UsbipAncestry Usbip(int port) =>
            new UsbipAncestry(UsbipAncestryKind.Usbip, port < 0 ? -1 : port);

        /// <summary>
        /// Maps <c>Global.TryResolveUsbIpWin2Device</c>'s answer. Only a
        /// completed walk can say "not usbip"; a failed one stays unknown.
        /// </summary>
        public static UsbipAncestry FromProbe(bool resolved,
            bool usbIpWin2AncestorFound, int port)
        {
            if (!resolved)
            {
                return Unknown;
            }

            return usbIpWin2AncestorFound ? Usbip(port) : NotUsbip;
        }

        /// <summary>Affirmatively attached to exactly this usbip port.</summary>
        public bool IsOnPort(int port) =>
            Kind == UsbipAncestryKind.Usbip && port >= 0 && Port == port;
    }

    internal enum OwnVirtualSonyRegistrationOutcome
    {
        /// <summary>At least one HID was proven to be this output's.</summary>
        Claimed,

        /// <summary>
        /// The output was removed, or its port changed or went inactive,
        /// before (or while) its HID was identified.
        /// </summary>
        OwnershipEnded,

        /// <summary>
        /// The output never reported an active usbip port, so no HID could be
        /// proven to be its own. Nothing was registered or exempted.
        /// </summary>
        NoOwnedPort,

        /// <summary>The bounded retries ran out without a proof.</summary>
        TimedOut,
    }

    /// <summary>
    /// Sony HID paths proven to be this process's VIIPER outputs. A path enters
    /// only with affirmative usbip-win2 ancestry on the creating output's own
    /// active port, so a physical controller can never be recorded here, no
    /// matter how enumeration snapshots happened to line up.
    ///
    /// <para>Entries outlive their output until a successful enumeration no
    /// longer lists the HID. Until then, a virtual pad that is still tearing
    /// down keeps being refused as input, even if its ancestry query is
    /// momentarily unreadable. Ownership is per registration, not per port
    /// number, so a reused port does not keep a dead entry alive.</para>
    /// </summary>
    internal sealed class OwnVirtualSonyRegistry
    {
        private readonly object sync = new object();
        private readonly Dictionary<string, Entry> entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private sealed class Entry
        {
            public Entry(int port, OwnVirtualSonyRegistration owner)
            {
                Port = port;
                Owner = owner;
            }

            public int Port { get; }

            public OwnVirtualSonyRegistration Owner { get; }
        }

        /// <summary>
        /// Serialises commits and the final exemption checks with
        /// <see cref="OwnVirtualSonyRegistration.Cancel"/>. Once Cancel
        /// returns, that registration can commit nothing more, and every later
        /// ownership check fails. Only lock-free probes and the port manager's
        /// leaf lock are taken while this is held. No PnP walk or callback runs
        /// under it.
        /// </summary>
        internal object Sync => sync;

        public int Count
        {
            get
            {
                lock (sync)
                {
                    return entries.Count;
                }
            }
        }

        public bool Contains(string devicePath)
        {
            if (string.IsNullOrEmpty(devicePath))
            {
                return false;
            }

            lock (sync)
            {
                return entries.ContainsKey(devicePath);
            }
        }

        public bool TryGetPort(string devicePath, out int port)
        {
            port = -1;
            if (string.IsNullOrEmpty(devicePath))
            {
                return false;
            }

            lock (sync)
            {
                if (!entries.TryGetValue(devicePath, out Entry entry))
                {
                    return false;
                }

                port = entry.Port;
                return true;
            }
        }

        internal bool IsOwnedBy(string devicePath,
            OwnVirtualSonyRegistration owner)
        {
            lock (sync)
            {
                return entries.TryGetValue(devicePath, out Entry entry) &&
                    ReferenceEquals(entry.Owner, owner);
            }
        }

        /// <summary>
        /// Records <paramref name="paths"/> for <paramref name="owner"/> only if
        /// it still owns its port at this instant. Returns what was recorded.
        /// </summary>
        internal IReadOnlyList<string> Commit(OwnVirtualSonyRegistration owner,
            IReadOnlyCollection<string> paths, int port)
        {
            List<string> committed = new List<string>();
            lock (sync)
            {
                if (owner == null || port < 0 || !owner.IsStillOwned())
                {
                    return committed;
                }

                foreach (string path in paths)
                {
                    entries[path] = new Entry(port, owner);
                    committed.Add(path);
                }
            }

            return committed;
        }

        /// <summary>
        /// The gate in front of HidHide: true only for a recorded path whose
        /// registration still owns its active port and whose ancestry, asked
        /// again now, still places it on that port. Any unknown is a refusal.
        /// The probe is slow, so ownership is asked again under the lock that
        /// <see cref="OwnVirtualSonyRegistration.Cancel"/> takes: a Cancel that
        /// returned before that final check makes this false.
        /// </summary>
        public bool ConfirmOwnedForExemption(string devicePath,
            Func<string, UsbipAncestry> resolveAncestry,
            Func<int, bool> isActivePort)
        {
            if (string.IsNullOrEmpty(devicePath) || resolveAncestry == null ||
                isActivePort == null)
            {
                return false;
            }

            Entry entry;
            lock (sync)
            {
                if (!entries.TryGetValue(devicePath, out entry))
                {
                    return false;
                }
            }

            try
            {
                if (!entry.Owner.IsStillOwned() ||
                    !isActivePort(entry.Port) ||
                    !resolveAncestry(devicePath).IsOnPort(entry.Port))
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            return IsStillHeld(devicePath, entry, isActivePort);
        }

        /// <summary>
        /// The cheap last check before HidHide is written, after
        /// <see cref="ConfirmOwnedForExemption"/> already proved the ancestry:
        /// the path is still recorded and its registration still owns its
        /// active port. No PnP query.
        /// </summary>
        public bool IsStillOwnedForExemption(string devicePath,
            Func<int, bool> isActivePort)
        {
            if (string.IsNullOrEmpty(devicePath) || isActivePort == null)
            {
                return false;
            }

            Entry entry;
            lock (sync)
            {
                if (!entries.TryGetValue(devicePath, out entry))
                {
                    return false;
                }
            }

            return IsStillHeld(devicePath, entry, isActivePort);
        }

        // Same entry (not handed to another registration), and its owner
        // still holds the port. Under the lock Cancel takes.
        private bool IsStillHeld(string devicePath, Entry entry,
            Func<int, bool> isActivePort)
        {
            lock (sync)
            {
                try
                {
                    return entries.TryGetValue(devicePath, out Entry current) &&
                        ReferenceEquals(current, entry) &&
                        entry.Owner.IsStillOwned() &&
                        isActivePort(entry.Port);
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Drops entries whose HID a successful enumeration no longer lists and
        /// whose registration no longer holds the recorded port. A registration
        /// stops holding its port when it is cancelled, its output reports
        /// another port or none, or the port goes inactive. The owner is checked,
        /// not just the port number, because a cancelled output's number can be
        /// reused by a new output. A HID that is still enumerated stays, because
        /// it may still be tearing down. A failed enumeration (null) drops
        /// nothing: "could not look" is not "gone". If the probe throws, the
        /// entry stays.
        /// </summary>
        public int PruneEnded(IReadOnlyCollection<string> enumeratedPaths,
            Func<int, bool> isActivePort)
        {
            if (enumeratedPaths == null || isActivePort == null)
            {
                return 0;
            }

            HashSet<string> present = new HashSet<string>(enumeratedPaths,
                StringComparer.OrdinalIgnoreCase);
            lock (sync)
            {
                List<string> ended = new List<string>();
                foreach (KeyValuePair<string, Entry> pair in entries)
                {
                    if (present.Contains(pair.Key))
                    {
                        continue;
                    }

                    bool held;
                    try
                    {
                        held = pair.Value.Owner.HoldsPort(pair.Value.Port,
                            isActivePort);
                    }
                    catch
                    {
                        held = true;
                    }

                    if (!held)
                    {
                        ended.Add(pair.Key);
                    }
                }

                foreach (string path in ended)
                {
                    entries.Remove(path);
                }

                return ended.Count;
            }
        }
    }

    /// <summary>
    /// Identifies the HID of one VIIPER Sony output after Connect() returns.
    /// Windows binds usbccgp, HID and UAC for several seconds afterwards, and
    /// physical controllers may vanish and reappear at the same time, so a
    /// before/after difference proves nothing. Instead each pass asks every
    /// Sony HID where it is attached and claims only those affirmatively on
    /// this output's own usbip port, while this output still owns that port.
    ///
    /// <para>Physical arrivals are skipped and never end the search; unknown
    /// ancestry is retried, never guessed; retries are bounded. Production
    /// passes the real PnP probes; tests pass deterministic ones.</para>
    /// </summary>
    internal sealed class OwnVirtualSonyRegistration
    {
        // 300 x 50 ms matches the 15 s pending window that refuses Sony
        // arrivals while a registration is still running.
        internal const int MaxAttempts = 300;
        internal const int RetryDelayMilliseconds = 50;
        // After the first claim, keep looking briefly for further HID
        // interfaces of the same output, but only while something is still
        // unresolved.
        internal const int SettleAttemptsAfterClaim = 10;

        private readonly OwnVirtualSonyRegistry registry;
        private readonly Func<int> currentOwnedPort;
        private readonly Func<IReadOnlyCollection<string>> enumerateSonyPaths;
        private readonly Func<string, UsbipAncestry> resolveAncestry;
        private readonly Func<int, bool> isActivePort;
        private readonly Action<int> delay;
        private readonly List<string> claimedPaths = new List<string>();
        private volatile bool cancelled;
        private int expectedPort = -1;
        private int started;

        internal OwnVirtualSonyRegistration(OwnVirtualSonyRegistry registry,
            Func<int> currentOwnedPort,
            Func<IReadOnlyCollection<string>> enumerateSonyPaths,
            Func<string, UsbipAncestry> resolveAncestry,
            Func<int, bool> isActivePort,
            Action<int> delay)
        {
            this.registry = registry ??
                throw new ArgumentNullException(nameof(registry));
            this.currentOwnedPort = currentOwnedPort ??
                throw new ArgumentNullException(nameof(currentOwnedPort));
            this.enumerateSonyPaths = enumerateSonyPaths ??
                throw new ArgumentNullException(nameof(enumerateSonyPaths));
            this.resolveAncestry = resolveAncestry ??
                throw new ArgumentNullException(nameof(resolveAncestry));
            this.isActivePort = isActivePort ??
                throw new ArgumentNullException(nameof(isActivePort));
            this.delay = delay ?? (_ => { });
        }

        /// <summary>The usbip port this output reported when the search began.</summary>
        internal int ExpectedPort => Volatile.Read(ref expectedPort);

        internal bool IsCancelled => cancelled;

        internal IReadOnlyList<string> ClaimedPaths
        {
            get
            {
                lock (claimedPaths)
                {
                    return claimedPaths.ToArray();
                }
            }
        }

        /// <summary>
        /// Ends this registration's claim on its output. Never waits for a
        /// callback. After this returns:
        /// <list type="bullet">
        /// <item>the registration commits nothing more, even mid-pass;</item>
        /// <item>every later ownership check fails, including the registry's
        /// exemption checks;</item>
        /// <item>no callback is started whose pre-check reads the cancellation.</item>
        /// </list>
        /// A callback already running, or one whose pre-check passed just
        /// before this call, may still finish. The exemption gate in front of
        /// HidHide checks ownership again after its ancestry probe and once more
        /// just before writing. So the only exemption still written after Cancel
        /// returns is one whose last check passed before Cancel. That path was
        /// affirmatively on this output's usbip port at that moment, so it was
        /// never a physical or unknown HID.
        /// </summary>
        public void Cancel()
        {
            lock (registry.Sync)
            {
                cancelled = true;
            }
        }

        /// <summary>
        /// Not cancelled, and the output still reports the same port, which
        /// the port manager still lists as one of this session's.
        /// </summary>
        internal bool IsStillOwned()
        {
            int port = ExpectedPort;
            if (port < 0)
            {
                return false;
            }

            try
            {
                return HoldsPort(port, isActivePort);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// This registration (this ownership generation) still holds
        /// <paramref name="port"/>. It is not cancelled, its output reports that
        /// port, and the port is active. Probe exceptions propagate so the caller
        /// can choose the safe default.
        /// </summary>
        internal bool HoldsPort(int port, Func<int, bool> portIsActive)
        {
            if (cancelled || port < 0 || port != ExpectedPort)
            {
                return false;
            }

            // Cancellation is read again after the probes: Cancel may run
            // while they do.
            return currentOwnedPort() == port && portIsActive(port) &&
                !cancelled;
        }

        public OwnVirtualSonyRegistrationOutcome Run(
            Action<IReadOnlyCollection<string>> registeredCallback = null,
            Action<string> logWarning = null)
        {
            if (Interlocked.Exchange(ref started, 1) == 1)
            {
                throw new InvalidOperationException(
                    "A virtual Sony registration runs once.");
            }

            int port;
            try
            {
                port = currentOwnedPort();
            }
            catch
            {
                port = -1;
            }

            if (port < 0 || !SafeIsActive(port))
            {
                // Nothing can be proven ours. Hold the caller's pending window
                // for the usual bound so the arriving HID is not taken as
                // input while its ancestry is still unreadable; afterwards
                // usbip-win2 ancestry alone keeps refusing it.
                for (int attempt = 0; attempt < MaxAttempts && !cancelled;
                    attempt++)
                {
                    delay(RetryDelayMilliseconds);
                }

                return OwnVirtualSonyRegistrationOutcome.NoOwnedPort;
            }

            Volatile.Write(ref expectedPort, port);
            int settleRemaining = -1;
            for (int attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (!IsStillOwned())
                {
                    return OwnVirtualSonyRegistrationOutcome.OwnershipEnded;
                }

                IReadOnlyCollection<string> paths = SafeEnumerate();
                bool unresolvedRemain = paths == null;
                List<string> passClaims = new List<string>();
                if (paths != null)
                {
                    registry.PruneEnded(paths, isActivePort);
                    foreach (string path in paths)
                    {
                        if (string.IsNullOrEmpty(path) ||
                            registry.IsOwnedBy(path, this))
                        {
                            continue;
                        }

                        UsbipAncestry ancestry = SafeResolve(path);
                        if (ancestry.Kind == UsbipAncestryKind.NotUsbip)
                        {
                            // Physical: never ours, never ends the search.
                            continue;
                        }

                        if (ancestry.Kind == UsbipAncestryKind.Usbip &&
                            ancestry.Port >= 0)
                        {
                            if (ancestry.Port == port)
                            {
                                passClaims.Add(path);
                            }

                            // Any other port is another of our outputs or an
                            // unmanaged import; ancestry refuses both anyway.
                            continue;
                        }

                        unresolvedRemain = true;
                    }
                }

                if (passClaims.Count > 0)
                {
                    IReadOnlyList<string> committed =
                        registry.Commit(this, passClaims, port);
                    if (committed.Count == 0)
                    {
                        // Ownership ended between identification and commit.
                        return OwnVirtualSonyRegistrationOutcome.OwnershipEnded;
                    }

                    lock (claimedPaths)
                    {
                        claimedPaths.AddRange(committed);
                    }

                    InvokeCallback(registeredCallback, committed, logWarning);
                    if (settleRemaining < 0)
                    {
                        settleRemaining = SettleAttemptsAfterClaim;
                    }
                }

                if (settleRemaining >= 0)
                {
                    if (!unresolvedRemain || settleRemaining == 0)
                    {
                        return OwnVirtualSonyRegistrationOutcome.Claimed;
                    }

                    settleRemaining--;
                }

                delay(RetryDelayMilliseconds);
            }

            return settleRemaining >= 0
                ? OwnVirtualSonyRegistrationOutcome.Claimed
                : OwnVirtualSonyRegistrationOutcome.TimedOut;
        }

        // Runs outside every lock so a slow HidHide call cannot stall Cancel.
        // A cancellation that this pre-check reads skips the callback. One that
        // arrives later is left to the callback's own gate (see Cancel).
        private void InvokeCallback(
            Action<IReadOnlyCollection<string>> registeredCallback,
            IReadOnlyList<string> committed,
            Action<string> logWarning)
        {
            if (registeredCallback == null || !IsStillOwned())
            {
                return;
            }

            try
            {
                registeredCallback(committed);
            }
            catch (Exception ex)
            {
                logWarning?.Invoke(
                    $"VIIPER virtual Sony visibility cleanup failed: {ex.Message}");
            }
        }

        private IReadOnlyCollection<string> SafeEnumerate()
        {
            try
            {
                return enumerateSonyPaths();
            }
            catch
            {
                return null;
            }
        }

        private UsbipAncestry SafeResolve(string path)
        {
            try
            {
                return resolveAncestry(path);
            }
            catch
            {
                return UsbipAncestry.Unknown;
            }
        }

        private bool SafeIsActive(int port)
        {
            try
            {
                return isActivePort(port);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The pending window around VIIPER Sony output creation. While an output
    /// is being created, its HID can arrive before its usbip-win2 ancestry is
    /// readable. During that time a supported Sony arrival that is not proven
    /// physical is deferred instead of being taken as input. A completed walk
    /// that found no usbip-win2 ancestor (<see cref="UsbipAncestryKind.NotUsbip"/>)
    /// is a physical controller, and the window does not hold it back.
    ///
    /// <para>A deferral is remembered. When the last pending creation ends,
    /// one coalesced rescan is owed and <see cref="RescanOwed"/> is raised.
    /// Without it, a controller whose only arrival event fell inside the window
    /// would stay absent. The gate never scans itself. Its consumer queues the
    /// scan through the existing hotplug scheduler, and only while the service
    /// runs.</para>
    /// </summary>
    internal sealed class OwnVirtualSonyArrivalGate
    {
        private readonly object sync = new object();
        private readonly Func<long> getTimestamp;
        private readonly long timeoutTicks;
        private int pending;
        private long lastBeginTimestamp;
        private bool deferredWhilePending;
        private bool rescanOwed;

        internal OwnVirtualSonyArrivalGate(Func<long> getTimestamp,
            long timeoutTicks)
        {
            this.getTimestamp = getTimestamp ??
                throw new ArgumentNullException(nameof(getTimestamp));
            this.timeoutTicks = timeoutTicks;
        }

        /// <summary>
        /// Raised on the thread that made the rescan owed (a registration
        /// worker, a failed plug, or a discovery pass), outside the gate's lock.
        /// Handlers must only queue work: never scan inline.
        /// </summary>
        public event Action RescanOwed;

        /// <summary>
        /// A creation is pending and the newest began within the timeout,
        /// matching the old 15 s guard.
        /// </summary>
        public bool IsPending
        {
            get
            {
                lock (sync)
                {
                    return pending > 0 &&
                        getTimestamp() - lastBeginTimestamp < timeoutTicks;
                }
            }
        }

        public void Begin()
        {
            lock (sync)
            {
                pending++;
                lastBeginTimestamp = getTimestamp();
            }
        }

        public void End()
        {
            bool raise = false;
            lock (sync)
            {
                if (pending > 0)
                {
                    pending--;
                }

                if (pending == 0 && deferredWhilePending)
                {
                    deferredWhilePending = false;
                    rescanOwed = true;
                    raise = true;
                }
            }

            if (raise)
            {
                RaiseRescanOwed();
            }
        }

        /// <summary>
        /// Whether a supported Sony arrival must wait for pending output
        /// creation. Ancestry is resolved only while the window is open, and
        /// outside the gate's lock. Proven physical: never deferred. Unknown,
        /// USB/IP, or a failed probe: deferred, and a rescan is owed. If every
        /// pending creation ended during the probe, the rescan is owed at once.
        /// That way every deferral is followed by an owed rescan. Deferrals
        /// within one pending period coalesce into one.
        /// </summary>
        public bool ShouldDefer(Func<UsbipAncestry> resolveAncestry)
        {
            if (resolveAncestry == null || !IsPending)
            {
                return false;
            }

            UsbipAncestry ancestry;
            try
            {
                ancestry = resolveAncestry();
            }
            catch
            {
                ancestry = UsbipAncestry.Unknown;
            }

            if (ancestry.Kind == UsbipAncestryKind.NotUsbip)
            {
                return false;
            }

            bool raise = false;
            lock (sync)
            {
                if (pending > 0)
                {
                    deferredWhilePending = true;
                }
                else
                {
                    rescanOwed = true;
                    raise = true;
                }
            }

            if (raise)
            {
                RaiseRescanOwed();
            }

            return true;
        }

        /// <summary>
        /// Takes the owed rescan if the service can accept one now. If not,
        /// the rescan stays owed for the next start; a stopped service is never
        /// handed one.
        /// </summary>
        public bool TryTakeOwedRescan(bool serviceAcceptsRescan)
        {
            lock (sync)
            {
                if (!serviceAcceptsRescan || !rescanOwed)
                {
                    return false;
                }

                rescanOwed = false;
                return true;
            }
        }

        private void RaiseRescanOwed()
        {
            try
            {
                RescanOwed?.Invoke();
            }
            catch
            {
                // End runs in a registration worker's finally block. A failing
                // handler must not take that thread down. The rescan stays
                // owed and is taken at the next start.
            }
        }
    }
}
