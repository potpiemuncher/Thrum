using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// What a virtual controller does when its connection to the backend
    /// breaks, run against <see cref="FakeViiperBackend"/>.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class ViiperStreamRecoveryTests
    {
        private ControlService previousHub;

        [TestInitialize]
        public void RememberTheService() => previousHub = Program.rootHub;

        [TestCleanup]
        public void RestoreTheService() => Program.rootHub = previousHub;

        [TestMethod]
        public void AStreamThatBreaksWhileTheServiceStartsIsReopened()
        {
            // As it is during Start: not running yet, and not stopping.
            Program.rootHub = CreateService(running: false, stopping: false);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            try
            {
                backend.DropStreams();
                FakeViiperBackend.Until(() => backend.StreamsOpened == 2,
                    "the stream to be reopened");
                Assert.IsTrue(device.IsRuntimeConnected);
            }
            finally
            {
                device.Disconnect();
            }
        }

        [TestMethod]
        public void AStreamThatBreaksWhileTheServiceStopsIsLeftAlone()
        {
            // Stop sets both, in this order; the flag alone has to be enough.
            Program.rootHub = CreateService(running: true, stopping: true);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            try
            {
                backend.DropStreams();
                Thread.Sleep(500);
                Assert.AreEqual(1, backend.StreamsOpened);
            }
            finally
            {
                device.Disconnect();
            }
        }

        [TestMethod]
        public void ADeviceTheBackendForgotFailsAtOnceAndOnlyOnce()
        {
            Program.rootHub = CreateService(running: true, stopping: false);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            int failures = 0;
            bool wasDownAlready = false;
            device.OutputFailed += failed =>
            {
                wasDownAlready = !failed.IsRuntimeConnected && failed.IsLost;
                Interlocked.Increment(ref failures);
            };

            var stopwatch = Stopwatch.StartNew();
            backend.HasDevice = false;
            backend.DropStreams();
            // The writer notices as well, at the same time as the reader.
            SendReports(device, () => Volatile.Read(ref failures) > 0);
            FakeViiperBackend.Until(() => Volatile.Read(ref failures) > 0,
                "the failure to be reported");

            Assert.IsTrue(stopwatch.ElapsedMilliseconds < 2000,
                $"took {stopwatch.ElapsedMilliseconds} ms");
            Assert.IsTrue(wasDownAlready);
            Thread.Sleep(300);
            Assert.AreEqual(1, failures);
            Assert.AreEqual(1, backend.ListRequests,
                "the second thread asked again");
            Assert.AreEqual(1, backend.StreamsOpened,
                "a stream was opened for a device that is gone");
        }

        [TestMethod]
        public void AThreadThatWaitedForAFailedRecoveryDoesNotRepeatIt()
        {
            Program.rootHub = CreateService(running: true, stopping: false);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            try
            {
                backend.HasDevice = false;

                // The device counts as connected until its owner gives up, so
                // only the memory of the first series can stop the second.
                Assert.IsFalse(device.TryRecoverStream("writer", 1));
                Assert.IsFalse(device.TryRecoverStream("reader", 1));

                Assert.AreEqual(1, backend.ListRequests);
            }
            finally
            {
                device.Disconnect();
            }
        }

        [TestMethod]
        public void ADeviceOnAnotherBackendFailsWithoutAnyRequest()
        {
            Program.rootHub = CreateService(running: true, stopping: false);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            int failures = 0;
            device.OutputFailed += _ => Interlocked.Increment(ref failures);
            Assert.IsFalse(device.IsLost);

            backend.Replaced = true;
            Assert.IsTrue(device.IsLost, "known before the stream breaks");
            backend.DropStreams();
            FakeViiperBackend.Until(() => Volatile.Read(ref failures) == 1,
                "the failure to be reported");

            Assert.AreEqual(0, backend.ListRequests);
            Assert.AreEqual(1, backend.StreamsOpened);
        }

        [TestMethod]
        public void ABackendThatDoesNotAnswerIsAskedTwice()
        {
            Program.rootHub = CreateService(running: true, stopping: false);
            using var backend = new FakeViiperBackend { ListAnswer = "oops" };
            ViiperOutDevice device = backend.StartDevice();
            int failures = 0;
            device.OutputFailed += _ => Interlocked.Increment(ref failures);

            backend.DropStreams();
            FakeViiperBackend.Until(() => Volatile.Read(ref failures) == 1,
                "the failure to be reported");

            Assert.AreEqual(2, backend.ListRequests);
        }

        [TestMethod]
        public void DisconnectingADeviceIsNotAFailure()
        {
            Program.rootHub = CreateService(running: true, stopping: false);
            using var backend = new FakeViiperBackend();
            ViiperOutDevice device = backend.StartDevice();
            int failures = 0;
            device.OutputFailed += _ => Interlocked.Increment(ref failures);

            device.Disconnect();
            Thread.Sleep(300);

            Assert.AreEqual(0, failures);
        }

        private static void SendReports(ViiperOutDevice device,
            Func<bool> until)
        {
            var state = new DS4State();
            for (int i = 0; i < 500 && !until(); i++)
            {
                device.ConvertandSendReport(state, 0);
                Thread.Sleep(1);
            }
        }

        // Only the flags are read here. The real constructor starts the
        // application's services.
        private static ControlService CreateService(bool running, bool stopping)
        {
            var service = (ControlService)RuntimeHelpers.GetUninitializedObject(
                typeof(ControlService));
            service.DS4Controllers =
                new DS4Device[ControlService.MAX_DS4_CONTROLLER_COUNT];
            service.running = running;
            service.ServiceStopping = stopping;
            return service;
        }
    }
}
