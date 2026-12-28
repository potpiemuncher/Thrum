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
using System.Threading;
using System.Threading.Tasks;

namespace DS4Windows
{
    /// <summary>
    /// When to try again. Three tries, further apart each time, then no more
    /// until things have been quiet for a while: a backend that dies every
    /// time a controller is created must not be restarted for ever.
    /// </summary>
    internal sealed class OutputRecoverySchedule
    {
        internal static readonly TimeSpan HealthyAfter = TimeSpan.FromSeconds(60);

        private static readonly TimeSpan[] Delays =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(10),
        };

        private int attempts;
        private DateTime lastAttemptUtc;
        private bool gaveUp;

        /// <summary>How long to wait before the next try; null for no more.</summary>
        public TimeSpan? NextDelay(DateTime nowUtc)
        {
            if (attempts > 0 && nowUtc - lastAttemptUtc >= HealthyAfter)
            {
                Reset();
            }

            return attempts < Delays.Length ? Delays[attempts] : null;
        }

        public void AttemptFinished(DateTime nowUtc)
        {
            attempts++;
            lastAttemptUtc = nowUtc;
        }

        /// <summary>True the first time it is asked after the last try.</summary>
        public bool ShouldSayGaveUp()
        {
            bool first = !gaveUp;
            gaveUp = true;
            return first;
        }

