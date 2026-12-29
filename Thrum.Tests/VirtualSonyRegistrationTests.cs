using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>
    /// a physical Bluetooth DualSense entered the VIIPER own-output
    /// registry because it was absent from a before snapshot and present
    /// afterwards. These drive the production registration and registry with
    /// deterministic enumeration, ancestry and port-ownership probes; nothing
    /// here touches a real HID, HidHide, usbip-win2 or VIIPER.
    /// </summary>
    [TestClass]
    public class VirtualSonyRegistrationTests
    {
        private const string BluetoothPath =
            @"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#9&2a1b3c4d&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        private const string PhysicalUsbPath =
            @"\\?\hid#vid_054c&pid_0ce6&mi_03#8&11111111&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        private const string VirtualPathA =
            @"\\?\hid#vid_054c&pid_0ce6&mi_03#8&aaaaaaaa&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        private const string VirtualPathA2 =
            @"\\?\hid#vid_054c&pid_0ce6&mi_04#8&aaaaaaaa&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        private const string VirtualPathB =
            @"\\?\hid#vid_054c&pid_0ce6&mi_03#8&bbbbbbbb&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        private const string ForeignImportPath =
            @"\\?\hid#vid_054c&pid_0ce6&mi_03#8&ffffffff&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}";

        private sealed class FakePnp
        {
            public int Pass { get; private set; } = -1;
            public int Delays { get; private set; }
            public int AncestryQueries { get; private set; }
            public Func<int, string[]> PathsAt = _ => Array.Empty<string>();
            public Func<string, int, UsbipAncestry> AncestryAt =
                (_, _) => UsbipAncestry.Unknown;
            public readonly HashSet<int> ActivePorts = new HashSet<int>();
            public Action<int> OnPass;
            public Action<string, int> OnResolve;
            public Action<int> OnDelay;

            public IReadOnlyCollection<string> Enumerate()
            {
                Pass++;
                OnPass?.Invoke(Pass);
                return PathsAt(Pass);
            }

            public UsbipAncestry Resolve(string path)
            {
                AncestryQueries++;
                OnResolve?.Invoke(path, Pass);
                return AncestryAt(path, Pass);
            }

            public bool IsActive(int port) => ActivePorts.Contains(port);

            public void Delay(int milliseconds)
            {
                Delays++;
                OnDelay?.Invoke(Delays);
            }
        }

        private sealed class FakeOutput
        {
            public volatile int Port;

            public FakeOutput(int port)
            {
                Port = port;
            }

            public int Probe() => Port;
        }

        private sealed class CallbackRecorder
        {
            public readonly List<string[]> Calls = new List<string[]>();

            public void Record(IReadOnlyCollection<string> paths) =>
                Calls.Add(paths.ToArray());

            public IEnumerable<string> All => Calls.SelectMany(c => c);
        }

        private static OwnVirtualSonyRegistration NewRegistration(
            OwnVirtualSonyRegistry registry, FakePnp pnp, FakeOutput output)
        {
            return new OwnVirtualSonyRegistration(registry, output.Probe,
                pnp.Enumerate, pnp.Resolve, pnp.IsActive, pnp.Delay);
        }

        private static UsbipAncestry PhysicalOrOwn(string path, string ownPath,
            int ownPort) =>
            string.Equals(path, ownPath, StringComparison.OrdinalIgnoreCase)
                ? UsbipAncestry.Usbip(ownPort)
                : UsbipAncestry.NotUsbip;

        [DataTestMethod]
        [DataRow(BluetoothPath)]
        [DataRow(PhysicalUsbPath)]
        public void PhysicalArrivalAfterEmptyBeforeSnapshotIsNeverClaimedAndDoesNotEndTheSearch(
            string physicalPath)
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            // Empty at the moment the output is created, then the physical pad
            // (re)appears first and the real output only later.
            pnp.PathsAt = pass => pass == 0
                ? Array.Empty<string>()
                : pass < 5
                    ? new[] { physicalPath }
                    : new[] { physicalPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5))
                    .Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.AreEqual(5, pnp.Pass,
                "The physical arrival must not end the search before the output enumerates.");
            Assert.IsTrue(registry.Contains(VirtualPathA));
            Assert.IsFalse(registry.Contains(physicalPath));
            CollectionAssert.AreEqual(new[] { VirtualPathA },
                callbacks.All.ToArray());
            Assert.AreEqual(UsbipInputVerdict.Accept,
                UsbipAttachedInputPolicy.Decide(
                    registry.Contains(physicalPath), isUsbipAttached: false));
        }

        [TestMethod]
        public void PhysicalDevicesAndOwnedOutputAppearingTogetherClaimOnlyTheOutput()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[]
            {
                BluetoothPath, PhysicalUsbPath, VirtualPathA,
            };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, new FakeOutput(5));
            OwnVirtualSonyRegistrationOutcome outcome =
                registration.Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.AreEqual(1, registry.Count);
            Assert.IsTrue(registry.Contains(VirtualPathA));
            Assert.IsFalse(registry.Contains(BluetoothPath));
            Assert.IsFalse(registry.Contains(PhysicalUsbPath));
            Assert.AreEqual(1, callbacks.Calls.Count);
            CollectionAssert.AreEqual(new[] { VirtualPathA },
                callbacks.Calls[0]);
            CollectionAssert.AreEqual(new[] { VirtualPathA },
                registration.ClaimedPaths.ToArray());
        }

        [TestMethod]
        public void PhysicalBluetoothReconnectDuringRegistrationIsNeverClaimed()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            // Present, vanishes (read error 1167 territory), returns with its
            // PnP tree half built, then settles - all before the output shows.
            pnp.PathsAt = pass => pass switch
            {
                0 => new[] { BluetoothPath },
                1 or 2 => Array.Empty<string>(),
                3 or 4 or 5 => new[] { BluetoothPath },
                _ => new[] { BluetoothPath, VirtualPathA },
            };
            pnp.AncestryAt = (path, pass) =>
                path == BluetoothPath
                    ? ((pass is 3 or 4) ? UsbipAncestry.Unknown : UsbipAncestry.NotUsbip)
                    : UsbipAncestry.Usbip(5);
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5))
                    .Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.IsFalse(registry.Contains(BluetoothPath));
            Assert.IsTrue(registry.Contains(VirtualPathA));
            Assert.IsFalse(callbacks.All.Contains(BluetoothPath));
        }

        [TestMethod]
        public void DelayedUsbipAncestryIsRetriedWithoutClaimingEarly()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { VirtualPathA };
            // Tree not ready, then under usbip-win2 with the hub location not
            // yet published, then fully resolved.
            pnp.AncestryAt = (_, pass) => pass < 3
                ? UsbipAncestry.Unknown
                : pass < 6 ? UsbipAncestry.Usbip(-1) : UsbipAncestry.Usbip(5);
            bool claimedEarly = false;
            pnp.OnPass = pass =>
            {
                if (pass <= 6 && registry.Contains(VirtualPathA))
                {
                    claimedEarly = true;
                }
            };

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5)).Run();

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.IsFalse(claimedEarly);
            Assert.AreEqual(6, pnp.Pass,
                "Run (and so the caller's pending window) must stay open until the port resolves.");
            Assert.IsTrue(registry.TryGetPort(VirtualPathA, out int port));
            Assert.AreEqual(5, port);
        }

        [TestMethod]
        public void AncestryProbeMappingNeverTurnsAnUnfinishedWalkIntoPhysical()
        {
            Assert.AreEqual(UsbipAncestryKind.Unknown,
                UsbipAncestry.FromProbe(false, false, -1).Kind);
            Assert.AreEqual(UsbipAncestryKind.Unknown,
                UsbipAncestry.FromProbe(false, true, 5).Kind);
            Assert.AreEqual(UsbipAncestryKind.NotUsbip,
                UsbipAncestry.FromProbe(true, false, -1).Kind);

            UsbipAncestry portPending = UsbipAncestry.FromProbe(true, true, -1);
            Assert.AreEqual(UsbipAncestryKind.Usbip, portPending.Kind);
            Assert.IsFalse(portPending.IsOnPort(-1));

            Assert.IsTrue(UsbipAncestry.FromProbe(true, true, 5).IsOnPort(5));
            Assert.IsFalse(UsbipAncestry.FromProbe(true, true, 5).IsOnPort(6));
        }

        [TestMethod]
        public void UnknownAncestryAndReadFailuresNeverAuthorizeRegistrationOrExemption()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = pass => (pass % 3) switch
            {
                0 => throw new IOException("enumeration failed"),
                1 => null,
                _ => new[] { VirtualPathA, BluetoothPath },
            };
            pnp.AncestryAt = (path, _) => path == BluetoothPath
                ? throw new IOException("property read failed")
                : UsbipAncestry.Unknown;
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5))
                    .Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.TimedOut, outcome);
            Assert.AreEqual(OwnVirtualSonyRegistration.MaxAttempts - 1, pnp.Pass,
                "Retries must be bounded.");
            Assert.AreEqual(0, registry.Count);
            Assert.AreEqual(0, callbacks.Calls.Count);
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            Assert.IsFalse(registry.ConfirmOwnedForExemption(BluetoothPath,
                pnp.Resolve, pnp.IsActive));
        }

        [TestMethod]
        public void UnmanagedUsbipImportIsNeverClaimedAndStaysRejectedByAncestry()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { ForeignImportPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => path == ForeignImportPath
                ? UsbipAncestry.Usbip(9)
                : UsbipAncestry.Usbip(5);

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5)).Run();

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.IsFalse(registry.Contains(ForeignImportPath));
            Assert.IsFalse(registry.ConfirmOwnedForExemption(ForeignImportPath,
                pnp.Resolve, pnp.IsActive));
            Assert.AreEqual(UsbipInputVerdict.RejectUnmanagedImport,
                UsbipAttachedInputPolicy.Decide(
                    registry.Contains(ForeignImportPath), isUsbipAttached: true));
        }

        // 0: output removed (Cancel). 1: output reports no port (Disconnect).
        // 2: output re-created on another port. In every case port 5 is then
        // reused by a different output whose HID appears.
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void OwnershipEndingWhileRegistrationIsPendingClaimsNothingEvenWhenThePortIsReused(
            int ending)
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            FakeOutput output = new FakeOutput(5);
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, output);
            pnp.PathsAt = pass => pass < 3
                ? new[] { BluetoothPath }
                : new[] { BluetoothPath, VirtualPathB };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathB, 5);
            pnp.OnPass = pass =>
            {
                if (pass != 3)
                {
                    return;
                }

                switch (ending)
                {
                    case 0:
                        registration.Cancel();
                        break;
                    case 1:
                        output.Port = -1;
                        break;
                    case 2:
                        output.Port = 6;
                        pnp.ActivePorts.Add(6);
                        break;
                }
            };
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                registration.Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.OwnershipEnded,
                outcome);
            Assert.AreEqual(0, registry.Count);
            Assert.AreEqual(0, callbacks.Calls.Count);
            Assert.AreEqual(3, pnp.Pass);
        }

        [TestMethod]
        public void CancelBetweenIdentificationAndCommitRecordsNothing()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, new FakeOutput(5));
            pnp.PathsAt = _ => new[] { VirtualPathA };
            pnp.AncestryAt = (_, _) => UsbipAncestry.Usbip(5);
            pnp.OnResolve = (_, _) => registration.Cancel();
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                registration.Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.OwnershipEnded,
                outcome);
            Assert.AreEqual(0, registry.Count);
            Assert.AreEqual(0, callbacks.Calls.Count);
        }

        [TestMethod]
        public void ExemptionIsConfirmedOnlyWhileOwnershipAndFreshAncestryHold()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { VirtualPathA };
            UsbipAncestry current = UsbipAncestry.Usbip(5);
            pnp.AncestryAt = (_, _) => current;
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, new FakeOutput(5));

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                registration.Run());
            Assert.IsTrue(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));

            current = UsbipAncestry.Unknown;
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            current = UsbipAncestry.Usbip(6);
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            current = UsbipAncestry.NotUsbip;
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                _ => throw new IOException("lookup failed"), pnp.IsActive));

            current = UsbipAncestry.Usbip(5);
            registration.Cancel();
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            Assert.IsTrue(registry.Contains(VirtualPathA),
                "A removed output's HID stays refused as input while it tears down.");
        }

        [TestMethod]
        public void SimultaneousOutputsEachClaimOnlyTheirOwnPort()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnpA = new FakePnp();
            FakePnp pnpB = new FakePnp();
            foreach (FakePnp pnp in new[] { pnpA, pnpB })
            {
                pnp.ActivePorts.Add(5);
                pnp.ActivePorts.Add(6);
                pnp.AncestryAt = (path, _) => path switch
                {
                    VirtualPathA => UsbipAncestry.Usbip(5),
                    VirtualPathB => UsbipAncestry.Usbip(6),
                    _ => UsbipAncestry.NotUsbip,
                };
            }

            // B's HID is visible before A's: A must neither claim it nor stop.
            pnpA.PathsAt = pass => pass < 3
                ? new[] { BluetoothPath, VirtualPathB }
                : new[] { BluetoothPath, VirtualPathB, VirtualPathA };
            pnpB.PathsAt = _ => new[] { BluetoothPath, VirtualPathA, VirtualPathB };
            CallbackRecorder callbacksA = new CallbackRecorder();
            CallbackRecorder callbacksB = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcomeA =
                NewRegistration(registry, pnpA, new FakeOutput(5))
                    .Run(callbacksA.Record);
            OwnVirtualSonyRegistrationOutcome outcomeB =
                NewRegistration(registry, pnpB, new FakeOutput(6))
                    .Run(callbacksB.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcomeA);
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcomeB);
            Assert.AreEqual(3, pnpA.Pass);
            Assert.AreEqual(2, registry.Count);
            Assert.IsTrue(registry.TryGetPort(VirtualPathA, out int portA));
            Assert.AreEqual(5, portA);
            Assert.IsTrue(registry.TryGetPort(VirtualPathB, out int portB));
            Assert.AreEqual(6, portB);
            Assert.IsFalse(registry.Contains(BluetoothPath));
            CollectionAssert.AreEqual(new[] { VirtualPathA },
                callbacksA.All.ToArray());
            CollectionAssert.AreEqual(new[] { VirtualPathB },
                callbacksB.All.ToArray());
        }

        [TestMethod]
        public void RepeatedRegistrationKeepsOneEntryAndHandsItToTheNewOwner()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { BluetoothPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);

            FakeOutput first = new FakeOutput(5);
            OwnVirtualSonyRegistration firstRegistration =
                NewRegistration(registry, pnp, first);
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                firstRegistration.Run());
            Assert.ThrowsException<InvalidOperationException>(
                () => firstRegistration.Run());

            // Output removed; a re-plug lands on the same port and HID path.
            firstRegistration.Cancel();
            first.Port = -1;
            OwnVirtualSonyRegistration secondRegistration =
                NewRegistration(registry, pnp, new FakeOutput(5));
            CallbackRecorder callbacks = new CallbackRecorder();

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                secondRegistration.Run(callbacks.Record));
            Assert.AreEqual(1, registry.Count);
            Assert.IsTrue(registry.IsOwnedBy(VirtualPathA, secondRegistration));
            Assert.IsTrue(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            Assert.IsFalse(registry.Contains(BluetoothPath));
            CollectionAssert.AreEqual(new[] { VirtualPathA },
                callbacks.All.ToArray());
        }

        [TestMethod]
        public void ServiceStopAndRestartLeaveThePhysicalControllerAdmissible()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { BluetoothPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);
            OwnVirtualSonyRegistration session1 =
                NewRegistration(registry, pnp, new FakeOutput(5));
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                session1.Run());

            // A live output that is transiently missing from enumeration stays.
            Assert.AreEqual(0, registry.PruneEnded(new[] { BluetoothPath },
                pnp.IsActive));
            Assert.IsTrue(registry.Contains(VirtualPathA));

            // Stop: outputs unplugged, ports released.
            session1.Cancel();
            pnp.ActivePorts.Clear();
            Assert.AreEqual(0, registry.PruneEnded(
                new[] { BluetoothPath, VirtualPathA }, pnp.IsActive),
                "A virtual HID still tearing down stays refused.");
            Assert.AreEqual(0, registry.PruneEnded(null, pnp.IsActive),
                "A failed enumeration prunes nothing.");
            Assert.AreEqual(1, registry.PruneEnded(new[] { BluetoothPath },
                pnp.IsActive));
            Assert.AreEqual(0, registry.Count);

            // Start: the physical pad is ordinary input again.
            Assert.AreEqual(UsbipInputVerdict.Accept,
                UsbipAttachedInputPolicy.Decide(
                    registry.Contains(BluetoothPath), isUsbipAttached: false));

            FakePnp restarted = new FakePnp();
            restarted.ActivePorts.Add(7);
            restarted.PathsAt = _ => new[] { BluetoothPath, VirtualPathB };
            restarted.AncestryAt = (path, _) =>
                PhysicalOrOwn(path, VirtualPathB, 7);
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                NewRegistration(registry, restarted, new FakeOutput(7)).Run());
            Assert.IsTrue(registry.Contains(VirtualPathB));
            Assert.IsFalse(registry.Contains(BluetoothPath));
        }

        [TestMethod]
        public void SettlingAfterAClaimIsBoundedAndPicksUpFurtherInterfaces()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = pass => pass < 2
                ? new[] { PhysicalUsbPath, VirtualPathA }
                : new[] { PhysicalUsbPath, VirtualPathA, VirtualPathA2 };
            // The physical USB pad never resolves; it must not hold the
            // registration open beyond the settle budget.
            pnp.AncestryAt = (path, _) => path == PhysicalUsbPath
                ? UsbipAncestry.Unknown
                : UsbipAncestry.Usbip(5);
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5))
                    .Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.AreEqual(OwnVirtualSonyRegistration.SettleAttemptsAfterClaim,
                pnp.Pass);
            Assert.AreEqual(2, callbacks.Calls.Count);
            CollectionAssert.AreEqual(new[] { VirtualPathA }, callbacks.Calls[0]);
            CollectionAssert.AreEqual(new[] { VirtualPathA2 }, callbacks.Calls[1]);
            Assert.IsFalse(registry.Contains(PhysicalUsbPath));
        }

        // -1: no port reported. 5: a port the port manager does not list.
        [DataTestMethod]
        [DataRow(-1)]
        [DataRow(5)]
        public void OutputWithoutAnActiveOwnedPortHoldsThePendingWindowButClaimsNothing(
            int reportedPort)
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.PathsAt = _ => new[] { VirtualPathA };
            pnp.AncestryAt = (_, _) => UsbipAncestry.Usbip(5);
            CallbackRecorder callbacks = new CallbackRecorder();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(reportedPort))
                    .Run(callbacks.Record);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.NoOwnedPort,
                outcome);
            Assert.AreEqual(OwnVirtualSonyRegistration.MaxAttempts, pnp.Delays);
            Assert.AreEqual(0, pnp.AncestryQueries);
            Assert.AreEqual(0, registry.Count);
            Assert.AreEqual(0, callbacks.Calls.Count);
        }

        [TestMethod]
        public void OutputWithoutAnOwnedPortStopsWaitingWhenRemoved()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, new FakeOutput(-1));
            pnp.OnDelay = delays =>
            {
                if (delays == 3)
                {
                    registration.Cancel();
                }
            };

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.NoOwnedPort,
                registration.Run());
            Assert.AreEqual(3, pnp.Delays);
        }

        [TestMethod]
        public void ExemptionCallbackFailureIsContainedAndTheOutputStaysRegistered()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { VirtualPathA };
            pnp.AncestryAt = (_, _) => UsbipAncestry.Usbip(5);
            List<string> warnings = new List<string>();

            OwnVirtualSonyRegistrationOutcome outcome =
                NewRegistration(registry, pnp, new FakeOutput(5)).Run(
                    _ => throw new InvalidOperationException("HidHide busy"),
                    warnings.Add);

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed, outcome);
            Assert.IsTrue(registry.Contains(VirtualPathA));
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains(warnings[0], "HidHide busy");
        }

        // true: the old output was removed (Cancel). false: it only stopped
        // reporting its port. Either way port 5 is immediately reused.
        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void PruneDropsAnEndedOwnersAbsentHidEvenWhenANewOutputReusesItsPort(
            bool cancelOldOwner)
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { BluetoothPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);
            FakeOutput oldOutput = new FakeOutput(5);
            OwnVirtualSonyRegistration oldOwner =
                NewRegistration(registry, pnp, oldOutput);
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                oldOwner.Run());

            if (cancelOldOwner)
            {
                oldOwner.Cancel();
            }

            oldOutput.Port = -1;
            // Port 5 stays active: it now belongs to the new output.
            Assert.AreEqual(0, registry.PruneEnded(
                new[] { BluetoothPath, VirtualPathA }, pnp.IsActive),
                "The old HID is still tearing down and stays refused.");
            Assert.AreEqual(0, registry.PruneEnded(null, pnp.IsActive),
                "A failed enumeration is not absence.");
            Assert.IsTrue(registry.Contains(VirtualPathA));

            FakePnp reused = new FakePnp();
            reused.ActivePorts.Add(5);
            reused.PathsAt = _ => new[] { BluetoothPath, VirtualPathB };
            reused.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathB, 5);
            OwnVirtualSonyRegistration newOwner =
                NewRegistration(registry, reused, new FakeOutput(5));

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                newOwner.Run());
            Assert.IsFalse(registry.Contains(VirtualPathA),
                "Confirmed absent and owned by an ended registration: pruned although port 5 is active.");
            Assert.IsTrue(registry.IsOwnedBy(VirtualPathB, newOwner));
            Assert.IsFalse(registry.Contains(BluetoothPath));

            // The live owner's HID transiently missing from a pass stays.
            Assert.AreEqual(0, registry.PruneEnded(new[] { BluetoothPath },
                reused.IsActive));
            Assert.IsTrue(registry.Contains(VirtualPathB));
        }

        [TestMethod]
        public void CancelReadBeforeTheCallbackStartsSkipsTheCallback()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { VirtualPathA };
            pnp.AncestryAt = (_, _) => UsbipAncestry.Usbip(5);
            OwnVirtualSonyRegistration registration = null;
            // The first ownership probe after the commit is the callback's
            // pre-check; the output is removed exactly then.
            int Probe()
            {
                if (registry.Contains(VirtualPathA))
                {
                    registration.Cancel();
                }

                return 5;
            }

            registration = new OwnVirtualSonyRegistration(registry, Probe,
                pnp.Enumerate, pnp.Resolve, pnp.IsActive, pnp.Delay);
            CallbackRecorder callbacks = new CallbackRecorder();

            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                registration.Run(callbacks.Record));
            Assert.AreEqual(0, callbacks.Calls.Count);
            Assert.IsTrue(registry.Contains(VirtualPathA),
                "Committed before Cancel: still refused as input while it tears down.");
            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                pnp.Resolve, pnp.IsActive));
            Assert.IsFalse(registry.IsStillOwnedForExemption(VirtualPathA,
                pnp.IsActive));
        }

        [TestMethod]
        public void CancelWhileACallbackIsInFlightDoesNotWaitAndItsGateRefuses()
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { VirtualPathA };
            pnp.AncestryAt = (_, _) => UsbipAncestry.Usbip(5);
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, new FakeOutput(5));
            using ManualResetEventSlim entered = new ManualResetEventSlim();
            using ManualResetEventSlim release = new ManualResetEventSlim();
            bool? confirmedBeforeCancel = null;
            bool? confirmedAfterCancel = null;
            bool? stillOwnedAfterCancel = null;

            // Shaped like ControlService's exemption: gate, slow HidHide I/O,
            // last check before writing.
            void Callback(IReadOnlyCollection<string> paths)
            {
                string path = paths.Single();
                confirmedBeforeCancel = registry.ConfirmOwnedForExemption(path,
                    pnp.Resolve, pnp.IsActive);
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                confirmedAfterCancel = registry.ConfirmOwnedForExemption(path,
                    pnp.Resolve, pnp.IsActive);
                stillOwnedAfterCancel = registry.IsStillOwnedForExemption(path,
                    pnp.IsActive);
            }

            Task<OwnVirtualSonyRegistrationOutcome> run =
                Task.Run(() => registration.Run(Callback));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(Task.Run(() => registration.Cancel())
                .Wait(TimeSpan.FromSeconds(10)),
                "Cancel must not wait for a callback in flight.");
            release.Set();

            Assert.IsTrue(run.Wait(TimeSpan.FromSeconds(10)));
            Assert.AreEqual(true, confirmedBeforeCancel);
            Assert.AreEqual(false, confirmedAfterCancel);
            Assert.AreEqual(false, stillOwnedAfterCancel);
            Assert.IsTrue(registry.Contains(VirtualPathA));
        }

        // 0: output removed. 1: port released. 2: output moved to another port.
        [DataTestMethod]
        [DataRow(0)]
        [DataRow(1)]
        [DataRow(2)]
        public void OwnershipEndingDuringTheExemptionAncestryProbeRefusesTheExemption(
            int ending)
        {
            OwnVirtualSonyRegistry registry = new OwnVirtualSonyRegistry();
            FakePnp pnp = new FakePnp();
            pnp.ActivePorts.Add(5);
            pnp.PathsAt = _ => new[] { BluetoothPath, VirtualPathA };
            pnp.AncestryAt = (path, _) => PhysicalOrOwn(path, VirtualPathA, 5);
            FakeOutput output = new FakeOutput(5);
            OwnVirtualSonyRegistration registration =
                NewRegistration(registry, pnp, output);
            Assert.AreEqual(OwnVirtualSonyRegistrationOutcome.Claimed,
                registration.Run());
            Assert.IsTrue(registry.IsStillOwnedForExemption(VirtualPathA,
                pnp.IsActive));
            Assert.IsFalse(registry.IsStillOwnedForExemption(BluetoothPath,
                pnp.IsActive), "A physical path is never authorized.");

            bool probed = false;
            UsbipAncestry ProbeThatOutlivesTheOutput(string path)
            {
                probed = true;
                switch (ending)
                {
                    case 0:
                        registration.Cancel();
                        break;
                    case 1:
                        pnp.ActivePorts.Remove(5);
                        break;
                    case 2:
                        output.Port = 6;
                        pnp.ActivePorts.Add(6);
                        break;
                }

                // The walk itself still reports the old answer.
                return UsbipAncestry.Usbip(5);
            }

            Assert.IsFalse(registry.ConfirmOwnedForExemption(VirtualPathA,
                ProbeThatOutlivesTheOutput, pnp.IsActive));
            Assert.IsTrue(probed);
            Assert.IsFalse(registry.IsStillOwnedForExemption(VirtualPathA,
                pnp.IsActive));
        }
    }
}
