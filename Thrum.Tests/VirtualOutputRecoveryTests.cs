using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Readiness = DS4Windows.VirtualOutputRecovery.Readiness;
using Result = DS4Windows.VirtualOutputRecovery.Result;

namespace Thrum.Tests
{
    /// <summary>
    /// When lost virtual controllers are brought back, how often it is tried
    /// and what is said. Time and threads are the test's own.
    /// </summary>
    [TestClass]
    public class VirtualOutputRecoveryTests
    {
        private readonly List<double> waits = new List<double>();
        private readonly Queue<Result> results = new Queue<Result>();
        private readonly Queue<Readiness> readiness = new Queue<Readiness>();
        private DateTime now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private int restores;
        private int gaveUp;
        private Action duringRestore;
        private Action pendingWorker;
        private VirtualOutputRecovery recovery;

        [TestInitialize]
        public void Create()
        {
            recovery = new VirtualOutputRecovery(
                () => readiness.Count > 0 ? readiness.Dequeue() : Readiness.Ready,
                _ =>
                {
                    restores++;
                    Action hook = duringRestore;
                    duringRestore = null;
                    hook?.Invoke();
                    return results.Count > 0 ? results.Dequeue() : Result.Failed;
                },
                () => gaveUp++,
                (time, token) =>
                {
                    waits.Add(time.TotalSeconds);
                    now += time;
                    return !token.IsCancellationRequested;
                },
                () => now,
                run => pendingWorker = run);
        }

        [TestMethod]
        public void FailuresTogetherLeadToOneRestore()
        {
            results.Enqueue(Result.Restored);
            recovery.Request();
            recovery.Request();
            recovery.Request();
            RunWorker();

            Assert.AreEqual(1, restores);
            CollectionAssert.AreEqual(new[] { 1.0 }, waits);
            Assert.AreEqual(0, gaveUp);
        }

        [TestMethod]
        public void ItTriesThreeTimesFurtherApartAndThenSaysSoOnce()
        {
            recovery.Request();
            RunWorker();

            Assert.AreEqual(3, restores);
            CollectionAssert.AreEqual(new[] { 1.0, 3.0, 10.0 }, waits);
            Assert.AreEqual(1, gaveUp);

            // The rest of the dead devices report in.
            recovery.Request();
            RunWorker();
            Assert.AreEqual(3, restores);
            Assert.AreEqual(1, gaveUp);
        }

        [TestMethod]
        public void ABackendThatDiesAfterEveryRestoreIsNotRestartedForEver()
        {
            for (int i = 0; i < 10; i++)
            {
                results.Enqueue(Result.Restored);
                recovery.Request();
                RunWorker();
                now += TimeSpan.FromSeconds(2);
            }

            Assert.AreEqual(3, restores);
            Assert.AreEqual(1, gaveUp);
        }

        [TestMethod]
        public void AfterAQuietMinuteItStartsOver()
        {
            recovery.Request();
            RunWorker();
            now += OutputRecoverySchedule.HealthyAfter;
            waits.Clear();
            results.Enqueue(Result.Restored);

            recovery.Request();
            RunWorker();

            Assert.AreEqual(4, restores);
            CollectionAssert.AreEqual(new[] { 1.0 }, waits);
            Assert.AreEqual(1, gaveUp);
        }

        [TestMethod]
        public void AFailureDuringARestoreIsNotMissed()
        {
            duringRestore = recovery.Request;
            results.Enqueue(Result.Restored);
            results.Enqueue(Result.Restored);
            recovery.Request();
            RunWorker();

            Assert.AreEqual(2, restores);
        }

        [TestMethod]
        public void NothingLostUsesUpNoTry()
        {
            for (int i = 0; i < 5; i++)
            {
                results.Enqueue(Result.NothingLost);
                recovery.Request();
                RunWorker();
            }

            CollectionAssert.AreEqual(new[] { 1.0, 1.0, 1.0, 1.0, 1.0 }, waits);
            Assert.AreEqual(0, gaveUp);
        }

        [TestMethod]
        public void ItWaitsForAStartThatIsUnderWay()
        {
            readiness.Enqueue(Readiness.Wait);
            readiness.Enqueue(Readiness.Wait);
            results.Enqueue(Result.Restored);
            recovery.Request();
            RunWorker();

            Assert.AreEqual(1, restores);
            CollectionAssert.AreEqual(new[] { 1.0, 0.5, 0.5 }, waits);
        }

