using DS4Windows.InputDevices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4Windows.Tests
{
    [TestClass]
    public class DualSenseBluetoothHapticsSignalTests
    {
        private const int ReportLength = 398;
        private const int HapticsOffset = 78;
        private const int HapticsLength = 64;

        [TestMethod]
        public void ZeroedHapticsBlockIsSilent()
        {
            byte[] report = new byte[ReportLength];

            Assert.IsFalse(
                DualSenseDevice.HasBluetoothCombinedHapticsSignal(report));
        }

        [TestMethod]
        public void MidpointHapticsBlockIsSilent()
        {
            byte[] report = new byte[ReportLength];
            for (int index = 0; index < HapticsLength; index++)
            {
                report[HapticsOffset + index] = 0x80;
            }

            Assert.IsFalse(
                DualSenseDevice.HasBluetoothCombinedHapticsSignal(report));
        }

        [TestMethod]
        public void VaryingHapticsBlockHasSignal()
        {
            byte[] report = new byte[ReportLength];
            report[HapticsOffset + HapticsLength - 1] = 0x10;

            Assert.IsTrue(
                DualSenseDevice.HasBluetoothCombinedHapticsSignal(report));
        }

        [TestMethod]
        public void BytesOutsideHapticsBlockAreIgnored()
        {
            byte[] report = new byte[ReportLength];
            report[HapticsOffset - 1] = 0x55;
            report[HapticsOffset + HapticsLength] = 0x55;

            Assert.IsFalse(
                DualSenseDevice.HasBluetoothCombinedHapticsSignal(report));
        }

        [TestMethod]
        public void ShortOrMissingReportIsSilent()
        {
            Assert.IsFalse(
                DualSenseDevice.HasBluetoothCombinedHapticsSignal(null));
            Assert.IsFalse(DualSenseDevice.HasBluetoothCombinedHapticsSignal(
                new byte[HapticsOffset + HapticsLength - 1]));
        }
    }
}
