using DS4Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Reflection;

namespace DS4WindowsTests
{
    /// <summary>
    /// Closing an audio capture waits for the thread that delivers its audio,
    /// and that thread takes the same lock as the code that closes it.
    /// </summary>
    [TestClass]
    public class ControllerAudioTeardownTests
    {
        private const byte Volume = 255;

        private static MicrophonePassthroughSession Session(FakeCapture capture,
            FakePlayer player = null) => new MicrophonePassthroughSession(
                capture, player ?? new FakePlayer(),
                new BufferedWaveProvider(capture.WaveFormat), "test");

        [TestMethod]
        public void StoppingTheMicrophoneDoesNotWaitForItsOwnCallback()
        {
            FakeCapture capture = new FakeCapture { DeliverWhileClosing = true };
            using DualSenseMicrophonePassthrough microphone =
                new DualSenseMicrophonePassthrough(
                    (string captureId, string outputId, int attempt,
                        out bool missing) =>
                    {
                        missing = false;
                        return Session(capture);
                    });
            microphone.Start(Volume, "mic", "cable");
            Assert.IsTrue(microphone.IsRunning);
            Assert.AreEqual(ControllerRuntimeLaneState.Ready,
                microphone.GetStatus("mic", "cable"));

            microphone.Stop();

            Assert.IsTrue(capture.Disposed);
            Assert.IsTrue(capture.CallbackFinished,
                "The capture thread was still waiting for the lock while the capture closed.");
            Assert.AreEqual(ControllerRuntimeLaneState.Unavailable,
                microphone.GetStatus("mic", "cable"));
        }

        [TestMethod]
        public void AMissingMicrophoneIsLookedForAgain()
        {
            FakeCapture capture = new FakeCapture();
            int looks = 0;
            using DualSenseMicrophonePassthrough microphone =
                new DualSenseMicrophonePassthrough(
                    (string captureId, string outputId, int attempt,
                        out bool missing) =>
                    {
                        missing = Interlocked.Increment(ref looks) == 1;
                        return missing ? null : Session(capture);
                    });

            microphone.Start(Volume, "", "cable");
            Assert.IsFalse(microphone.IsRunning);
            Assert.AreEqual(ControllerRuntimeLaneState.Starting,
                microphone.GetStatus("", "cable"));

            Assert.IsTrue(SpinWait.SpinUntil(() => microphone.IsRunning, 5000),
                "The microphone appeared and was never opened.");
        }

        [TestMethod]
        public void StopEndsTheSearch()
        {
            int looks = 0;
            DualSenseMicrophonePassthrough microphone =
                new DualSenseMicrophonePassthrough(
                    (string captureId, string outputId, int attempt,
                        out bool missing) =>
                    {
                        missing = true;
                        Interlocked.Increment(ref looks);
                        return null;
                    });
            microphone.Start(Volume, "", "cable");
            microphone.Stop();
            int afterStop = Volatile.Read(ref looks);
            Thread.Sleep(1300);
            Assert.AreEqual(afterStop, Volatile.Read(ref looks));
        }

