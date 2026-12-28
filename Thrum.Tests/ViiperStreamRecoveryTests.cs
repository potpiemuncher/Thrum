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

        // Only the flags are read here. The real constructor starts the
        // application's services.
        private static ControlService CreateService(bool running, bool stopping)
        {
            var service = (ControlService)RuntimeHelpers.GetUninitializedObject(
                typeof(ControlService));
            service.running = running;
            service.ServiceStopping = stopping;
            return service;
        }
    }
}
