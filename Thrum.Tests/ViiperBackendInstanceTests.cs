using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// A backend numbers its buses from 1 every time it starts. These tests pin
    /// down that a device from before a restart never acts on those numbers
    /// afterwards: they belong to another pad's new virtual controller.
    /// </summary>
    [TestClass]
    public class ViiperBackendInstanceTests
    {
        private static readonly DateTime Started =
            new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);

        private static readonly ViiperBackendInstance Recorded =
            new ViiperBackendInstance(100, Started);

        [TestMethod]
        public void TheRecordedProcessListeningIsTheSameBackend()
        {
            Assert.AreEqual(ViiperBackendMatch.Same,
                ViiperBackendInstance.Compare(Recorded,
                    new ViiperBackendInstance(100, Started), true));
        }

        [TestMethod]
        public void AnotherProcessListeningIsADifferentBackend()
        {
            Assert.AreEqual(ViiperBackendMatch.Different,
                ViiperBackendInstance.Compare(Recorded,
                    new ViiperBackendInstance(101, Started), false));
        }

        [TestMethod]
        public void AReusedProcessIdIsADifferentBackend()
        {
            Assert.AreEqual(ViiperBackendMatch.Different,
                ViiperBackendInstance.Compare(Recorded,
                    new ViiperBackendInstance(100, Started.AddSeconds(5)), true));
        }

        [TestMethod]
        public void AnUnreadableStartTimeComparesByProcessIdAlone()
        {
            Assert.AreEqual(ViiperBackendMatch.Same,
                ViiperBackendInstance.Compare(Recorded,
                    new ViiperBackendInstance(100, null), true));
            Assert.AreEqual(ViiperBackendMatch.Different,
                ViiperBackendInstance.Compare(Recorded,
                    new ViiperBackendInstance(101, null), true));
        }

        [TestMethod]
        public void NoListenerIsDecidedByWhetherTheProcessLives()
        {
            Assert.AreEqual(ViiperBackendMatch.Gone,
                ViiperBackendInstance.Compare(Recorded, null, false));
            Assert.AreEqual(ViiperBackendMatch.Same,
                ViiperBackendInstance.Compare(Recorded, null, true));
        }

        [TestMethod]
        public void OnlyPositiveEvidenceMakesADeviceStale()
        {
            Assert.AreEqual(ViiperBackendMatch.Unknown,
                ViiperBackendInstance.Compare(null,
                    new ViiperBackendInstance(100, Started), true));
            Assert.IsFalse(ViiperBackendInstance.IsStale(
                ViiperBackendMatch.Unknown));
            Assert.IsFalse(ViiperBackendInstance.IsStale(
                ViiperBackendMatch.Same));
            Assert.IsTrue(ViiperBackendInstance.IsStale(
                ViiperBackendMatch.Gone));
            Assert.IsTrue(ViiperBackendInstance.IsStale(
                ViiperBackendMatch.Different));
        }

        [TestMethod]
        public void AProcessThatExitedIsNotAlive()
        {
            var info = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c pause")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            // The handle stays open on purpose: that is how this application
            // holds the backend it started, and it keeps the id reserved.
            using Process process = Process.Start(info);
            ViiperBackendInstance instance;
            try
            {
                instance = ViiperBackendInstance.Describe(process.Id);
                Assert.IsNotNull(instance.StartTime);
                Assert.IsTrue(instance.IsAlive());
                Assert.IsFalse(new ViiperBackendInstance(process.Id,
                    instance.StartTime.Value.AddSeconds(-5)).IsAlive());
            }
            finally
            {
                process.Kill();
                process.WaitForExit();
            }

            Assert.IsFalse(instance.IsAlive());
        }

        [DataTestMethod]
        [DataRow("Gone", 0)]
        [DataRow("Different", 0)]
        [DataRow("Same", 1)]
        [DataRow("Unknown", 1)]
        public void ADeviceFromAnotherBackendIsNeitherDetachedNorRemoved(
            string match, int expectedCalls)
        {
            int detached = 0;
            int removed = 0;
            int unregistered = 0;
            int observed = 0;
            CreateLifetime(301, "1", 12, Enum.Parse<ViiperBackendMatch>(match),
                () => detached++, () => removed++, () => unregistered++,
                () => observed++).Dispose();

            Assert.AreEqual(expectedCalls, detached, "detach");
            Assert.AreEqual(expectedCalls, removed, "remove");
            // Our own bookkeeping is released either way, and the pass that
            // names a leftover port still runs.
            Assert.AreEqual(1, unregistered, "unregister");
            Assert.AreEqual(1, observed, "observe");
        }

        [TestMethod]
        public void ADeviceFromAnotherBackendDoesNotReopenItsStream()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var client = new ViiperClient("127.0.0.1", port);
                foreach (ViiperBackendMatch match in new[]
                    { ViiperBackendMatch.Gone, ViiperBackendMatch.Different })
                {
                    using ViiperVirtualDeviceLifetime lifetime =
                        CreateLifetime(302, "1", 13, match);
                    Assert.ThrowsException<ViiperBackendLostException>(() =>
                        client.OpenExistingDeviceStream(302, "1", 13, lifetime));
                }

                Assert.IsFalse(listener.Pending(),
                    "The stream request reached the backend.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [TestMethod]
        public void AnOldDeviceEndingLeavesTheNewOneRegistered()
        {
            const uint bus = 303;
            const int port = 4303;
            ViiperVirtualDeviceLifetime before = CreateRegisteredLifetime(bus,
                port, ViiperBackendMatch.Different);
            ViiperVirtualDeviceLifetime after = CreateRegisteredLifetime(bus,
                port, ViiperBackendMatch.Same);
            try
            {
                before.Dispose();
                Assert.IsTrue(IsOwned(bus),
                    "The new device no longer counts as ours.");
                Assert.IsTrue(ViiperUsbipPortManager.IsActivePort(port),
                    "The new pad would be opened as a physical controller.");
            }
            finally
            {
                before.Dispose();
                after.Dispose();
            }

            Assert.IsFalse(IsOwned(bus));
            Assert.IsFalse(ViiperUsbipPortManager.IsActivePort(port));
        }

        private static bool IsOwned(uint bus) => ViiperOwnedDeviceRegistry
            .Snapshot().Contains(new ViiperCensusDevice(bus, "1", null));

        private static ViiperVirtualDeviceLifetime CreateRegisteredLifetime(
            uint bus, int port, ViiperBackendMatch match)
        {
            ViiperUsbipPortManager.RegisterActivePort(port);
            return new ViiperVirtualDeviceLifetime(bus, "1", port,
                (_, _) => { }, (_, _) => { }, null, () => { }, Recorded,
                _ => match);
        }

        private static ViiperVirtualDeviceLifetime CreateLifetime(uint bus,
            string dev, int port, ViiperBackendMatch match,
            Action detach = null, Action remove = null,
            Action unregister = null, Action observe = null)
        {
            return new ViiperVirtualDeviceLifetime(bus, dev, port,
                (_, _) => remove?.Invoke(),
                (_, _) => detach?.Invoke(),
                _ => unregister?.Invoke(),
                () => observe?.Invoke(), Recorded, _ => match);
        }
    }
}