        [TestMethod]
        public void ItDoesNothingAndSaysNothingWhileTheServiceStops()
        {
            readiness.Enqueue(Readiness.Stop);
            recovery.Request();
            RunWorker();

            Assert.AreEqual(0, restores);
            Assert.AreEqual(0, gaveUp);

            // And it works again afterwards.
            results.Enqueue(Result.Restored);
            recovery.Request();
            RunWorker();
            Assert.AreEqual(1, restores);
        }

        [TestMethod]
        public void StopEndsAWaitingRecovery()
        {
            recovery.Request();
            Action old = pendingWorker;
            Assert.IsTrue(recovery.StopAndWait(TimeSpan.Zero));
            old();

            Assert.AreEqual(0, restores);
            Assert.AreEqual(0, gaveUp);
        }

        [TestMethod]
        public void StopWaitsForARestoreThatAlreadyRuns()
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool cancelled = false;
            var threaded = new VirtualOutputRecovery(() => Readiness.Ready,
                token =>
                {
                    entered.Set();
                    release.Wait();
                    cancelled = token.IsCancellationRequested;
                    return Result.Restored;
                },
                () => { }, (_, token) => !token.IsCancellationRequested);
            threaded.Request();
            Assert.IsTrue(entered.Wait(5000));

            Assert.IsFalse(threaded.StopAndWait(TimeSpan.FromMilliseconds(50)));
            release.Set();
            Assert.IsTrue(threaded.StopAndWait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(cancelled);
        }

        // ---- Work on another thread's queue -------------------------------

        [TestMethod]
        public void QueuedWorkThatStartsTooLateNeverRuns()
        {
            Action queued = null;
            bool ran = false;
            Assert.IsFalse(VirtualOutputRecovery.RunQueued(
                act => queued = act, () => ran = true,
                TimeSpan.FromMilliseconds(20), CancellationToken.None));

            queued();
            Assert.IsFalse(ran);
        }

        [TestMethod]
        public void QueuedWorkIsWaitedForAndItsErrorComesOutHere()
        {
            bool ran = false;
            using var started = new ManualResetEventSlim();
            // Started in time, finished long after the time was up.
            Assert.IsTrue(VirtualOutputRecovery.RunQueued(
                act =>
                {
                    new Thread(() => act()).Start();
                    started.Wait();
                },
                () =>
                {
                    started.Set();
                    Thread.Sleep(200);
                    ran = true;
                },
                TimeSpan.FromMilliseconds(1), CancellationToken.None));
            Assert.IsTrue(ran);

            Assert.ThrowsException<InvalidOperationException>(() =>
                VirtualOutputRecovery.RunQueued(act => act(),
                    () => throw new InvalidOperationException("no"),
                    TimeSpan.FromSeconds(1), CancellationToken.None));
        }

        // ---- What a restore has to do -------------------------------------

        [TestMethod]
        public void ALostPadIsUnpluggedAndPluggedAgain()
        {
            var planner = new OutputRecoveryPlanner();
            OutputRecoveryPlan plan = planner.Plan(
                new[] { Pad(OutputHealth.Live), Pad(OutputHealth.Lost) },
                new[]
                {
                    Slot(OutputHealth.Live, inUse: true),
                    Slot(OutputHealth.Lost, inUse: true),
                });

            CollectionAssert.AreEqual(new[] { 1 }, plan.Unplug);
            CollectionAssert.AreEqual(new[] { 1 }, plan.Plug);
            CollectionAssert.AreEqual(new[] { 1 }, plan.Refresh);
            Assert.AreEqual(0, plan.Rebuild.Count);
        }

        [TestMethod]
        public void APadThatCouldNotBePluggedStaysOwed()
        {
            var planner = new OutputRecoveryPlanner();
            planner.Plan(new[] { Pad(OutputHealth.Lost) }, NoSlots);

            OutputRecoveryPlan second = planner.Plan(
                new[] { Pad(OutputHealth.None) }, NoSlots);
            Assert.AreEqual(0, second.Unplug.Count);
            CollectionAssert.AreEqual(new[] { 0 }, second.Plug);

            Assert.IsTrue(planner.Plan(new[] { Pad(OutputHealth.Live) },
                NoSlots).IsEmpty);
            Assert.IsTrue(planner.Plan(new[] { Pad(OutputHealth.None) },
                NoSlots).IsEmpty, "paid once is enough");
        }

