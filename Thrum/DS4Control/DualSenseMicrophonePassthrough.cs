using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DS4Windows
{
    /// <summary>One open microphone and the device it plays to.</summary>
    internal sealed class MicrophonePassthroughSession
    {
        public MicrophonePassthroughSession(IWaveIn capture, IWavePlayer output,
            BufferedWaveProvider provider, string description)
        {
            Capture = capture;
            Output = output;
            Provider = provider;
            Description = description;
        }

        public IWaveIn Capture { get; }
        public IWavePlayer Output { get; }
        public BufferedWaveProvider Provider { get; }
        public string Description { get; }

        /// <summary>Waits for the capture and playback threads, so no lock
        /// that their callbacks take may be held here.</summary>
        public void Close()
        {
            try { Capture.StopRecording(); } catch { }
            try { Capture.Dispose(); } catch { }
            try { Output.Stop(); } catch { }
            try { Output.Dispose(); } catch { }
        }
    }

    public sealed class DualSenseMicrophonePassthrough : IDisposable
    {
        internal delegate MicrophonePassthroughSession SessionOpener(
            string captureEndpointId, string outputEndpointId, int attempt,
            out bool microphoneMissing);

        // Serializes starts and stops, so the old devices are closed before
        // new ones open. Never taken by a capture callback.
        private readonly object lifecycleGate = new object();
        // Guards the fields below; the capture callback takes it.
        private readonly object syncRoot = new object();
        private readonly SessionOpener openSession;
        private MicrophonePassthroughSession session;
        private string captureEndpointId = string.Empty;
        private string outputEndpointId = string.Empty;
        private byte volume;
        // Set while the controller's microphone is not there; the timer looks
        // for it again.
        private long missingSince = -1;
        private int attempts;
        private Timer retryTimer;

        public DualSenseMicrophonePassthrough() : this(OpenSession)
        {
        }

        internal DualSenseMicrophonePassthrough(SessionOpener openSession)
        {
            this.openSession = openSession;
        }

        public bool IsRunning
        {
            get
            {
                lock (syncRoot)
                {
                    return session != null;
                }
            }
        }

        public bool IsRunningFor(string requestedCaptureEndpointId,
            string requestedOutputEndpointId)
        {
            lock (syncRoot)
            {
                return session != null && IsRequested(requestedCaptureEndpointId,
                    requestedOutputEndpointId);
            }
        }

        internal ControllerRuntimeLaneState GetStatus(
            string requestedCaptureEndpointId, string requestedOutputEndpointId)
        {
            lock (syncRoot)
            {
                if (!IsRequested(requestedCaptureEndpointId,
                        requestedOutputEndpointId))
                {
                    return ControllerRuntimeLaneState.Unavailable;
                }

                if (session != null)
                {
                    return ControllerRuntimeLaneState.Ready;
                }

                return missingSince >= 0
                    ? ControllerAudioEndpointSelector.WaitingState(
                        Environment.TickCount64 - missingSince)
                    : ControllerRuntimeLaneState.Unavailable;
            }
        }

        private bool IsRequested(string requestedCaptureEndpointId,
            string requestedOutputEndpointId) =>
            string.Equals(captureEndpointId, requestedCaptureEndpointId ?? string.Empty,
                StringComparison.Ordinal) &&
            string.Equals(outputEndpointId, requestedOutputEndpointId ?? string.Empty,
                StringComparison.Ordinal);

        public void Start(byte microphoneVolume, string requestedCaptureEndpointId, string requestedOutputEndpointId)
        {
            lock (lifecycleGate)
            {
                lock (syncRoot)
                {
                    volume = microphoneVolume;
                    if ((session != null || missingSince >= 0) &&
                        IsRequested(requestedCaptureEndpointId,
                            requestedOutputEndpointId))
                    {
                        return;
                    }
                }

                StopLocked();
                lock (syncRoot)
                {
                    captureEndpointId = requestedCaptureEndpointId ?? string.Empty;
                    outputEndpointId = requestedOutputEndpointId ?? string.Empty;
                }

                Open();
            }
        }

        // Caller holds lifecycleGate, not syncRoot: opening an audio device can
        // take long, and the status is read from the user interface.
        private void Open()
        {
            MicrophonePassthroughSession opened = null;
            try
            {
                opened = openSession(captureEndpointId, outputEndpointId,
                    attempts++, out bool microphoneMissing);
                if (opened == null)
                {
                    if (microphoneMissing)
                    {
                        WaitForMicrophone();
                    }
                    else
                    {
                        lock (syncRoot)
                        {
                            missingSince = -1;
                        }
                    }

                    return;
                }

                opened.Capture.DataAvailable += Capture_DataAvailable;
                opened.Capture.RecordingStopped += Capture_RecordingStopped;
                lock (syncRoot)
                {
                    session = opened;
                    missingSince = -1;
                    attempts = 0;
                }

                opened.Output.Play();
                opened.Capture.StartRecording();
                AppLogger.LogToGui($"DualSense microphone passthrough started: {opened.Description}", false);
            }
            catch (Exception ex)
            {
                // A first start that fails is reported and left alone. While
                // reconnecting, the device can still be coming back.
                bool reconnecting;
                lock (syncRoot)
                {
                    reconnecting = missingSince >= 0;
                }

                CloseSession(opened);
                if (!reconnecting || attempts == 1)
                {
                    AppLogger.LogToGui($"DualSense microphone passthrough failed to start: {ex.Message}", true);
                }

                if (reconnecting)
                {
                    WaitForMicrophone();
                }
            }
        }

        private void WaitForMicrophone()
        {
            long waited;
            lock (syncRoot)
            {
                long now = Environment.TickCount64;
                if (missingSince < 0)
                {
                    missingSince = now;
                }

                waited = now - missingSince;
            }

            retryTimer ??= new Timer(_ => Retry(), null, Timeout.Infinite,
                Timeout.Infinite);
            retryTimer.Change(ControllerAudioEndpointSelector.
                RetryDelayMilliseconds(waited), Timeout.Infinite);
        }

        private void Retry()
        {
            try
            {
                lock (lifecycleGate)
                {
                    MicrophonePassthroughSession stopped;
                    lock (syncRoot)
                    {
                        if (missingSince < 0)
                        {
                            return;
                        }

                        stopped = session;
                    }

                    CloseSession(stopped);
                    Open();
                }
            }
            catch (Exception ex)
            {
                // Nothing above a timer callback catches this.
                AppLogger.LogToGui($"DualSense microphone passthrough failed to start: {ex.Message}", true);
            }
        }

        public void Stop()
        {
            lock (lifecycleGate)
            {
                StopLocked();
            }
        }

        private void StopLocked()
        {
            retryTimer?.Dispose();
            retryTimer = null;
            MicrophonePassthroughSession old;
            lock (syncRoot)
            {
                old = session;
                captureEndpointId = string.Empty;
                outputEndpointId = string.Empty;
                missingSince = -1;
                attempts = 0;
            }

            CloseSession(old);
        }

        // Detach under the lock, close outside it. Closing waits for the
        // capture thread, and that thread can be waiting for syncRoot in
        // Capture_DataAvailable: closing with the lock held hung both, and
        // with them the profile change that asked for the stop.
        private void CloseSession(MicrophonePassthroughSession old)
        {
            if (old == null)
            {
                return;
            }

            lock (syncRoot)
            {
                if (ReferenceEquals(session, old))
                {
                    session = null;
                }
            }

            old.Capture.DataAvailable -= Capture_DataAvailable;
            old.Capture.RecordingStopped -= Capture_RecordingStopped;
            old.Close();
        }

        public void Dispose()
        {
            Stop();
        }

        private void Capture_DataAvailable(object sender, WaveInEventArgs e)
        {
            lock (syncRoot)
            {
                // A buffer that waited for the lock can belong to a microphone
                // that was replaced meanwhile, in another format.
                if (session == null || !ReferenceEquals(sender, session.Capture))
                {
                    return;
                }

                if (volume >= 250)
                {
                    session.Provider.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    return;
                }

                byte[] adjusted = new byte[e.BytesRecorded];
                Buffer.BlockCopy(e.Buffer, 0, adjusted, 0, e.BytesRecorded);
                ApplyVolume(adjusted, e.BytesRecorded, session.Capture.WaveFormat, volume / 255.0f);
                session.Provider.AddSamples(adjusted, 0, adjusted.Length);
            }
        }

        private void Capture_RecordingStopped(object sender, StoppedEventArgs e)
        {
            lock (syncRoot)
            {
                if (session == null || !ReferenceEquals(sender, session.Capture))
                {
                    return;
                }

                // Unplugged, or the audio service restarted. The passthrough
                // used to stay dead while its status read ready.
                missingSince = Environment.TickCount64;
            }

            if (e.Exception != null)
            {
                AppLogger.LogToGui($"The controller microphone stopped ({e.Exception.Message}). Thrum reconnects when it is available again.", true);
            }

            // The capture thread raises this and is joined when the capture
            // closes, so reopen from another thread.
            Task.Run(Retry);
        }

        private static MicrophonePassthroughSession OpenSession(
            string requestedCaptureEndpointId, string requestedOutputEndpointId,
            int attempt, out bool microphoneMissing)
        {
            microphoneMissing = false;
            MMDevice micEndpoint = FindMicrophoneEndpoint(
                requestedCaptureEndpointId, attempt);
            if (micEndpoint == null)
            {
                microphoneMissing = true;
                if (attempt == 0)
                {
                    AppLogger.LogToGui("DualSense microphone passthrough could not find a controller microphone endpoint. Thrum keeps looking for it.", true);
                }

                return null;
            }

            MMDevice targetEndpoint = FindRenderEndpoint(requestedOutputEndpointId);
            if (targetEndpoint == null)
            {
                AppLogger.LogToGui("DualSense microphone passthrough needs a virtual audio render endpoint, such as VB-CABLE Input or Voicemeeter Input.", true);
                return null;
            }

            var capture = new WasapiCapture(micEndpoint);
            WasapiOut output = null;
            try
            {
                var provider = new BufferedWaveProvider(capture.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(250),
                    DiscardOnBufferOverflow = true,
                };

                output = new WasapiOut(targetEndpoint, AudioClientShareMode.Shared, true, 40);
                output.Init(provider);
                return new MicrophonePassthroughSession(capture, output, provider,
                    $"{micEndpoint.FriendlyName} -> {targetEndpoint.FriendlyName}");
            }
            catch
            {
                capture.Dispose();
                output?.Dispose();
                throw;
            }
        }

        private static MMDevice FindMicrophoneEndpoint(string endpointId, int attempt)
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrEmpty(endpointId))
            {
                try
                {
                    MMDevice endpoint = enumerator.GetDevice(endpointId);
                    if (endpoint.State == DeviceState.Active)
                    {
                        return endpoint;
                    }
                }
                catch
                {
                    if (attempt == 0)
                    {
                        AppLogger.LogToGui("Selected DualSense microphone endpoint was not found. Falling back to auto-detect.", true);
                    }
                }
            }

            // The virtual controller has a microphone too, with the same name.
            // It only carries what Thrum sends it, so it is never the source.
            List<MMDevice> microphones = enumerator
                .EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Where(DualSenseAudioPassthrough.IsDualSenseEndpoint).ToList();
            List<ControllerEndpointCandidate> candidates = microphones
                .Select(endpoint => DualSenseAudioPassthrough.
                    DescribeControllerEndpoint(endpoint)).ToList();
            int picked = ControllerAudioEndpointSelector.PickPhysical(candidates,
                null, ControllerAudioEndpointSelector.AllowUnresolvedPhysical(
                    attempt, candidates.Any(candidate => candidate.Ancestry ==
                        ControllerEndpointAncestry.Usbip)));
            MMDevice autoEndpoint = picked >= 0 ? microphones[picked] : null;

            if (autoEndpoint == null && attempt == 0)
            {
                string endpointNames = string.Join(", ", enumerator
                    .EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                    .Select(endpoint => endpoint.FriendlyName));

                AppLogger.LogToGui(
                    string.IsNullOrEmpty(endpointNames) ?
                        "No active Windows recording endpoints were found for DualSense microphone passthrough." :
                        $"DualSense microphone auto-detect failed. Active recording endpoints: {endpointNames}",
                    true);
            }

            return autoEndpoint;
        }

        private static MMDevice FindRenderEndpoint(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId))
            {
                return null;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                MMDevice endpoint = enumerator.GetDevice(endpointId);
                return endpoint.State == DeviceState.Active ? endpoint : null;
            }
            catch
            {
                AppLogger.LogToGui("Selected microphone passthrough output endpoint was not found.", true);
                return null;
            }
        }

        private static void ApplyVolume(byte[] buffer, int byteCount, WaveFormat format, float gain)
        {
            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                for (int offset = 0; offset + sizeof(float) <= byteCount; offset += sizeof(float))
                {
                    float sample = Math.Clamp(AudioSampleGuard.FiniteOrZero(
                        BitConverter.ToSingle(buffer, offset)) * gain, -1.0f, 1.0f);
                    Buffer.BlockCopy(BitConverter.GetBytes(sample), 0, buffer, offset, sizeof(float));
                }
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
            {
                for (int offset = 0; offset + sizeof(short) <= byteCount; offset += sizeof(short))
                {
                    short sample = (short)Math.Clamp(BitConverter.ToInt16(buffer, offset) * gain,
                        (float)short.MinValue, short.MaxValue);
                    Buffer.BlockCopy(BitConverter.GetBytes(sample), 0, buffer, offset, sizeof(short));
                }
            }
        }
    }
}
