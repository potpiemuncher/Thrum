using NAudio.CoreAudioApi;
using NAudio.Wave;
using System;
using System.Diagnostics;

namespace DS4Windows
{
    /// <summary>
    /// The capture stream of one application. Tests use one without Windows
    /// audio behind it.
    /// </summary>
    internal interface IProcessLoopbackCaptureClient : IDisposable
    {
        void Start();
        void Stop();
        int GetNextPacketSize();
        IntPtr GetBuffer(out int framesAvailable,
            out AudioClientBufferFlags flags);
        void ReleaseBuffer(int framesAvailable);
    }

    /// <summary>
    /// What <see cref="ProcessLoopbackWaveCapture"/> asks of the computer.
    /// </summary>
    internal interface IProcessLoopbackEnvironment
    {
        /// <summary>Can take seconds.</summary>
        IProcessLoopbackCaptureClient Activate(int processId,
            WaveFormat waveFormat, IntPtr captureEventHandle);
        bool TryDetectGame(int currentProcessId,
            out GameAudioCandidate candidate);
        int ResolveFallbackProcessId(AudioHapticsProfileSettings settings);
        bool IsProcessAlive(int processId);
        string DescribeProcess(int processId);
    }

    internal sealed class SystemProcessLoopbackEnvironment :
        IProcessLoopbackEnvironment
    {
        private AutomaticGameAudioDetector detector;

        public IProcessLoopbackCaptureClient Activate(int processId,
            WaveFormat waveFormat, IntPtr captureEventHandle) =>
            new WindowsCaptureClient(processId, waveFormat, captureEventHandle);

        public bool TryDetectGame(int currentProcessId,
            out GameAudioCandidate candidate)
        {
            detector ??= new AutomaticGameAudioDetector();
            return detector.TryDetect(currentProcessId, out candidate);
        }

        public int ResolveFallbackProcessId(
            AudioHapticsProfileSettings settings) =>
            ProcessLoopbackWaveCapture.ResolveProcessId(settings);

        public bool IsProcessAlive(int processId)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                return !process.HasExited;
            }
            catch { return false; }
        }

        public string DescribeProcess(int processId)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                return !string.IsNullOrWhiteSpace(process.MainWindowTitle)
                    ? process.MainWindowTitle : process.ProcessName;
            }
            catch { return $"process {processId}"; }
        }

        private sealed class WindowsCaptureClient : IProcessLoopbackCaptureClient
        {
            private const int CaptureBufferMilliseconds = 5;
            private readonly AudioClient audioClient;
            private readonly AudioCaptureClient captureClient;

            public WindowsCaptureClient(int processId, WaveFormat waveFormat,
                IntPtr captureEventHandle)
            {
                audioClient = ProcessLoopbackAudioClient.Activate(processId,
                    TimeSpan.FromSeconds(5));
                try
                {
                    audioClient.Initialize(AudioClientShareMode.Shared,
                        ProcessLoopbackWaveCapture.CaptureStreamFlags,
                        CaptureBufferMilliseconds * 10000L, 0, waveFormat,
                        Guid.Empty);
                    audioClient.SetEventHandle(captureEventHandle);
                    captureClient = audioClient.AudioCaptureClient;
                }
                catch
                {
                    audioClient.Dispose();
                    throw;
                }
            }

            public void Start() => audioClient.Start();

            public void Stop() => audioClient.Stop();

            public int GetNextPacketSize() => captureClient.GetNextPacketSize();

            public IntPtr GetBuffer(out int framesAvailable,
                out AudioClientBufferFlags flags) =>
                captureClient.GetBuffer(out framesAvailable, out flags,
                    out _, out _);

            public void ReleaseBuffer(int framesAvailable) =>
                captureClient.ReleaseBuffer(framesAvailable);

            public void Dispose()
            {
                captureClient.Dispose();
                audioClient.Dispose();
            }
        }
    }
}
