using DS4Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4WindowsTests;

/// <summary>
/// Stopping an app audio capture must not free anything its threads still use,
/// and nothing may escape those threads: that would end the app, and this test
/// run with it.
///
/// <para>Most cases hold a thread past a short join with a gate, stop the
/// capture, then let the thread go. The fake client notes every call made after
/// its Dispose. No audio device or other process is involved.</para>
/// </summary>
[TestClass]
public class ProcessLoopbackRetirementTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private const int ShortJoinMilliseconds = 50;

    [TestMethod]
    [Timeout(30000)]
    public void ActivationOutlastingTheJoinBudgetIsRetiredByItsOwnMonitor()
    {
        using var activationEntered = new ManualResetEventSlim();
        using var releaseActivation = new ManualResetEventSlim();
        var client = new FakeCaptureClient();
        var environment = new FakeLoopbackEnvironment
        {
            Detect = current => current == 0 ? Candidate(4242) : null,
            ActivateHandler = _ =>
            {
                activationEntered.Set();
                releaseActivation.Wait(TimeSpan.FromSeconds(20));
                return client;
            },
        };
        var capture = new ProcessLoopbackWaveCapture(0, 0, null, environment,
            detectionIntervalMilliseconds: 5,
            retirementJoinMilliseconds: ShortJoinMilliseconds);
        var notifications = new NotificationRecorder(capture);

        capture.StartRecording();
        Assert.IsTrue(activationEntered.Wait(Watchdog));
        Thread monitor = capture.MonitorThread;

        Stopwatch disposeTime = Stopwatch.StartNew();
        capture.Dispose();
        notifications.MarkRetired();
        Assert.IsTrue(disposeTime.Elapsed < TimeSpan.FromSeconds(5),
            "Dispose must stay bounded while activation is blocked.");
        Assert.IsTrue(monitor.IsAlive,
            "Activation is still gated, so the monitor cannot have exited.");

        releaseActivation.Set();
        Assert.IsTrue(monitor.Join(Watchdog),
            "The monitor must return once its late activation completes.");
        Assert.IsTrue(client.Disposed.Wait(Watchdog));

        Assert.AreEqual(0, client.StartCount,
            "A session activated after retirement must never start.");
        Assert.AreEqual(1, client.DisposeCount);
        CollectionAssert.AreEqual(new List<string>(), client.Violations);
        Assert.AreEqual(0, notifications.AfterRetirement,
            "No notification may come from a retired capture.");

        capture.Dispose();
        capture.StopRecording();
    }

    [TestMethod]
    [Timeout(30000)]
    public void LateActivationFailureAfterRetirementIsContained()
    {
        using var activationEntered = new ManualResetEventSlim();
        using var releaseActivation = new ManualResetEventSlim();
        var environment = new FakeLoopbackEnvironment
        {
            Detect = current => current == 0 ? Candidate(4243) : null,
            ActivateHandler = _ =>
            {
                activationEntered.Set();
                releaseActivation.Wait(TimeSpan.FromSeconds(20));
                throw new COMException("activation failed after retirement");
            },
        };
        var capture = new ProcessLoopbackWaveCapture(0, 0, null, environment,
            5, ShortJoinMilliseconds);
        var notifications = new NotificationRecorder(capture);

        capture.StartRecording();
        Assert.IsTrue(activationEntered.Wait(Watchdog));
        Thread monitor = capture.MonitorThread;
        capture.Dispose();
        notifications.MarkRetired();

        releaseActivation.Set();
        Assert.IsTrue(monitor.Join(Watchdog));
        Assert.AreEqual(0, notifications.AfterRetirement);
    }

    [TestMethod]
    [Timeout(30000)]
    public void CallbackHeldAcrossShutdownKeepsTheClientUntilTheWorkerReturns()
    {
        var client = new FakeCaptureClient { PacketsRemaining = 1, SignalOnStart = true };
        var environment = new FakeLoopbackEnvironment { ActivateHandler = _ => client };
        var capture = new ProcessLoopbackWaveCapture(777, -1, null, environment,
            500, ShortJoinMilliseconds);
        var notifications = new NotificationRecorder(capture);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        int dataCallbacks = 0;
        capture.DataAvailable += (_, _) =>
        {
            Interlocked.Increment(ref dataCallbacks);
            callbackEntered.Set();
            releaseCallback.Wait(TimeSpan.FromSeconds(20));
        };

        capture.StartRecording();
        Assert.IsTrue(callbackEntered.Wait(Watchdog));

        capture.Dispose();
        notifications.MarkRetired();
        Assert.AreEqual(0, client.DisposeCount,
            "The worker is still inside the callback and owns the client.");
        Assert.AreEqual(0, client.ReleaseBufferCount);

        releaseCallback.Set();
        Assert.IsTrue(client.Disposed.Wait(Watchdog),
            "The worker must free the client when it returns.");

        Assert.AreEqual(1, client.ReleaseBufferCount,
            "The held packet is released on a live client.");
        Assert.AreEqual(1, dataCallbacks,
            "No further packet may be delivered after retirement.");
        CollectionAssert.AreEqual(new List<string>(), client.Violations);
        Assert.AreEqual(0, notifications.AfterRetirement);
        Assert.AreEqual(0, notifications.RecordingStoppedCount);
    }

    [TestMethod]
    [Timeout(30000)]
    public void WorkerFailureAfterRetirementIsContainedAndStillReclaims()
    {
        var client = new FakeCaptureClient
        {
            PacketsRemaining = 1,
            SignalOnStart = true,
            ReleaseBufferFailure = new COMException("device invalidated"),
        };
        var environment = new FakeLoopbackEnvironment { ActivateHandler = _ => client };
        var capture = new ProcessLoopbackWaveCapture(778, -1, null, environment,
            500, ShortJoinMilliseconds);
        var notifications = new NotificationRecorder(capture);
        using var callbackEntered = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        capture.DataAvailable += (_, _) =>
        {
            callbackEntered.Set();
            releaseCallback.Wait(TimeSpan.FromSeconds(20));
        };

        capture.StartRecording();
        Assert.IsTrue(callbackEntered.Wait(Watchdog));
        capture.Dispose();
        notifications.MarkRetired();
        releaseCallback.Set();

        Assert.IsTrue(client.Disposed.Wait(Watchdog));
        Assert.AreEqual(0, notifications.RecordingStoppedCount,
            "A retired capture reports no stop, but its fault is still contained.");
        CollectionAssert.AreEqual(new List<string>(), client.Violations);
    }

    [TestMethod]
    [Timeout(30000)]
    public void ReplacedSessionsInFlightPacketNeverReachesSubscribers()
    {
        const byte RetiredMarker = 0xAA;
        const byte CurrentMarker = 0xBB;
        var retiredClient = new FakeCaptureClient
        {
            PacketsRemaining = 1,
            SignalOnStart = true,
            BlockInGetBuffer = true,
        };
        var currentClient = new FakeCaptureClient
        {
            PacketsRemaining = 1,
            SignalOnStart = true,
        };
        retiredClient.UseBuffer(RetiredMarker);
        currentClient.UseBuffer(CurrentMarker);
        var environment = new FakeLoopbackEnvironment
        {
            Detect = current => current == 0 ? Candidate(1001) : Candidate(1002),
            ActivateHandler = pid => pid == 1001 ? retiredClient : currentClient,
        };
        var capture = new ProcessLoopbackWaveCapture(0, 0, null, environment,
            5, ShortJoinMilliseconds);
        var delivered = new List<byte>();
        capture.DataAvailable += (_, e) =>
        {
            lock (delivered) delivered.Add(e.Buffer[0]);
        };
        using var switchedToCurrent = new ManualResetEventSlim();
        capture.SourceChanged += (_, e) =>
        {
            if (e.ProcessId == 1002) switchedToCurrent.Set();
        };

        try
        {
            capture.StartRecording();
            Assert.IsTrue(retiredClient.GetBufferEntered.Wait(Watchdog),
                "The first session's worker must be mid-packet.");
            Assert.IsTrue(switchedToCurrent.Wait(Watchdog),
                "Two consistent detections switch to the second session.");

            retiredClient.ReleaseGetBuffer.Set();
            Assert.IsTrue(retiredClient.Disposed.Wait(Watchdog));

            lock (delivered)
            {
                CollectionAssert.DoesNotContain(delivered, RetiredMarker,
                    "A replaced session's packet must be dropped.");
            }
            Assert.AreEqual(1, retiredClient.ReleaseBufferCount);
            CollectionAssert.AreEqual(new List<string>(), retiredClient.Violations);
        }
        finally
        {
            capture.Dispose();
            retiredClient.ReleaseGetBuffer.Set();
        }

        Assert.IsTrue(currentClient.Disposed.Wait(Watchdog));
        CollectionAssert.AreEqual(new List<string>(), currentClient.Violations);
        retiredClient.FreeBuffer();
        currentClient.FreeBuffer();
    }

    [TestMethod]
    [Timeout(30000)]
    public void RepeatedStopAndDisposeAreIdempotentAndStartAfterDisposeIsInert()
    {
        var client = new FakeCaptureClient();
        var environment = new FakeLoopbackEnvironment { ActivateHandler = _ => client };
        var capture = new ProcessLoopbackWaveCapture(779, -1, null, environment,
            500, ShortJoinMilliseconds);

        capture.StartRecording();
        Assert.AreEqual(1, client.StartCount);
        capture.StopRecording();
        capture.Dispose();
        capture.Dispose();
        capture.StartRecording();

        Assert.IsTrue(client.Disposed.Wait(Watchdog));
        Assert.AreEqual(1, client.DisposeCount);
        Assert.AreEqual(1, client.StartCount);
        Assert.AreEqual(1, environment.ActivationCount);
        CollectionAssert.AreEqual(new List<string>(), client.Violations);
    }

    [TestMethod]
    [Timeout(60000)]
    public void ConcurrentStopAndDisposeOnIdleAndRunningCapturesAreClean()
    {
        for (int i = 0; i < 200; i++)
        {
            var idle = new ProcessLoopbackWaveCapture(790, -1, null,
                new FakeLoopbackEnvironment { ActivateHandler = _ => new FakeCaptureClient() },
                500, ShortJoinMilliseconds);
            AssertNoFailures(RaceStopAndDispose(idle), $"never started, iteration {i}");

            var client = new FakeCaptureClient();
            var running = new ProcessLoopbackWaveCapture(791, -1, null,
                new FakeLoopbackEnvironment { ActivateHandler = _ => client },
                500, ShortJoinMilliseconds);
            running.StartRecording();
            AssertNoFailures(RaceStopAndDispose(running), $"running, iteration {i}");
            Assert.IsTrue(client.Disposed.Wait(Watchdog));
            Assert.AreEqual(1, client.DisposeCount);
            CollectionAssert.AreEqual(new List<string>(), client.Violations);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public void ConcurrentStopAndDisposeWhileACallbackIsBlockedStayBoundedAndReclaimOnce()
    {
        for (int i = 0; i < 10; i++)
        {
            var client = new FakeCaptureClient { PacketsRemaining = 1, SignalOnStart = true };
            var capture = new ProcessLoopbackWaveCapture(792, -1, null,
                new FakeLoopbackEnvironment { ActivateHandler = _ => client },
                500, ShortJoinMilliseconds);
            using var callbackEntered = new ManualResetEventSlim();
            using var releaseCallback = new ManualResetEventSlim();
            capture.DataAvailable += (_, _) =>
            {
                callbackEntered.Set();
                releaseCallback.Wait(TimeSpan.FromSeconds(20));
            };
            capture.StartRecording();
            Assert.IsTrue(callbackEntered.Wait(Watchdog));

            Stopwatch elapsed = Stopwatch.StartNew();
            AssertNoFailures(RaceStopAndDispose(capture), $"iteration {i}");
            Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(5),
                "Both retirements stay bounded while the subscriber holds the worker.");
            Assert.AreEqual(0, client.DisposeCount,
                "The worker is still inside the callback and owns the client.");

            releaseCallback.Set();
            Assert.IsTrue(client.Disposed.Wait(Watchdog),
                "The worker reclaims the client when it returns.");
            Assert.AreEqual(1, client.DisposeCount);
            Assert.AreEqual(1, client.ReleaseBufferCount);
            CollectionAssert.AreEqual(new List<string>(), client.Violations);
        }
    }

    [TestMethod]
    [Timeout(60000)]
    public void ConcurrentStopAndDisposeDuringAFixedProcessActivationNeverStartIt()
    {
        for (int i = 0; i < 10; i++)
        {
            using var activationEntered = new ManualResetEventSlim();
            using var releaseActivation = new ManualResetEventSlim();
            var client = new FakeCaptureClient();
            var environment = new FakeLoopbackEnvironment
            {
                ActivateHandler = _ =>
                {
                    activationEntered.Set();
                    releaseActivation.Wait(TimeSpan.FromSeconds(20));
                    return client;
                },
            };
            var capture = new ProcessLoopbackWaveCapture(793, -1, null, environment,
                500, ShortJoinMilliseconds);
            var notifications = new NotificationRecorder(capture);
            Exception startFailure = null;
            // Fixed-process activation runs on the StartRecording caller.
            var starter = new Thread(() =>
            {
                try { capture.StartRecording(); }
                catch (Exception e) { startFailure = e; }
            })
            { IsBackground = true };
            starter.Start();
            Assert.IsTrue(activationEntered.Wait(Watchdog));

            AssertNoFailures(RaceStopAndDispose(capture), $"iteration {i}");
            notifications.MarkRetired();

            releaseActivation.Set();
            Assert.IsTrue(starter.Join(Watchdog));
            Assert.IsNull(startFailure, startFailure?.ToString());
            Assert.IsTrue(client.Disposed.Wait(Watchdog));
            Assert.AreEqual(0, client.StartCount,
                "A session activated after retirement must never start.");
            Assert.AreEqual(1, client.DisposeCount);
            CollectionAssert.AreEqual(new List<string>(), client.Violations);
            Assert.AreEqual(0, notifications.AfterRetirement);
        }
    }

    [TestMethod]
    [Timeout(30000)]
    public void ASessionDisposedBeforeItStartsStaysStopped()
    {
        // StopRecording can reach a session after it became the current one and
        // before it was started.
        var client = new FakeCaptureClient();
        var session = new ProcessLoopbackWaveCapture.ProcessCaptureSession(796,
            new WaveFormat(48000, 16, 2),
            new FakeLoopbackEnvironment { ActivateHandler = _ => client },
            ShortJoinMilliseconds, (_, _) => { }, (_, _) => { });

        session.Dispose();
        session.Start();
        session.Dispose();

        Assert.AreEqual(0, client.StartCount);
        Assert.AreEqual(1, client.DisposeCount);
        CollectionAssert.AreEqual(new List<string>(), client.Violations,
            string.Join(", ", client.Violations));
    }

    [TestMethod]
    [Timeout(30000)]
    public void ASessionThatFailsToStartDuringAStopDoesNotStrandTheOneBeforeIt()
    {
        var first = new FakeCaptureClient();
        ProcessLoopbackWaveCapture capture = null;
        var second = new FakeCaptureClient
        {
            OnStart = () =>
            {
                capture.StopRecording();
                throw new COMException("stopped while starting");
            },
        };
        capture = new ProcessLoopbackWaveCapture(0, 0, null,
            new FakeLoopbackEnvironment
            {
                Detect = current => current == 0 ? Candidate(1001) : Candidate(1002),
                ActivateHandler = pid => pid == 1001 ? first : second,
            },
            5, ShortJoinMilliseconds);

        capture.StartRecording();
        Assert.IsTrue(second.Disposed.Wait(Watchdog));
        Assert.IsTrue(first.Disposed.Wait(Watchdog),
            "Nothing else can reach the first session any more.");
        capture.Dispose();
        CollectionAssert.AreEqual(new List<string>(), first.Violations);
        CollectionAssert.AreEqual(new List<string>(), second.Violations);
    }

    [TestMethod]
    [Timeout(30000)]
    [DataRow(false)]
    [DataRow(true)]
    public void AStopHandlerThatFailsDoesNotEndTheApp(bool automatic)
    {
        using var notified = new ManualResetEventSlim();
        var client = new FakeCaptureClient
        {
            PacketsRemaining = 1,
            SignalOnStart = true,
            ReleaseBufferFailure = new COMException("device invalidated"),
        };
        bool found = false;
        var capture = new ProcessLoopbackWaveCapture(795, automatic ? 0 : -1, null,
            new FakeLoopbackEnvironment
            {
                // The game is found once.
                Detect = _ => found ? null : new GameAudioCandidate { ProcessId = 795, DisplayName = "game" },
                ActivateHandler = _ =>
                {
                    found = true;
                    return client;
                },
            },
            500, ShortJoinMilliseconds);
        void Fail()
        {
            notified.Set();
            throw new InvalidOperationException("handler failed");
        }

        capture.RecordingStopped += (_, _) => Fail();
        capture.SourceChanged += (_, e) =>
        {
            if (e.ProcessId == 0 && !notified.IsSet)
            {
                Fail();
            }
        };

        capture.StartRecording();
        Assert.IsTrue(notified.Wait(Watchdog));
        Assert.IsTrue(client.Disposed.Wait(Watchdog));
        capture.Dispose();
    }

    private static List<Exception> RaceStopAndDispose(ProcessLoopbackWaveCapture capture) =>
        Race(capture.StopRecording, capture.Dispose);

    /// <summary>
    /// Runs both on threads of their own, let go at the same moment, and returns
    /// what they threw.
    /// </summary>
    private static List<Exception> Race(Action first, Action second)
    {
        var failures = new List<Exception>();
        using var barrier = new Barrier(2);
        Thread Launch(Action action)
        {
            var thread = new Thread(() =>
            {
                barrier.SignalAndWait();
                try { action(); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            })
            { IsBackground = true };
            thread.Start();
            return thread;
        }

        Thread one = Launch(first);
        Thread other = Launch(second);
        Assert.IsTrue(one.Join(Watchdog) && other.Join(Watchdog),
            "Both must return.");
        return failures;
    }

    private static void AssertNoFailures(List<Exception> failures, string context)
    {
        Assert.AreEqual(0, failures.Count,
            $"{context}: {string.Join(" | ", failures)}");
    }

    private static GameAudioCandidate Candidate(int processId) => new()
    {
        ProcessId = processId,
        DisplayName = $"Game {processId}",
        Evidence = GameDetectionEvidence.WindowsGameRecord,
    };

    private sealed class NotificationRecorder
    {
        private int retired;
        private int afterRetirement;
        private int recordingStopped;

        public NotificationRecorder(ProcessLoopbackWaveCapture capture)
        {
            capture.SourceChanged += (_, _) => Count();
            capture.DataAvailable += (_, _) => Count();
            capture.RecordingStopped += (_, _) =>
            {
                Interlocked.Increment(ref recordingStopped);
                Count();
            };
        }

        public int AfterRetirement => Volatile.Read(ref afterRetirement);
        public int RecordingStoppedCount => Volatile.Read(ref recordingStopped);

        public void MarkRetired() => Volatile.Write(ref retired, 1);

        private void Count()
        {
            if (Volatile.Read(ref retired) != 0)
            {
                Interlocked.Increment(ref afterRetirement);
            }
        }
    }

    private sealed class FakeLoopbackEnvironment : IProcessLoopbackEnvironment
    {
        private int activations;

        public Func<int, GameAudioCandidate> Detect { get; init; }
        public Func<int, IProcessLoopbackCaptureClient> ActivateHandler { get; init; }
        public int ActivationCount => Volatile.Read(ref activations);

        public IProcessLoopbackCaptureClient Activate(int processId,
            WaveFormat waveFormat, IntPtr captureEventHandle)
        {
            Interlocked.Increment(ref activations);
            IProcessLoopbackCaptureClient client = ActivateHandler(processId);
            if (client is FakeCaptureClient fake)
            {
                fake.EventHandle = captureEventHandle;
            }
            return client;
        }

        public bool TryDetectGame(int currentProcessId,
            out GameAudioCandidate candidate)
        {
            candidate = Detect?.Invoke(currentProcessId);
            return candidate != null;
        }

        public int ResolveFallbackProcessId(AudioHapticsProfileSettings settings) => 0;

        public bool IsProcessAlive(int processId) => true;

        public string DescribeProcess(int processId) => $"fake {processId}";
    }

    /// <summary>
    /// Stands in for NAudio's AudioClient/AudioCaptureClient pair. It plays
    /// WASAPI's part by signalling the session's capture event on Start, and
    /// records every call that arrives after Dispose instead of crashing, so
    /// a use-after-retire is a visible assertion failure.
    /// </summary>
    private sealed class FakeCaptureClient : IProcessLoopbackCaptureClient
    {
        private const int FramesPerPacket = 4;
        private readonly object gate = new();
        private bool disposed;
        private int remaining;
        private IntPtr buffer;
        private int startCount;
        private int disposeCount;
        private int releaseBufferCount;

        public IntPtr EventHandle { get; set; }
        public int PacketsRemaining { init => remaining = value; }
        public bool SignalOnStart { get; init; }
        public Action OnStart { get; init; }
        public bool BlockInGetBuffer { get; init; }
        public Exception ReleaseBufferFailure { get; init; }
        public ManualResetEventSlim GetBufferEntered { get; } = new();
        public ManualResetEventSlim ReleaseGetBuffer { get; } = new();
        public ManualResetEventSlim Disposed { get; } = new();
        public List<string> Violations { get; } = new();
        public int StartCount => Volatile.Read(ref startCount);
        public int DisposeCount => Volatile.Read(ref disposeCount);
        public int ReleaseBufferCount => Volatile.Read(ref releaseBufferCount);

        public void UseBuffer(byte marker)
        {
            int bytes = FramesPerPacket * 4;
            buffer = Marshal.AllocHGlobal(bytes);
            for (int i = 0; i < bytes; i++)
            {
                Marshal.WriteByte(buffer, i, marker);
            }
        }

        public void FreeBuffer()
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
            }
        }

        public void Start()
        {
            Check(nameof(Start));
            Interlocked.Increment(ref startCount);
            OnStart?.Invoke();
            if (SignalOnStart)
            {
                SetEvent(EventHandle);
            }
        }

        public void Stop() => Check(nameof(Stop));

        public int GetNextPacketSize()
        {
            Check(nameof(GetNextPacketSize));
            return Volatile.Read(ref remaining) > 0 ? FramesPerPacket : 0;
        }

        public IntPtr GetBuffer(out int framesAvailable,
            out AudioClientBufferFlags flags)
        {
            Check(nameof(GetBuffer));
            GetBufferEntered.Set();
            if (BlockInGetBuffer)
            {
                ReleaseGetBuffer.Wait(TimeSpan.FromSeconds(20));
                Check(nameof(GetBuffer) + " (after release)");
            }
            Interlocked.Decrement(ref remaining);
            framesAvailable = FramesPerPacket;
            flags = buffer == IntPtr.Zero ? AudioClientBufferFlags.Silent :
                (AudioClientBufferFlags)0;
            return buffer;
        }

        public void ReleaseBuffer(int framesAvailable)
        {
            Check(nameof(ReleaseBuffer));
            Interlocked.Increment(ref releaseBufferCount);
            if (ReleaseBufferFailure != null)
            {
                throw ReleaseBufferFailure;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    Violations.Add("Dispose called twice");
                }
                disposed = true;
            }
            Interlocked.Increment(ref disposeCount);
            Disposed.Set();
        }

        private void Check(string operation)
        {
            lock (gate)
            {
                if (disposed)
                {
                    Violations.Add(operation + " after Dispose");
                }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(IntPtr eventHandle);
    }
}
