using DS4WinWPF.DS4Forms;
using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class AudioHapticsStatusTextTests
    {
        [TestMethod]
        public void PageShowsTheRouteTheServiceReports()
        {
            Assert.AreEqual("Active over Bluetooth",
                AudioHapticsControl.StatusText(
                    new AudioHapticsRuntimeStatus(true,
                        "Active over Bluetooth"), 100));
            Assert.AreEqual("Starting Bluetooth haptics transport",
                AudioHapticsControl.StatusText(
                    new AudioHapticsRuntimeStatus(false,
                        "Starting Bluetooth haptics transport"), 100));
        }

        [TestMethod]
        public void PageSaysWhyNothingVibratesAtZeroGain()
        {
            Assert.AreEqual("On, but the gain is 0%",
                AudioHapticsControl.StatusText(
                    new AudioHapticsRuntimeStatus(true,
                        "Active over Bluetooth"), 0));
        }
    }
}
