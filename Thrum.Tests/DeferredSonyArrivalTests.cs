using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>
    /// the 15 s window around VIIPER Sony output creation used to
    /// refuse every Sony arrival. Nothing rescanned when it closed, so a
    /// physical pad whose only arrival event fell inside it stayed absent.
    /// These drive the production <see cref="OwnVirtualSonyArrivalGate"/>
    /// that IsRealDS4 and MainWindow's rescan wiring use, with a fake clock
    /// and fake ancestry. Nothing here touches PnP, HID or the hotplug
    /// scheduler.
    /// </summary>
    [TestClass]
    public class DeferredSonyArrivalTests
    {
        private const long Timeout = 15_000;

        private sealed class Harness
        {
            public long Now;
            public int RescansOwed;
            public readonly OwnVirtualSonyArrivalGate Gate;

            public Harness()
            {
                Gate = new OwnVirtualSonyArrivalGate(() => Now, Timeout);
                Gate.RescanOwed += () => RescansOwed++;
            }
        }

        [TestMethod]
        public void KnownPhysicalArrivalIsAdmittedWhileAVirtualOutputIsPending()
        {
            Harness h = new Harness();
            h.Gate.Begin();
            Assert.IsTrue(h.Gate.IsPending);

            Assert.IsFalse(h.Gate.ShouldDefer(() => UsbipAncestry.NotUsbip),
                "A completed walk outside usbip-win2 is physical; pending creation is no reason to refuse it.");

            h.Gate.End();
            Assert.AreEqual(0, h.RescansOwed,
                "Nothing was deferred, so no rescan is owed.");
            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
        }

        [TestMethod]
        public void UnknownArrivalIsRescannedWhenCreationEndsWithoutAnotherDeviceEvent()
        {
            Harness h = new Harness();
            h.Gate.Begin();

            // Arrival with its PnP tree half built: deferred, not admitted.
            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            // A second scan inside the window (e.g. the virtual pad's own
            // device-change event) defers again but owes nothing extra.
            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            Assert.AreEqual(0, h.RescansOwed,
                "No rescan while creation is still pending.");

            // The registration worker ends: no OS event follows.
            h.Gate.End();
            Assert.AreEqual(1, h.RescansOwed);
            Assert.IsTrue(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true),
                "The rescan is taken once.");

            // The rescan's pass: the walk now completes outside usbip-win2.
            // It is admitted, even if another output is being created then.
            h.Gate.Begin();
            Assert.IsFalse(h.Gate.ShouldDefer(() => UsbipAncestry.NotUsbip));
            h.Gate.End();
            Assert.AreEqual(1, h.RescansOwed);
        }

        [TestMethod]
        public void VirtualArrivalStaysRejected()
        {
            Harness h = new Harness();
            h.Gate.Begin();

            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Usbip(-1)));
            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Usbip(5)));
            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            Assert.IsTrue(h.Gate.ShouldDefer(
                () => throw new IOException("property read failed")),
                "A failed probe proves nothing and is deferred.");
            h.Gate.End();
            Assert.AreEqual(1, h.RescansOwed);

            // Once the window closes, ancestry alone keeps refusing it.
            int resolves = 0;
            Assert.IsFalse(h.Gate.ShouldDefer(() =>
            {
                resolves++;
                return UsbipAncestry.Usbip(5);
            }));
            Assert.AreEqual(0, resolves, "No walk outside the window.");
            Assert.AreEqual(UsbipInputVerdict.RejectOwnLiveOutput,
                UsbipAttachedInputPolicy.Decide(true, isUsbipAttached: true));
            Assert.AreEqual(UsbipInputVerdict.RejectUnmanagedImport,
                UsbipAttachedInputPolicy.Decide(false, isUsbipAttached: true));
        }

        [TestMethod]
        public void SimultaneousPendingRegistrationsOweOneRescanAfterTheLastEnds()
        {
            Harness h = new Harness();
            h.Gate.Begin();
            h.Gate.Begin();

            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            h.Gate.End();
            Assert.AreEqual(0, h.RescansOwed,
                "One creation is still pending; its HID may still arrive.");
            Assert.IsTrue(h.Gate.IsPending);

            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            h.Gate.End();
            Assert.AreEqual(1, h.RescansOwed);

            h.Gate.End(); // unbalanced: ignored
            Assert.AreEqual(1, h.RescansOwed);
            Assert.IsTrue(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
        }

        [TestMethod]
        public void StoppedServiceIsNotHandedTheRescan()
        {
            Harness h = new Harness();
            h.Gate.Begin();
            Assert.IsTrue(h.Gate.ShouldDefer(() => UsbipAncestry.Unknown));
            h.Gate.End();
            Assert.AreEqual(1, h.RescansOwed);

            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: false));
            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: false));

            // Handed over once the service runs again (ServiceStarted).
            Assert.IsTrue(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
            Assert.IsFalse(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
        }

        [TestMethod]
        public void TheWindowStillClosesAfterItsTimeout()
        {
            Harness h = new Harness();
            h.Gate.Begin();
            h.Now += Timeout;

            int resolves = 0;
            Assert.IsFalse(h.Gate.IsPending);
            Assert.IsFalse(h.Gate.ShouldDefer(() =>
            {
                resolves++;
                return UsbipAncestry.Unknown;
            }));
            Assert.AreEqual(0, resolves);

            // A new creation reopens it.
            h.Gate.Begin();
            Assert.IsTrue(h.Gate.IsPending);
        }

        [TestMethod]
        public void DeferralRacingTheLastEndStillOwesARescan()
        {
            Harness h = new Harness();
            h.Gate.Begin();

            // The last creation ends while this arrival's walk is running.
            Assert.IsTrue(h.Gate.ShouldDefer(() =>
            {
                h.Gate.End();
                return UsbipAncestry.Unknown;
            }));

            Assert.AreEqual(1, h.RescansOwed,
                "The deferral must not be stranded behind an End that already ran.");
            Assert.IsTrue(h.Gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
        }

        [TestMethod]
        public void AFailingRescanHandlerDoesNotEscapeEndAndTheRescanStaysOwed()
        {
            OwnVirtualSonyArrivalGate gate =
                new OwnVirtualSonyArrivalGate(() => 0, Timeout);
            gate.RescanOwed += () => throw new InvalidOperationException("UI gone");
            gate.Begin();
            Assert.IsTrue(gate.ShouldDefer(() => UsbipAncestry.Unknown));

            gate.End();

            Assert.IsTrue(gate.TryTakeOwedRescan(serviceAcceptsRescan: true));
        }
    }
}
