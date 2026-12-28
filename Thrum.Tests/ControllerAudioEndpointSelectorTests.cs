using DS4Windows;

namespace DS4WindowsTests
{
    [TestClass]
    public class ControllerAudioEndpointSelectorTests
    {
        private const ControllerAudioEndpointKind DualSense =
            ControllerAudioEndpointKind.DualSense;

        private static ControllerEndpointCandidate Real(string id,
            int score = 0) => new ControllerEndpointCandidate(id, DualSense,
                ControllerEndpointAncestry.Physical, score: score);

        private static ControllerEndpointCandidate Virtual(string id, int port,
            int score = 0) => new ControllerEndpointCandidate(id, DualSense,
                ControllerEndpointAncestry.Usbip, port, score);

        private static ControllerEndpointCandidate Unknown(string id) =>
            new ControllerEndpointCandidate(id, DualSense,
                ControllerEndpointAncestry.Unresolved);

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void PlaybackAndCaptureNeverPickTheSameEndpoint(
            bool virtualFirst)
        {
            // Same name, same USB id, same score, in either order.
            ControllerEndpointCandidate[] endpoints = virtualFirst
                ? new[] { Virtual("virtual", 1), Real("real") }
                : new[] { Real("real"), Virtual("virtual", 1) };

            int playback = ControllerAudioEndpointSelector.PickPhysical(
                endpoints, null, allowUnresolved: false);
            int capture = ControllerAudioEndpointSelector.PickVirtual(
                endpoints, DualSense, 1, endpoints[playback].Id);

            Assert.AreEqual("real", endpoints[playback].Id);
            Assert.AreEqual("virtual", endpoints[capture].Id);
        }

        [TestMethod]
        public void OnlyAVirtualControllerMeansNoPlaybackEndpoint()
        {
            Assert.AreEqual(-1, ControllerAudioEndpointSelector.PickPhysical(
                new[] { Virtual("virtual", 1) }, null, allowUnresolved: true));
        }

        [TestMethod]
        public void OnlyARealControllerMeansNoCaptureEndpoint()
        {
            Assert.AreEqual(-1, ControllerAudioEndpointSelector.PickVirtual(
                new[] { Real("real", score: 1000) }, DualSense, -1, null));
        }

        [TestMethod]
        public void PlaybackSkipsEndpointsOfOtherControllers()
        {
            Assert.AreEqual(1, ControllerAudioEndpointSelector.PickPhysical(
                new[] { Real("first"), Real("second") }, new[] { "first" },
                allowUnresolved: false));
        }

        [TestMethod]
        public void AnUnresolvedEndpointWaitsForItsTurn()
        {
            ControllerEndpointCandidate[] endpoints =
                { Unknown("unknown"), Real("real") };
            Assert.AreEqual(1, ControllerAudioEndpointSelector.PickPhysical(
                endpoints, null, allowUnresolved: true));

            ControllerEndpointCandidate[] alone = { Unknown("unknown") };
            Assert.AreEqual(-1, ControllerAudioEndpointSelector.PickPhysical(
                alone, null, allowUnresolved: false));
            Assert.AreEqual(0, ControllerAudioEndpointSelector.PickPhysical(
                alone, null, allowUnresolved: true));

            Assert.IsFalse(ControllerAudioEndpointSelector
                .AllowUnresolvedPhysical(0, virtualControllerPresent: false));
            Assert.IsTrue(ControllerAudioEndpointSelector
                .AllowUnresolvedPhysical(3, virtualControllerPresent: false));
            Assert.IsFalse(ControllerAudioEndpointSelector
                .AllowUnresolvedPhysical(100, virtualControllerPresent: true));
        }

        [TestMethod]
        public void CaptureUsesTheKnownPortAndWaitsForIt()
        {
            Assert.AreEqual(1, ControllerAudioEndpointSelector.PickVirtual(
                new[] { Virtual("other", 1, score: 500), Virtual("mine", 2) },
                DualSense, 2, null));
            Assert.AreEqual(-1, ControllerAudioEndpointSelector.PickVirtual(
                new[] { Virtual("other", 1, score: 500) }, DualSense, 2, null));
        }

        [TestMethod]
        public void CaptureIgnoresAVirtualControllerOfAnotherKind()
        {
            ControllerEndpointCandidate dualShock =
                new ControllerEndpointCandidate("ds4",
                    ControllerAudioEndpointKind.DualShock4,
                    ControllerEndpointAncestry.Usbip, 1);
            Assert.AreEqual(-1, ControllerAudioEndpointSelector.PickVirtual(
                new[] { dualShock }, DualSense, -1, null));
        }

        [TestMethod]
        public void RetriesGoOnAndTheStatusTurnsHonestAfterAMinute()
        {
            Assert.AreEqual(ControllerRuntimeLaneState.Starting,
                ControllerAudioEndpointSelector.WaitingState(0));
            Assert.AreEqual(ControllerRuntimeLaneState.Starting,
                ControllerAudioEndpointSelector.WaitingState(59_999));
            Assert.AreEqual(ControllerRuntimeLaneState.Unavailable,
                ControllerAudioEndpointSelector.WaitingState(60_000));

            Assert.AreEqual(1000L, ControllerAudioEndpointSelector
                .RetryDelayMilliseconds(0));
            Assert.AreEqual(10_000L, ControllerAudioEndpointSelector
                .RetryDelayMilliseconds(3_600_000));
        }
    }
}