        [TestMethod]
        public void APadWithoutAnOutputThatLostNothingIsLeftAlone()
        {
            Assert.IsTrue(new OutputRecoveryPlanner().Plan(
                new[] { Pad(OutputHealth.None) }, NoSlots).IsEmpty);
        }

        [TestMethod]
        public void APadThatLeftOrNeedsNoOutputIsNotPlugged()
        {
            var planner = new OutputRecoveryPlanner();
            planner.Plan(new[] { Pad(OutputHealth.Lost), Pad(OutputHealth.Lost) },
                NoSlots);

            Assert.IsTrue(planner.Plan(new[]
            {
                Pad(OutputHealth.None, ready: false),
                Pad(OutputHealth.None, wants: false),
            }, NoSlots).IsEmpty);
        }

        [TestMethod]
        public void AReservedSlotIsRebuiltInPlaceEvenWhenItWasInUse()
        {
            var planner = new OutputRecoveryPlanner();
            OutputRecoveryPlan plan = planner.Plan(
                new[] { Pad(OutputHealth.Lost) },
                new[]
                {
                    Slot(OutputHealth.None),
                    Slot(OutputHealth.Lost, OutContType.ViiperDS4, inUse: true),
                    Slot(OutputHealth.Lost, OutContType.ViiperX360),
                });

            CollectionAssert.AreEqual(new[] { 1, 2 }, plan.Rebuild.Keys.ToArray());
            Assert.AreEqual(OutContType.ViiperDS4, plan.Rebuild[1]);
            CollectionAssert.AreEqual(new[] { 0 }, plan.Plug);

            // Still empty next time: still owed.
            plan = planner.Plan(new[] { Pad(OutputHealth.Live) },
                new[]
                {
                    Slot(OutputHealth.None),
                    Slot(OutputHealth.Live, OutContType.ViiperDS4, inUse: true),
                    Slot(OutputHealth.None, OutContType.ViiperX360),
                });
            CollectionAssert.AreEqual(new[] { 2 }, plan.Rebuild.Keys.ToArray());
        }

        [TestMethod]
        public void ADeviceNobodyUsesComesBackAsWhatItWas()
        {
            OutputRecoveryPlan plan = new OutputRecoveryPlanner().Plan(
                Array.Empty<PadOutputState>(),
                new[] { Slot(OutputHealth.Lost, type: OutContType.ViiperDualSense) });

            Assert.AreEqual(OutContType.ViiperDualSense, plan.Rebuild[0]);
        }

        [TestMethod]
        public void LostAudioAndGameBarDevicesAreCoveredToo()
        {
            OutputRecoveryPlan plan = new OutputRecoveryPlanner().Plan(new[]
            {
                new PadOutputState
                {
                    Ready = true, WantsOutput = true, Output = OutputHealth.Live,
                    Sidecar = OutputHealth.Lost, Companion = OutputHealth.Lost,
                },
            }, NoSlots);

            CollectionAssert.AreEqual(new[] { 0 }, plan.Refresh);
            CollectionAssert.AreEqual(new[] { 0 }, plan.DropCompanion);
            Assert.AreEqual(0, plan.Plug.Count);
        }

        private static readonly SlotOutputState[] NoSlots =
            Array.Empty<SlotOutputState>();

        private void RunWorker()
        {
            Action run = pendingWorker;
            pendingWorker = null;
            run?.Invoke();
        }

        private static PadOutputState Pad(OutputHealth output,
            bool ready = true, bool wants = true) => new PadOutputState
        {
            Ready = ready, WantsOutput = wants, Output = output,
        };

        private static SlotOutputState Slot(OutputHealth output,
            OutContType permanent = OutContType.None, bool inUse = false,
            OutContType type = OutContType.ViiperX360) => new SlotOutputState
        {
            Output = output, PermanentType = permanent, InUse = inUse,
            Type = output == OutputHealth.None ? OutContType.None : type,
        };
    }
}
