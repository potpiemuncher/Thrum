using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// "usbip port" failing is not the same as "no ports are imported".
    /// Creating a virtual controller depends on the difference.
    /// </summary>
    [TestClass]
    public class ViiperPortQueryFailureTests
    {
        [TestMethod]
        public void AFailureWithoutAnyTextCountsAsNotRead()
        {
            int calls = 0;
            ViiperImportObservation observation =
                ViiperUsbipPortManager.ObserveLocalImports(
                    (string[] arguments, out string output, out string error,
                        out int exitCode) =>
                    {
                        calls++;
                        CollectionAssert.AreEqual(new[] { "port" }, arguments);
                        output = string.Empty;
                        error = string.Empty;
                        exitCode = unchecked((int)0xC0000142);
                        return false;
                    });

            Assert.IsFalse(observation.Observed);
            StringAssert.Contains(observation.Reason, "0xC0000142");
            Assert.AreEqual(5, calls, "every attempt should be used");
        }

        [TestMethod]
        public void AnEmptyListThatWasReadCountsAsRead()
        {
            Assert.IsTrue(ViiperUsbipPortManager.ObserveLocalImports(
                (string[] arguments, out string output, out string error,
                    out int exitCode) =>
                {
                    output = "Imported USB devices\n====================\n";
                    error = string.Empty;
                    exitCode = 0;
                    return true;
                }).Observed);
        }
    }
}
