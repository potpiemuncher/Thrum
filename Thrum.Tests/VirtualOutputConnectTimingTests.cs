using System;
using System.Collections.Generic;
using System.Linq;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    [TestClass]
    public class VirtualOutputConnectTimingTests
    {
        [TestMethod]
        public void EveryConnectIsLoggedAndTheFirstSlowOneWarns()
        {
            var lines = new List<(string Text, bool Warning)>();
            var timing = new VirtualOutputConnectTiming(
                (text, warning) => lines.Add((text, warning)));

            timing.Report("Xbox 360 controller", TimeSpan.FromSeconds(0.12));
            Assert.AreEqual(1, lines.Count);
            StringAssert.Contains(lines[0].Text, "Xbox 360 controller in 0.1 s");
            Assert.IsFalse(lines[0].Warning);

            timing.Report("Xbox 360 controller", TimeSpan.FromSeconds(1));
            Assert.AreEqual(0, lines.Count(line => line.Warning));

            timing.Report("Xbox 360 controller", TimeSpan.FromSeconds(2.13));
            timing.Report("Xbox 360 controller", TimeSpan.FromSeconds(2.2));
            Assert.AreEqual(5, lines.Count);
            StringAssert.Contains(lines.Single(line => line.Warning).Text,
                "2.1 s");
        }
    }
}