        public void Reset()
        {
            attempts = 0;
            gaveUp = false;
        }
    }

    /// <summary>
    /// Brings virtual controllers back after they stopped working. Any number
    /// of failures lead to one worker, and one restore covers them all.
    /// Nothing in here knows a backend or a controller, so all of it can be
    /// tested without either.
    /// </summary>
    internal sealed class VirtualOutputRecovery
    {
        internal enum Readiness
        {
            Ready,
            /// <summary>Not now, but soon: ask again.</summary>
            Wait,
            /// <summary>The virtual controllers are not wanted any more.</summary>
            Stop,
        }

        internal enum Result
        {
            NothingLost,
            Restored,
            Failed,
        }

        private static readonly TimeSpan ReadinessPoll =
            TimeSpan.FromMilliseconds(500);

        private readonly object gate = new object();
        // Held while a restore runs, so that Stop can wait for its end.
        private readonly object restoreLock = new object();
        private readonly OutputRecoverySchedule schedule =
            new OutputRecoverySchedule();
        private readonly Func<Readiness> readiness;
        private readonly Func<CancellationToken, Result> restore;
        private readonly Action giveUp;
        private readonly Func<TimeSpan, CancellationToken, bool> wait;
        private readonly Func<DateTime> utcNow;
        private readonly Action<Action> startWorker;
        private CancellationTokenSource session;
        private bool requestedAgain;

        /// <param name="restore">Does one try. Must not throw.</param>
        /// <param name="giveUp">Tells the user, once per series of tries.</param>
        /// <param name="wait">Test seam; returns false when cancelled.</param>
        public VirtualOutputRecovery(Func<Readiness> readiness,
            Func<CancellationToken, Result> restore, Action giveUp,
            Func<TimeSpan, CancellationToken, bool> wait = null,
            Func<DateTime> utcNow = null, Action<Action> startWorker = null)
        {
            this.readiness = readiness;
            this.restore = restore;
            this.giveUp = giveUp;
            this.wait = wait ??
                ((time, token) => !token.WaitHandle.WaitOne(time));
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.startWorker = startWorker ?? StartThread;
        }

        /// <summary>
        /// A virtual controller stopped working. Returns at once; may be
        /// called from any thread.
        /// </summary>
        public void Request()
        {
            CancellationTokenSource started;
            lock (gate)
            {
                if (session != null)
                {
                    requestedAgain = true;
                    return;
                }

                requestedAgain = false;
                started = session = new CancellationTokenSource();
            }

            startWorker(() => Run(started));
        }

        /// <summary>
        /// Ends a recovery that is under way and forgets earlier failures.
        /// Waits up to <paramref name="timeout"/> for a try that already runs,
        /// so that it creates nothing behind the caller's back.
        /// </summary>
        /// <returns>False when a try was still running afterwards.</returns>
        public bool StopAndWait(TimeSpan timeout)
        {
            lock (gate)
            {
                session?.Cancel();
                session = null;
                schedule.Reset();
            }

            if (!Monitor.TryEnter(restoreLock, timeout))
            {
                return false;
            }

            Monitor.Exit(restoreLock);
            return true;
        }

        private void Run(CancellationTokenSource own)
        {
            CancellationToken token = own.Token;
            while (true)
            {
                TimeSpan? delay;
                lock (gate)
                {
                    if (session != own)
                    {
                        return;
                    }

                    delay = schedule.NextDelay(utcNow());
                    if (delay == null)
                    {
                        session = null;
                        if (!schedule.ShouldSayGaveUp())
                        {
                            return;
                        }
                    }
                }

                if (delay == null)
                {
                    giveUp();
                    return;
                }

                // The first wait also lets every other device on a dead
                // backend notice, so that one restore covers them all.
                if (!wait(delay.Value, token) || !WaitUntilReady(token))
                {
                    End(own);
                    return;
                }

                Result result;
                lock (restoreLock)
                {
                    lock (gate)
                    {
                        if (session != own)
                        {
                            return;
                        }

                        requestedAgain = false;
                    }

                    result = restore(token);
                }

                lock (gate)
                {
                    if (session != own)
                    {
                        return;
                    }

                    if (result != Result.NothingLost)
                    {
                        schedule.AttemptFinished(utcNow());
                    }

                    if (result != Result.Failed && !requestedAgain)
                    {
                        session = null;
                        return;
                    }
                }
            }
        }

        private void End(CancellationTokenSource own)
        {
            lock (gate)
            {
                if (session == own)
                {
                    session = null;
                }
            }
        }

        private bool WaitUntilReady(CancellationToken token)
        {
            while (true)
            {
                switch (readiness())
                {
                    case Readiness.Ready:
                        return !token.IsCancellationRequested;
                    case Readiness.Stop:
                        return false;
                }

                if (!wait(ReadinessPoll, token))
                {
                    return false;
                }
            }
        }

        private static void StartThread(Action run)
        {
            new Thread(() => run())
            {
                IsBackground = true,
                Name = "Virtual output recovery",
            }.Start();
        }

        /// <summary>
        /// Runs <paramref name="action"/> on a thread that works off a queue
        /// and waits for it. Returns false when it was not started in time or
        /// the wait was cancelled; it is then never started later on. Once
        /// started it is always waited for. An exception it throws comes out
        /// here and not on the other thread.
        /// </summary>
        internal static bool RunQueued(Action<Action> enqueue, Action action,
            TimeSpan startTimeout, CancellationToken token)
        {
            int claimed = 0;
            var finished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            enqueue(() =>
            {
                if (Interlocked.CompareExchange(ref claimed, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    action();
                    finished.SetResult();
                }
                catch (Exception ex)
                {
                    finished.SetException(ex);
                }
            });

            try
            {
                finished.Task.Wait(startTimeout, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (AggregateException)
            {
                // Rethrown as itself below.
            }

            if (Interlocked.CompareExchange(ref claimed, 2, 0) == 0)
            {
                return false;
            }

            finished.Task.GetAwaiter().GetResult();
            return true;
        }
    }

    internal enum OutputHealth
    {
        None,
        Live,
        Lost,
    }

    /// <summary>One controller, as far as its virtual devices are concerned.</summary>
    internal readonly struct PadOutputState
    {
        /// <summary>
        /// Connected and not on its way out. The second half of a joined pair
        /// has no output of its own and is never ready.
        /// </summary>
        public bool Ready { get; init; }

        /// <summary>Its profile has a virtual controller.</summary>
        public bool WantsOutput { get; init; }

        public OutputHealth Output { get; init; }

        /// <summary>The audio-only device next to the output.</summary>
        public OutputHealth Sidecar { get; init; }

        /// <summary>The temporary Xbox controller for the Game Bar.</summary>
        public OutputHealth Companion { get; init; }
    }

    /// <summary>One output slot.</summary>
    internal readonly struct SlotOutputState
    {
        public OutputHealth Output { get; init; }

        /// <summary>What is in the slot now.</summary>
        public OutContType Type { get; init; }

        /// <summary>What the slot is reserved for, or None.</summary>
        public OutContType PermanentType { get; init; }

        /// <summary>Whether a controller or the Game Bar uses the device.</summary>
        public bool InUse { get; init; }
    }

    /// <summary>What one try has to do, in this order.</summary>
    internal sealed class OutputRecoveryPlan
    {
        /// <summary>
        /// Controllers whose Game Bar device goes. It is created again by
        /// itself while the Game Bar is open.
        /// </summary>
        public List<int> DropCompanion { get; } = new List<int>();

        /// <summary>Controllers whose dead device is removed.</summary>
        public List<int> Unplug { get; } = new List<int>();

        /// <summary>Slots that get a new device of their own.</summary>
        public SortedDictionary<int, OutContType> Rebuild { get; } =
            new SortedDictionary<int, OutContType>();

        /// <summary>Controllers that get a new virtual controller.</summary>
        public List<int> Plug { get; } = new List<int>();

        /// <summary>
        /// Controllers whose profile is applied again afterwards, which also
        /// recreates the audio-only device.
        /// </summary>
        public List<int> Refresh { get; } = new List<int>();

        public bool IsEmpty => DropCompanion.Count + Unplug.Count +
            Rebuild.Count + Plug.Count + Refresh.Count == 0;
    }

    /// <summary>
    /// Decides what a restore has to do from what is there. It remembers what
    /// is still owed: once a dead device is out of its slot, only this knows
    /// that something has to come back.
    /// </summary>
    internal sealed class OutputRecoveryPlanner
    {
        private readonly SortedSet<int> padsOwed = new SortedSet<int>();
        private readonly SortedDictionary<int, OutContType> slotsOwed =
            new SortedDictionary<int, OutContType>();

        public void Reset()
        {
            padsOwed.Clear();
            slotsOwed.Clear();
        }

        public OutputRecoveryPlan Plan(IReadOnlyList<PadOutputState> pads,
            IReadOnlyList<SlotOutputState> slots)
        {
            var plan = new OutputRecoveryPlan();
            for (int i = 0; i < pads.Count; i++)
            {
                PadOutputState pad = pads[i];
                if (pad.Companion == OutputHealth.Lost)
                {
                    plan.DropCompanion.Add(i);
                }

                if (!pad.Ready || !pad.WantsOutput)
                {
                    padsOwed.Remove(i);
                    continue;
                }

                if (pad.Output == OutputHealth.Lost)
                {
                    plan.Unplug.Add(i);
                    padsOwed.Add(i);
                }
                else if (pad.Output == OutputHealth.Live)
                {
                    padsOwed.Remove(i);
                }

                if (padsOwed.Contains(i))
                {
                    plan.Plug.Add(i);
                    plan.Refresh.Add(i);
                }
                else if (pad.Sidecar == OutputHealth.Lost)
                {
                    plan.Refresh.Add(i);
                }
            }

            for (int i = 0; i < slots.Count; i++)
            {
                SlotOutputState slot = slots[i];
                if (slot.Output == OutputHealth.Live)
                {
                    slotsOwed.Remove(i);
                }
                else if (slot.Output == OutputHealth.Lost)
                {
                    // A dynamic device in use comes back with its user. A
                    // reserved one belongs to the slot whoever uses it, and
                    // its user then finds it there again.
                    if (slot.PermanentType != OutContType.None)
                    {
                        slotsOwed[i] = slot.PermanentType;
                    }
                    else if (!slot.InUse)
                    {
                        slotsOwed[i] = slot.Type;
                    }
                }
            }

            foreach (KeyValuePair<int, OutContType> owed in slotsOwed)
            {
                plan.Rebuild.Add(owed.Key, owed.Value);
            }

            return plan;
        }
    }
}
