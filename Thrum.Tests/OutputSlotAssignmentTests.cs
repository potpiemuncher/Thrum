using System.Linq;
using DS4WinWPF.DS4Control;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// Which slot a virtual controller goes into, and which existing one a
    /// controller may take over.
    /// </summary>
    [TestClass]
    public class OutputSlotAssignmentTests
    {
        private const OutContType X360 = OutContType.ViiperX360;

        private readonly OutputSlotManager manager = new OutputSlotManager();
        private readonly OutputDevice[] pads =
            new OutputDevice[ControlService.MAX_DS4_CONTROLLER_COUNT];

        [TestMethod]
        public void ADeviceGoesIntoTheSlotThatWasChosen()
        {
            var device = new FakeOutput();
            manager.DeferredPlugin(device, -1, "", pads, X360, 2);

            Assert.AreSame(device, manager.OutputSlots[2].OutputDevice);
            Assert.IsNull(manager.OutputSlots[0].OutputDevice);
        }

        [TestMethod]
        public void AChosenSlotThatIsTakenIsNotSwappedForAnother()
        {
            manager.DeferredPlugin(new FakeOutput(), -1, "", pads, X360, 2);
            var second = new FakeOutput();
            manager.DeferredPlugin(second, -1, "", pads, X360, 2);

            Assert.IsFalse(second.Connected);
            Assert.AreEqual(1, manager.OutputSlots.Count(
                slot => slot.OutputDevice != null));
        }

        [TestMethod]
        public void ReservedSlotsAreUsedLast()
        {
            manager.OutputSlots[0].CurrentReserveStatus =
                OutSlotDevice.ReserveStatus.Permanent;
            Assert.AreEqual(1, manager.FindOpenSlot().Index);

            manager.DeferredPlugin(new FakeOutput(), -1, "", pads, X360);
            Assert.IsNull(manager.OutputSlots[0].OutputDevice);
            Assert.IsNotNull(manager.OutputSlots[1].OutputDevice);

            for (int i = 2; i < manager.OutputSlots.Length; i++)
            {
                manager.DeferredPlugin(new FakeOutput(), -1, "", pads, X360);
            }

            Assert.AreEqual(0, manager.FindOpenSlot().Index);
        }

        [TestMethod]
        public void AWorkingDeviceIsOfferedAndADeadOneIsNot()
        {
            var dead = new FakeOutput { Lost = true };
            var working = new FakeOutput();
            manager.DeferredPlugin(dead, -1, "", pads, X360, 0);
            manager.DeferredPlugin(working, -1, "", pads, X360, 1);

            Assert.AreEqual(1, manager.FindExistUnboundSlotType(X360).Index);
            Assert.AreEqual(0, manager.FindLostUnboundSlotType(X360).Index);
            Assert.IsNull(manager.FindLostUnboundSlotType(OutContType.ViiperDS4));

            working.Lost = true;
            Assert.IsNull(manager.FindExistUnboundSlotType(X360));
        }

        [TestMethod]
        public void ADeviceInUseIsNeverOfferedEvenWhenDead()
        {
            manager.DeferredPlugin(new FakeOutput { Lost = true }, 3, "pad",
                pads, X360, 0);

            Assert.IsNull(manager.FindLostUnboundSlotType(X360));
        }

        [TestMethod]
        public void TakingOverAWaitingDeviceRecordsTheController()
        {
            manager.DeferredPlugin(new FakeOutput(), -1, "", pads, X360, 0);
            OutSlotDevice slot = manager.OutputSlots[0];
            int indexSeenByListeners = -2;
            slot.CurrentInputBoundChanged += (_, _) =>
                indexSeenByListeners = slot.InputIndex;

            slot.BindInput(1, "pad");
            Assert.AreEqual(1, slot.InputIndex);
            Assert.AreEqual("pad", slot.InputDisplayString);
            Assert.AreEqual(1, indexSeenByListeners);
            Assert.AreEqual(OutSlotDevice.InputBound.Bound,
                slot.CurrentInputBound);

            slot.UnbindInput();
            Assert.AreEqual(OutSlotDevice.INPUT_INDEX_DEFAULT, slot.InputIndex);
            Assert.AreEqual(string.Empty, slot.InputDisplayString);
            Assert.AreEqual(OutSlotDevice.INPUT_INDEX_DEFAULT,
                indexSeenByListeners);
            Assert.IsNotNull(slot.OutputDevice);
        }

        private sealed class FakeOutput : OutputDevice
        {
            public bool Lost { get; set; }

            public bool Connected => connected;

            internal override bool IsLost => Lost;

            public override void Connect() => connected = true;

            public override void Disconnect() => connected = false;

            public override string GetDeviceType() => X360.ToString();

            public override void ConvertandSendReport(DS4State state, int device)
            {
            }

            public override void ResetState(bool submit = true)
            {
            }

            public override void RemoveFeedbacks()
            {
            }

            public override void RemoveFeedback(int inIdx)
            {
            }
        }
    }
}
