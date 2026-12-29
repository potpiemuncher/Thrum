using DS4Windows;

namespace DS4WindowsTests
{
    /// <summary>Runs against a made-up power plan, never the real one.</summary>
    [TestClass]
    public class UsbSelectiveSuspendOverrideTests
    {
        [TestMethod]
        public void BothValuesAreReplacedAndPutBack()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 2);
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);

            Assert.IsTrue(target.Apply(null, out bool changed,
                out string failure));
            Assert.IsTrue(changed);
            Assert.IsNull(failure);
            Assert.AreEqual((0u, 0u), (plan.Ac, plan.Dc));

            Assert.AreEqual(0u, target.Restore(null, out bool restored));
            Assert.IsTrue(restored);
            Assert.AreEqual((1u, 2u), (plan.Ac, plan.Dc));
        }

        [TestMethod]
        public void ARefusedBatteryValueLeavesThePluggedInValueAsItWas()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 1) { RefuseDcWrites = 1 };
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);

            Assert.IsFalse(target.Apply(null, out bool changed,
                out string failure));
            Assert.IsFalse(changed);
            StringAssert.Contains(failure, "DC");
            Assert.AreEqual((1u, 1u), (plan.Ac, plan.Dc));
        }

        [TestMethod]
        public void AFailedUndoIsTriedAgainAtTheNextRestore()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 1)
            {
                RefuseDcWrites = 1,
                RefuseAcWritesAfter = 1,
            };
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);
            Assert.IsFalse(target.Apply(null, out _, out _));
            Assert.AreEqual(0u, plan.Ac, "The test needs a stuck first write.");

            plan.RefuseAcWritesAfter = int.MaxValue;
            target.Restore(null, out bool restored);
            Assert.IsTrue(restored, "The replaced value was forgotten.");
            Assert.AreEqual((1u, 1u), (plan.Ac, plan.Dc));
        }

        [TestMethod]
        public void ACancelledStartWritesNothing()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 1);
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);
            Assert.IsFalse(target.Apply(() => false, out bool changed,
                out string failure));
            Assert.IsFalse(changed);
            Assert.IsNull(failure, "A cancelled start is not a failure.");
            Assert.AreEqual(0, plan.Writes);
        }

        [TestMethod]
        public void RestoreWaitsUntilNoAudioUsesTheSetting()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 1);
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);
            target.Apply(null, out _, out _);

            target.Restore(() => false, out bool restored);
            Assert.IsFalse(restored);
            Assert.AreEqual((0u, 0u), (plan.Ac, plan.Dc));

            target.Restore(() => true, out restored);
            Assert.IsTrue(restored);
            Assert.AreEqual((1u, 1u), (plan.Ac, plan.Dc));
        }

        [TestMethod]
        public void AStopDuringAStartWaitsForItAndThenRestores()
        {
            FakePlan plan = new FakePlan(ac: 1, dc: 1);
            UsbSelectiveSuspendOverride target =
                new UsbSelectiveSuspendOverride(plan);
            Task stop = null;
            plan.OnFirstWrite = () =>
            {
                stop = Task.Run(() => target.Restore(() => true, out _));
                Assert.IsFalse(stop.Wait(100),
                    "The stop ran in the middle of the change.");
            };

            Assert.IsTrue(target.Apply(null, out _, out _));
            Assert.IsTrue(stop.Wait(5000));
            Assert.AreEqual((1u, 1u), (plan.Ac, plan.Dc),
                "The setting stayed off after the audio had stopped.");
        }

        private sealed class FakePlan : IUsbSelectiveSuspendPlan
        {
            private static readonly Guid Scheme =
                new Guid("11111111-2222-3333-4444-555555555555");
            private int acWrites;

            public FakePlan(uint ac, uint dc)
            {
                Ac = ac;
                Dc = dc;
            }

            public uint Ac { get; private set; }
            public uint Dc { get; private set; }
            public int Writes { get; private set; }
            public int RefuseDcWrites { get; set; }
            public int RefuseAcWritesAfter { get; set; } = int.MaxValue;
            public Action OnFirstWrite { get; set; }

            public uint GetActiveScheme(out Guid scheme)
            {
                scheme = Scheme;
                return 0;
            }

            public uint Read(Guid scheme, bool onBattery, out uint value)
            {
                value = onBattery ? Dc : Ac;
                return 0;
            }

            public uint Write(Guid scheme, bool onBattery, uint value)
            {
                if (Writes++ == 0)
                {
                    OnFirstWrite?.Invoke();
                }

                if (onBattery)
                {
                    if (RefuseDcWrites > 0)
                    {
                        RefuseDcWrites--;
                        return 5;
                    }

                    Dc = value;
                    return 0;
                }

                if (acWrites++ >= RefuseAcWritesAfter)
                {
                    return 5;
                }

                Ac = value;
                return 0;
            }

            public uint Activate(Guid scheme) => 0;
        }
    }
}
