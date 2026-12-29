using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4Windows
{
    /// <summary>
    /// Presents Windows process-loopback capture as an NAudio IWaveIn source so
    /// the existing low-latency controller speaker pipelines can consume one
    /// application without also capturing the rest of the system mix.
    /// </summary>
    internal sealed class ProcessLoopbackWaveCapture : IWaveIn
    {
        public const string EndpointPrefix = "DS4Windows:AudioHapticsApp:";
        public const string AutomaticEndpointPrefix =
            "DS4Windows:AudioHapticsAuto:";
        private readonly int fixedProcessId;
        private readonly int automaticSlot;
        private readonly AudioHapticsProfileSettings automaticSettings;
        private readonly IProcessLoopbackEnvironment environment;
        private readonly int detectionIntervalMilliseconds;
        private readonly int retirementJoinMilliseconds;
        private readonly object sessionLock = new();
        private readonly object stopLock = new();
        private readonly ManualResetEvent stopped = new(false);
        private readonly LastUserCleanup stoppedCleanup;
        private int stoppedReleased;
        private ProcessCaptureSession session;
        private Thread monitorThread;
        private int currentProcessId;
        private string currentSourceDisplayName = string.Empty;
        private int started;
        private int disposed;

        public ProcessLoopbackWaveCapture(int processId)
            : this(processId, -1, null, new SystemProcessLoopbackEnvironment())
        {
        }

        /// <param name="processId">The application to capture, when
        /// <paramref name="automaticSlot"/> is negative.</param>
        /// <param name="automaticSlot">The controller slot whose game is looked
        /// for, or -1.</param>
        /// <param name="retirementJoinMilliseconds">How long stopping waits for
        /// each thread.</param>
        internal ProcessLoopbackWaveCapture(int processId, int automaticSlot,
            AudioHapticsProfileSettings settings,
            IProcessLoopbackEnvironment environment,
            int detectionIntervalMilliseconds = 500,
            int retirementJoinMilliseconds = 1200)
        {
            if (automaticSlot >= Global.TEST_PROFILE_ITEM_COUNT)
            {
                throw new ArgumentOutOfRangeException(nameof(automaticSlot));
            }

            if (automaticSlot < 0 && processId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(processId));
            }

            fixedProcessId = processId;
            this.automaticSlot = automaticSlot;
            automaticSettings = (settings ??
                new AudioHapticsProfileSettings()).Clone();
            this.environment = environment;
            this.detectionIntervalMilliseconds = detectionIntervalMilliseconds;
            this.retirementJoinMilliseconds = retirementJoinMilliseconds;
            WaveFormat = new WaveFormat(CaptureSampleRate, 16, 2);
            stoppedCleanup = new LastUserCleanup(stopped.Dispose);
        }

        /// <summary>
        /// 48 kHz, the rate of the DualSense's own audio endpoint and of almost
        /// every Windows mix. At 44.1 kHz the wired speaker lane, which copies
        /// frames 1:1 into the controller's 48 kHz endpoint, played app audio
        /// about 9 % fast and high-pitched; AutoConvertPcm below makes Windows
        /// do the conversion for every consumer.
        /// </summary>
        internal const int CaptureSampleRate = 48000;

        public WaveFormat WaveFormat { get; set; }
        // Process-loopback activation is a virtual render endpoint. Windows'
        // reference implementation explicitly asks the audio engine to
        // convert the selected app's native mix into our fixed PCM format.
        // Omitting these flags made 48 kHz float apps sound harsh and
        // time-warped when streamed through the controller.
        internal const AudioClientStreamFlags CaptureStreamFlags =
            AudioClientStreamFlags.Loopback |
            AudioClientStreamFlags.EventCallback |
            AudioClientStreamFlags.AutoConvertPcm |
            AudioClientStreamFlags.SrcDefaultQuality;
        public int CurrentProcessId => Volatile.Read(ref currentProcessId);
        internal Thread MonitorThread => monitorThread;
        public string CurrentSourceDisplayName
        {
            get
            {
                lock (sessionLock) return currentSourceDisplayName;
            }
        }
        public event EventHandler<WaveInEventArgs> DataAvailable;
        public event EventHandler<StoppedEventArgs> RecordingStopped;
        public event EventHandler<ProcessAudioSourceChangedEventArgs>
            SourceChanged;

        public static ProcessLoopbackWaveCapture CreateAutomatic(int slot) =>
            new(0, slot >= 0 ? slot : throw new ArgumentOutOfRangeException(nameof(slot)),
                Global.store.audioHapticsSettings[slot],
                new SystemProcessLoopbackEnvironment());

        public void StartRecording()
        {
            if (Volatile.Read(ref disposed) != 0 ||
                Interlocked.Exchange(ref started, 1) != 0)
            {
                return;
            }

            if (automaticSlot >= 0)
            {
                monitorThread = new Thread(AutomaticMonitorLoop)
                {
                    IsBackground = true,
                    Name = $"DS4W automatic game audio {automaticSlot + 1}",
                    Priority = ThreadPriority.AboveNormal,
                };
                stoppedCleanup.AddUser();
                try
                {
                    monitorThread.Start();
                }
                catch
                {
                    stoppedCleanup.Release();
                    throw;
                }
            }
            else
            {
                SwitchToProcess(fixedProcessId,
                    environment.DescribeProcess(fixedProcessId), "selected app");
            }
        }

        public void StopRecording()
        {
            // Together: a Dispose on another thread returns early from here and
            // frees the event.
            lock (stopLock)
            {
                if (disposed != 0)
                {
                    return;
                }

                Volatile.Write(ref disposed, 1);
                stopped.Set();
            }

            ProcessCaptureSession oldSession;
            lock (sessionLock)
            {
                oldSession = session;
                session = null;
                currentProcessId = 0;
            }
            oldSession?.Dispose();
            if (automaticSlot >= 0)
            {
                SourceChanged?.Invoke(this,
                    new ProcessAudioSourceChangedEventArgs(0,
                        "Waiting for a detected game", "waiting"));
            }
            if (monitorThread?.IsAlive == true &&
                !ReferenceEquals(Thread.CurrentThread, monitorThread))
            {
                monitorThread.Join(retirementJoinMilliseconds);
            }
        }

        public void Dispose()
        {
            StopRecording();
            // The monitor thread can outlast StopRecording's bounded wait and
            // still wait on this event; the last of the two disposes it.
            if (Interlocked.Exchange(ref stoppedReleased, 1) == 0)
            {
                stoppedCleanup.Release();
            }
        }

        public static string BuildEndpointId(int processId) =>
            $"{EndpointPrefix}{processId}";

        public static string BuildAutomaticEndpointId(int slot) =>
            $"{AutomaticEndpointPrefix}{slot}";

        public static bool IsProcessEndpointId(string endpointId) =>
            endpointId?.StartsWith(EndpointPrefix,
                StringComparison.Ordinal) == true ||
            IsAutomaticEndpointId(endpointId);

        public static bool IsAutomaticEndpointId(string endpointId) =>
            endpointId?.StartsWith(AutomaticEndpointPrefix,
                StringComparison.Ordinal) == true;

        public static bool TryParseAutomaticEndpointId(string endpointId,
            out int slot)
        {
            slot = -1;
            return IsAutomaticEndpointId(endpointId) &&
                int.TryParse(endpointId.Substring(
                    AutomaticEndpointPrefix.Length), out slot) &&
                slot >= 0 && slot < Global.TEST_PROFILE_ITEM_COUNT;
        }

        public static bool TryParseEndpointId(string endpointId,
            out int processId)
        {
            processId = 0;
            return endpointId?.StartsWith(EndpointPrefix,
                    StringComparison.Ordinal) == true &&
                int.TryParse(endpointId.Substring(EndpointPrefix.Length),
                    out processId) && processId > 0;
        }

        public static int ResolveProcessId(
            AudioHapticsProfileSettings settings)
        {
            if (settings == null)
            {
                return 0;
            }

            string targetName = !string.IsNullOrWhiteSpace(settings.ExecutableName)
                ? settings.ExecutableName
                : string.IsNullOrWhiteSpace(settings.ProcessPath)
                    ? null
                    : Path.GetFileNameWithoutExtension(settings.ProcessPath);

            if (settings.ProcessId > 0)
            {
                try
                {
                    using Process process = Process.GetProcessById(
                        settings.ProcessId);
                    // A saved PID can belong to another program after a reboot;
                    // its audio was captured under the game's name.
                    if (!process.HasExited && (targetName == null ||
                        string.Equals(process.ProcessName, targetName,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        return process.Id;
                    }
                }
                catch { }
            }

            // Nothing to match by: the scan below could never succeed, and it
            // ran several times a second on the haptics writer and the
            // automatic-detection monitors.
            if (targetName == null)
            {
                return 0;
            }

            foreach (Process process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        // The name comes with the snapshot and never throws.
                        // MainModule is read only for a candidate: for every
                        // process it cost tens of ms and an exception per
                        // protected process each scan, and for an elevated
                        // game it threw before the name was ever compared.
                        if (!string.Equals(process.ProcessName, targetName,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(settings.ProcessPath))
                        {
                            return process.Id;
                        }

                        string path;
                        try
                        {
                            path = process.MainModule?.FileName;
                        }
                        catch
                        {
                            // Elevated or protected: the name match stands.
                            return process.Id;
                        }

                        if (path == null || string.Equals(path,
                                settings.ProcessPath,
                                StringComparison.OrdinalIgnoreCase) ||
                            !string.IsNullOrWhiteSpace(settings.ExecutableName))
                        {
                            return process.Id;
                        }
                    }
                    catch { }
                }
            }

            return 0;
        }

        private void AutomaticMonitorLoop()
        {
            int proposedProcessId = 0;
            int proposedCount = 0;
            int misses = 0;
            // A game that refuses capture (a protected process, or a Windows
            // build without per-process loopback) used to be retried and
            // logged as a warning on every 500 ms scan for as long as it ran.
            // Now it is reported once and retried with a growing delay.
            int failedProcessId = 0;
            int failedAttempts = 0;
            long retryAfterTicks = 0;
            try
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    int current = CurrentProcessId;
                    GameAudioCandidate candidate = null;
                    bool detected = environment.TryDetectGame(current,
                        out candidate);
                    if (!detected && current == 0)
                    {
                        int fallback = environment.ResolveFallbackProcessId(automaticSettings);
                        if (fallback > 0)
                        {
                            candidate = new GameAudioCandidate
                            {
                                ProcessId = fallback,
                                DisplayName = environment.DescribeProcess(fallback),
                                Evidence = GameDetectionEvidence.None,
                            };
                            detected = true;
                        }
                    }

                    if (detected && candidate.ProcessId == current)
                    {
                        proposedProcessId = 0;
                        proposedCount = 0;
                        misses = 0;
                    }
                    else if (detected)
                    {
                        misses = 0;
                        if (candidate.ProcessId == proposedProcessId)
                        {
                            proposedCount++;
                        }
                        else
                        {
                            proposedProcessId = candidate.ProcessId;
                            proposedCount = 1;
                        }
                        // Acquire the first game immediately. Require two
                        // consistent scans before changing an active stream.
                        if ((current == 0 || proposedCount >= 2) &&
                            (candidate.ProcessId != failedProcessId ||
                                Environment.TickCount64 >= retryAfterTicks))
                        {
                            try
                            {
                                SwitchToProcess(candidate.ProcessId,
                                    candidate.DisplayName,
                                    candidate.EvidenceDescription);
                                failedProcessId = 0;
                                failedAttempts = 0;
                            }
                            catch (Exception exception)
                            {
                                if (Volatile.Read(ref disposed) != 0)
                                {
                                    break;
                                }

                                if (candidate.ProcessId != failedProcessId)
                                {
                                    failedProcessId = candidate.ProcessId;
                                    failedAttempts = 0;
                                    AppLogger.LogToGui(
                                        $"Automatic game audio could not attach to '{candidate.DisplayName}': {exception.Message}",
                                        true);
                                }

                                failedAttempts++;
                                // 5 s, 10 s, 20 s ... capped at 5 minutes.
                                long delayMs = Math.Min(300_000L,
                                    5_000L << Math.Min(failedAttempts - 1, 6));
                                retryAfterTicks = Environment.TickCount64 + delayMs;
                            }
                            proposedProcessId = 0;
                            proposedCount = 0;
                        }
                    }
                    else if (current > 0 && ++misses >= 10 &&
                        !environment.IsProcessAlive(current))
                    {
                        ClearCurrentSession();
                        misses = 0;
                    }

                    if (stopped.WaitOne(detectionIntervalMilliseconds)) break;
                }
            }
            catch (Exception exception)
            {
                // Dispose waits only 1.2 s for this thread, so a slow
                // detection pass can fail afterwards. The old "when (not
                // disposed)" filter let that exception escape the thread and
                // end the whole process; after Dispose it is expected teardown
                // and is dropped.
                if (Volatile.Read(ref disposed) == 0)
                {
                    Contain(() => RecordingStopped?.Invoke(this,
                        new StoppedEventArgs(exception)));
                }
            }
            finally
            {
                stoppedCleanup.Release();
            }
        }

        // For what is announced from a thread of this class: an exception that
        // escapes there ends the app.
        private static void Contain(Action notify)
        {
            try
            {
                notify();
            }
            catch (Exception failure)
            {
                AppLogger.LogToGui(
                    $"App audio stopped, and stopping what used it failed: {failure.Message}",
                    true);
            }
        }

        private void SwitchToProcess(int processId, string displayName,
            string evidence)
        {
            if (processId <= 0 || processId == CurrentProcessId ||
                Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            ProcessCaptureSession replacement = null;
            replacement = new ProcessCaptureSession(processId, WaveFormat,
                environment, retirementJoinMilliseconds,
                (buffer, count) => OnSessionData(replacement, buffer, count),
                (_, exception) => OnSessionStopped(replacement, exception));
            ProcessCaptureSession oldSession;
            int oldProcessId;
            string oldDisplayName;
            lock (sessionLock)
            {
                if (Volatile.Read(ref disposed) != 0)
                {
                    replacement.Dispose();
                    return;
                }
                oldSession = session;
                oldProcessId = currentProcessId;
                oldDisplayName = currentSourceDisplayName;
                session = replacement;
                currentProcessId = processId;
                currentSourceDisplayName = string.IsNullOrWhiteSpace(
                    displayName) ? environment.DescribeProcess(processId) : displayName;
            }
            bool running;
            try
            {
                running = replacement.Start();
            }
            catch
            {
                bool restored = false;
                lock (sessionLock)
                {
                    if (ReferenceEquals(session, replacement))
                    {
                        session = oldSession;
                        currentProcessId = oldProcessId;
                        currentSourceDisplayName = oldDisplayName;
                        restored = true;
                    }
                }
                replacement.Dispose();
                if (!restored)
                {
                    // Stopped meanwhile: only this method still knows it.
                    oldSession?.Dispose();
                }
                throw;
            }
            oldSession?.Dispose();
            if (!running || Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            string selector = automaticSlot >= 0 ?
                "Automatic game audio" : "App audio";
            AppLogger.LogToGui(
                $"{selector} selected '{CurrentSourceDisplayName}' " +
                $"(process {processId}, {evidence}).", false);
            SourceChanged?.Invoke(this,
                new ProcessAudioSourceChangedEventArgs(processId,
                    CurrentSourceDisplayName, evidence));
        }

        private void ClearCurrentSession()
        {
            ProcessCaptureSession oldSession;
            lock (sessionLock)
            {
                oldSession = session;
                session = null;
                currentProcessId = 0;
                currentSourceDisplayName = string.Empty;
            }
            oldSession?.Dispose();
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            SourceChanged?.Invoke(this,
                new ProcessAudioSourceChangedEventArgs(0,
                    "Waiting for a detected game", "waiting"));
        }

        private void OnSessionData(ProcessCaptureSession source,
            byte[] buffer, int byteCount)
        {
            if (ReferenceEquals(session, source))
            {
                DataAvailable?.Invoke(this,
                    new WaveInEventArgs(buffer, byteCount));
            }
        }

        private void OnSessionStopped(ProcessCaptureSession source,
            Exception exception)
        {
            if (Volatile.Read(ref disposed) != 0) return;
            bool wasCurrent = false;
            lock (sessionLock)
            {
                if (ReferenceEquals(session, source))
                {
                    session = null;
                    currentProcessId = 0;
                    currentSourceDisplayName = string.Empty;
                    wasCurrent = true;
                }
            }
            source?.Dispose();
            if (wasCurrent && automaticSlot >= 0)
            {
                SourceChanged?.Invoke(this,
                    new ProcessAudioSourceChangedEventArgs(0,
                        "Waiting for a detected game", "waiting"));
            }
            else if (wasCurrent)
            {
                RecordingStopped?.Invoke(this,
                    new StoppedEventArgs(exception));
            }
        }

        internal sealed class ProcessCaptureSession : IDisposable
        {
            private readonly IProcessLoopbackCaptureClient client;
            private readonly EventWaitHandle captureEvent = new(false,
                EventResetMode.AutoReset);
            private readonly ManualResetEvent stopped = new(false);
            private readonly Thread captureThread;
            private readonly LastUserCleanup cleanup;
            private readonly object startLock = new();
            private readonly WaveFormat waveFormat;
            private readonly int retirementJoinMilliseconds;
            private readonly Action<byte[], int> dataAvailable;
            private readonly Action<int, Exception> recordingStopped;
            private byte[] scratch = Array.Empty<byte>();
            private int disposed;

            public ProcessCaptureSession(int processId, WaveFormat waveFormat,
                IProcessLoopbackEnvironment environment,
                int retirementJoinMilliseconds,
                Action<byte[], int> dataAvailable,
                Action<int, Exception> recordingStopped)
            {
                ProcessId = processId;
                this.waveFormat = waveFormat;
                this.retirementJoinMilliseconds = retirementJoinMilliseconds;
                this.dataAvailable = dataAvailable;
                this.recordingStopped = recordingStopped;
                try
                {
                    client = environment.Activate(processId, waveFormat,
                        captureEvent.SafeWaitHandle.DangerousGetHandle());
                }
                catch
                {
                    captureEvent.Dispose();
                    stopped.Dispose();
                    throw;
                }
                cleanup = new LastUserCleanup(ReleaseResources);
                captureThread = new Thread(CaptureLoop)
                {
                    IsBackground = true,
                    Name = $"DS4W app audio capture {processId}",
                    Priority = ThreadPriority.Highest,
                };
            }

            public int ProcessId { get; }

            /// <returns>False when it was disposed first. Nothing has started
            /// then.</returns>
            public bool Start()
            {
                lock (startLock)
                {
                    if (disposed != 0)
                    {
                        return false;
                    }

                    cleanup.AddUser();
                    try
                    {
                        captureThread.Start();
                    }
                    catch
                    {
                        cleanup.Release();
                        throw;
                    }
                    client.Start();
                    return true;
                }
            }

            private void CaptureLoop()
            {
                Exception stoppedWith = null;
                WaitHandle[] waits = { stopped, captureEvent };
                try
                {
                    while (Volatile.Read(ref disposed) == 0)
                    {
                        int signaled = WaitHandle.WaitAny(waits, 1000);
                        if (signaled == 0) break;
                        if (signaled == 1) DrainCapture();
                    }
                }
                catch (Exception exception)
                {
                    // Same rule as the monitor loop: an exception after
                    // Dispose must not escape the thread and end the app.
                    if (Volatile.Read(ref disposed) == 0)
                    {
                        stoppedWith = exception;
                    }
                }
                finally
                {
                    try
                    {
                        if (Volatile.Read(ref disposed) == 0)
                        {
                            Contain(() => recordingStopped?.Invoke(
                                ProcessId, stoppedWith));
                        }
                    }
                    finally
                    {
                        cleanup.Release();
                    }
                }
            }

            private void DrainCapture()
            {
                while (Volatile.Read(ref disposed) == 0)
                {
                    int nextFrames = client.GetNextPacketSize();
                    if (nextFrames <= 0) return;
                    IntPtr buffer = client.GetBuffer(
                        out int framesAvailable,
                        out AudioClientBufferFlags flags);
                    try
                    {
                        int byteCount = checked(framesAvailable *
                            waveFormat.BlockAlign);
                        if (scratch.Length < byteCount)
                            scratch = new byte[byteCount];
                        if ((flags & AudioClientBufferFlags.Silent) != 0 ||
                            buffer == IntPtr.Zero)
                            Array.Clear(scratch, 0, byteCount);
                        else
                            Marshal.Copy(buffer, scratch, 0, byteCount);
                        dataAvailable?.Invoke(scratch, byteCount);
                    }
                    finally
                    {
                        client.ReleaseBuffer(framesAvailable);
                    }
                }
            }

            public void Dispose()
            {
                lock (startLock)
                {
                    if (disposed != 0) return;
                    Volatile.Write(ref disposed, 1);
                    stopped.Set();
                    try { client.Stop(); } catch { }
                }
                captureEvent.Set();
                if (captureThread.IsAlive &&
                    !ReferenceEquals(Thread.CurrentThread, captureThread))
                    captureThread.Join(retirementJoinMilliseconds);
                // A callback that waits for the lock its caller of Dispose
                // holds outlasts the join. Freeing the capture client then
                // would pull it away from the ReleaseBuffer call that follows,
                // so the capture thread frees everything when it is the last.
                cleanup.Release();
            }

            private void ReleaseResources()
            {
                client.Dispose();
                captureEvent.Dispose();
                stopped.Dispose();
            }
        }
    }

    internal sealed class ProcessAudioSourceChangedEventArgs : EventArgs
    {
        public ProcessAudioSourceChangedEventArgs(int processId,
            string displayName, string evidence)
        {
            ProcessId = processId;
            DisplayName = displayName ?? string.Empty;
            Evidence = evidence ?? string.Empty;
        }

        public int ProcessId { get; }
        public string DisplayName { get; }
        public string Evidence { get; }
    }
}