        [TestMethod]
        public void AnUnpluggedMicrophoneIsReopened()
        {
            List<FakeCapture> opened = new List<FakeCapture>();
            using DualSenseMicrophonePassthrough microphone =
                new DualSenseMicrophonePassthrough(
                    (string captureId, string outputId, int attempt,
                        out bool missing) =>
                    {
                        missing = false;
                        FakeCapture capture = new FakeCapture();
                        lock (opened)
                        {
                            opened.Add(capture);
                        }

                        return Session(capture);
                    });
            microphone.Start(Volume, "", "cable");
            opened[0].RaiseStopped(new InvalidOperationException("unplugged"));

            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                lock (opened)
                {
                    return opened.Count == 2;
                }
            }, 5000), "The passthrough stayed dead after the device came back.");
            Assert.IsTrue(SpinWait.SpinUntil(() => opened[0].Disposed, 5000));
        }

        [TestMethod]
        public void AFailedVirtualCableIsNotReportedAsStarting()
        {
            using DualSenseMicrophonePassthrough microphone =
                new DualSenseMicrophonePassthrough(
                    (string captureId, string outputId, int attempt,
                        out bool missing) =>
                    {
                        missing = attempt == 0;
                        return null;
                    });
            microphone.Start(Volume, "", "cable");
            Assert.AreEqual(ControllerRuntimeLaneState.Starting,
                microphone.GetStatus("", "cable"));
            Assert.IsTrue(SpinWait.SpinUntil(() =>
                microphone.GetStatus("", "cable") ==
                    ControllerRuntimeLaneState.Unavailable, 5000));
        }

        [TestMethod]
        public void SpeakerSourceIsStoppedOutsideTheLock()
        {
            using DualSenseAudioPassthrough passthrough =
                new DualSenseAudioPassthrough();
            object syncRoot = Field("syncRoot").GetValue(passthrough);
            FakeCapture capture = new FakeCapture { WatchedLock = syncRoot };
            Field("capture").SetValue(passthrough, capture);

            lock (syncRoot)
            {
                typeof(DualSenseAudioPassthrough).GetMethod("StopCapture",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(passthrough, null);
            }

            Assert.IsTrue(SpinWait.SpinUntil(() => capture.Disposed, 5000));
            Assert.IsFalse(capture.StoppedUnderLock,
                "An app capture joins its thread in StopRecording, so this can stall for as long as that wait.");
        }

        [TestMethod]
        public void SpeakerNeverCapturesItself()
        {
            // Needs a Windows output device. Without one, as on some build
            // machines, there is nothing to check.
            string defaultOutput;
            try
            {
                using MMDeviceEnumerator enumerator = new MMDeviceEnumerator();
                defaultOutput = enumerator.GetDefaultAudioEndpoint(
                    DataFlow.Render, Role.Multimedia).ID;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return;
            }

            // The controller's speaker is the default output, and the source
            // is "system audio", which records the default output.
            using DualSenseAudioPassthrough passthrough =
                new DualSenseAudioPassthrough();
            lock (Field("syncRoot").GetValue(passthrough))
            {
                typeof(DualSenseAudioPassthrough).GetMethod(
                    "EnsureCaptureStarted", BindingFlags.Instance |
                        BindingFlags.NonPublic).Invoke(passthrough,
                    new object[]
                    {
                        DualSenseAudioPassthrough.DefaultSystemAudioEndpointId,
                        defaultOutput, ControllerAudioEndpointKind.DualSense,
                        null,
                    });
                Assert.IsNull(Field("capture").GetValue(passthrough));
                Assert.IsTrue((bool)Field("captureIsOwnSpeaker")
                    .GetValue(passthrough));
            }
        }

        private static FieldInfo Field(string name) =>
            typeof(DualSenseAudioPassthrough).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class FakeCapture : IWaveIn
        {
            public WaveFormat WaveFormat { get; set; } =
                WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
            public event EventHandler<WaveInEventArgs> DataAvailable;
            public event EventHandler<StoppedEventArgs> RecordingStopped;

            public bool DeliverWhileClosing { get; set; }
            public object WatchedLock { get; set; }
            public volatile bool Disposed;
            public volatile bool CallbackFinished;
            public volatile bool StoppedUnderLock;
            private EventHandler<WaveInEventArgs> subscriber;

            public void StartRecording() => subscriber = DataAvailable;

            public void StopRecording()
            {
                if (WatchedLock != null)
                {
                    StoppedUnderLock = Monitor.IsEntered(WatchedLock);
                }
            }

            public void RaiseStopped(Exception exception) =>
                RecordingStopped?.Invoke(this, new StoppedEventArgs(exception));

            public void Dispose()
            {
                if (DeliverWhileClosing)
                {
                    // One last buffer is on its way, and like the Windows
                    // capture this waits for the thread that delivers it.
                    Thread delivery = new Thread(() =>
                    {
                        subscriber?.Invoke(this,
                            new WaveInEventArgs(new byte[64], 64));
                    }) { IsBackground = true };
                    delivery.Start();
                    CallbackFinished = delivery.Join(1500);
                }

                Disposed = true;
            }
        }

        private sealed class FakePlayer : IWavePlayer
        {
            public float Volume { get; set; }
            public PlaybackState PlaybackState => PlaybackState.Playing;
            public WaveFormat OutputWaveFormat => null;
#pragma warning disable CS0067
            public event EventHandler<StoppedEventArgs> PlaybackStopped;
#pragma warning restore CS0067
            public void Init(IWaveProvider waveProvider) { }
            public void Play() { }
            public void Pause() { }
            public void Stop() { }
            public void Dispose() { }
        }
    }
}
