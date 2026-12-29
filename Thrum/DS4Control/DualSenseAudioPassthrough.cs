using NAudio.CoreAudioApi;
using NAudio.Wave;
using DS4Windows.InputDevices;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DS4Windows
{
    internal enum ControllerAudioEndpointKind
    {
        Any,
        DualShock4,
        DualSense,
    }

    internal enum DirectSpeakerRouteDecision
    {
        Loopback,
        Direct,
        Pending,
    }

    internal enum DirectSpeakerEndpointOwnership
    {
        Unresolved,
        Owned,
        Unowned,
    }

    public sealed class DualSenseAudioPassthrough : IDisposable
    {
        public const string AutoDetectGameAudioEndpointId = "DS4Windows:AutoDetectDualSenseGameAudio";
        public const string DefaultSystemAudioEndpointId = "DS4Windows:DefaultSystemAudio";

        private const string EndpointHistoryValueName = "{4b416b7d-8501-40c1-acfd-97aa9bdc17c8},1";
        private const string RenderEndpointRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\";
        private const int ControllerCount = ControlService.MAX_DS4_CONTROLLER_COUNT;
        internal const int BluetoothStartRetryAttempts = 240;
        internal const int BluetoothStartRetryDelayMilliseconds = 250;
        private readonly object syncRoot = new object();
        private readonly SlotPlayback[] slots = new SlotPlayback[ControllerCount];
        private readonly DualSenseBluetoothSpeakerPassthrough[] bluetoothSlots = new DualSenseBluetoothSpeakerPassthrough[ControllerCount];
        private readonly int[] bluetoothStartGeneration = new int[ControllerCount];
        private readonly bool[] bluetoothStartPending = new bool[ControllerCount];
        private readonly bool[] startFailed = new bool[ControllerCount];
        private readonly object[] bluetoothStartGates = Enumerable.Range(0,
            ControllerCount).Select(_ => new object()).ToArray();
        private IWaveIn capture;
        private WaveFormat captureFormat;
        private string captureEndpointId = string.Empty;
        private ControllerAudioEndpointKind captureEndpointKind;
        private bool disposed;
        // The last capture request, so a capture that stopped on its own, or
        // one on the default playback device after Windows switched it, can
        // be reopened by captureWatchTimer.
        private string lastRequestedCaptureEndpointId = string.Empty;
        private string lastSpeakerEndpointId = string.Empty;
        private ControllerAudioEndpointKind lastRequestedEndpointKind;
        private int captureDefaultGeneration = -1;
        private volatile bool captureLost;
        private int captureReopenFailures;
        private long nextCaptureReopenTick;
        private int captureCheckRunning;
        private Timer captureWatchTimer;
        // The virtual controller behind the last wired request. Its USB/IP
        // port is read at every attempt, because it is only known once the
        // backend has attached it and it changes when it is attached again.
        private ViiperOutDevice lastCaptureSource;
        private int captureUsbipPort = -1;
        private bool captureIsVirtualController;
        // Set when the source would be the controller's own speaker. Waiting
        // does not help, so this is not reported as starting.
        private bool captureIsOwnSpeaker;
        private long captureMissingSince = -1;
        private bool captureMissingLogged;
        // Wired starts whose controller speaker is not there yet.
        private readonly WiredStartRequest[] pendingWiredStarts =
            new WiredStartRequest[ControllerCount];
        private readonly bool[] reportedGameHaptics = new bool[ControllerCount];

        /// <summary>
        /// Raised on a timer thread when <see cref="CarriesGameHaptics"/> no
        /// longer gives the answer it last gave for a slot.
        /// </summary>
        internal event Action<int> GameHapticsRelayChanged;

        public ControllerRuntimeLaneState GetStatus(int slot)
        {
            if (slot < 0 || slot >= slots.Length)
            {
                return ControllerRuntimeLaneState.Unavailable;
            }

            lock (syncRoot)
            {
                if (bluetoothSlots[slot] != null)
                {
                    return ControllerRuntimeLaneState.Ready;
                }

                if (slots[slot] != null)
                {
                    // An open speaker without a source plays nothing.
                    return capture != null
                        ? ControllerRuntimeLaneState.Ready
                        : captureIsOwnSpeaker
                            ? ControllerRuntimeLaneState.Unavailable
                            : WaitingStateSince(captureMissingSince);
                }

                if (pendingWiredStarts[slot] != null)
                {
                    return WaitingStateSince(pendingWiredStarts[slot].WaitingSince);
                }

                if (startFailed[slot])
                {
                    return ControllerRuntimeLaneState.Unavailable;
                }

                return bluetoothStartPending[slot]
                    ? ControllerRuntimeLaneState.Starting
                    : ControllerRuntimeLaneState.Unavailable;
            }
        }

        private static ControllerRuntimeLaneState WaitingStateSince(long since) =>
            ControllerAudioEndpointSelector.WaitingState(
                since < 0 ? 0 : Environment.TickCount64 - since);

        /// <summary>
        /// True while a wired controller gets the game's haptics from the
        /// virtual controller. A source or a controller endpoint without
        /// haptics channels (3 and 4) cannot carry them.
        /// </summary>
        internal bool CarriesGameHaptics(int slot)
        {
            if (slot < 0 || slot >= slots.Length)
            {
                return false;
            }

            lock (syncRoot)
            {
                return reportedGameHaptics[slot] = RelaysGameHaptics(slots[slot]);
            }
        }

        private bool RelaysGameHaptics(SlotPlayback playback) =>
            playback != null && capture != null && captureFormat != null &&
            // One capture serves every wired controller. Do not play one
            // controller's game haptics in another one's hands.
            ReferenceEquals(playback.CaptureSource, lastCaptureSource) &&
            WiredControllerFrameMapper.CanRelayHaptics(
                playback.RelayGameHaptics, captureIsVirtualController,
                captureFormat.Channels, playback.OutputChannels);

        /// <param name="relayGameHaptics">True when the game drives haptics
        /// through the virtual controller. Only used for a wired controller;
        /// over Bluetooth the haptics have their own carrier.</param>
        public void Start(int slot, DualSenseDevice dualSenseDevice, byte speakerVolume,
            DualSenseSpeakerCompression speakerCompression, byte speakerBassBoost,
            string requestedCaptureEndpointId, string requestedSpeakerEndpointId,
            OutContType emulatedControllerType,
            ViiperOutDevice directSpeakerSource = null,
            bool relayGameHaptics = false)
        {
            if (slot < 0 || slot >= slots.Length)
            {
                return;
            }

            lock (syncRoot)
            {
                startFailed[slot] = false;
            }

            if (dualSenseDevice?.ConnectionType == ConnectionType.BT)
            {
                StartBluetooth(slot, dualSenseDevice, speakerVolume, speakerCompression,
                    speakerBassBoost, requestedCaptureEndpointId,
                    emulatedControllerType, directSpeakerSource);
                return;
            }

            StartWired(new WiredStartRequest(slot, dualSenseDevice, speakerVolume,
                requestedCaptureEndpointId ?? string.Empty,
                requestedSpeakerEndpointId ?? string.Empty,
                GetEndpointKind(emulatedControllerType), directSpeakerSource,
                relayGameHaptics), retry: false);
        }

        private void StartWired(WiredStartRequest request, bool retry)
        {
            int slot = request.Slot;
            byte speakerVolume = request.SpeakerVolume;
            string requestedCaptureEndpointId = request.CaptureEndpointId;
            lock (bluetoothStartGates[slot])
            {
                DualSenseBluetoothSpeakerPassthrough bluetoothPlayback;
                lock (syncRoot)
                {
                    if (disposed ||
                        (retry && !ReferenceEquals(pendingWiredStarts[slot], request)))
                    {
                        return;
                    }

                    pendingWiredStarts[slot] = null;
                    if (!retry)
                    {
                        // The user or a profile asked again: look right away.
                        captureReopenFailures = 0;
                        Volatile.Write(ref nextCaptureReopenTick, 0);
                    }

                    bluetoothPlayback = bluetoothSlots[slot];
                    bluetoothSlots[slot] = null;
                    bluetoothStartPending[slot] = false;
                    bluetoothStartGeneration[slot]++;
                }

                // The per-slot gate is the ownership barrier between a retiring
                // Bluetooth transport and any replacement start. The global
                // manager lock is deliberately not held across its worker joins.
                bluetoothPlayback?.Dispose();

                SlotPlayback playbackToDispose = null;
                SlotPlayback failedPlayback = null;
                bool endpointMissing = false;

                try
                {
                    lock (syncRoot)
                    {
                        if (disposed)
                        {
                            return;
                        }

                        MMDevice endpoint = FindControllerEndpoint(request,
                            logFailure: !retry);
                        if (endpoint == null)
                        {
                            if (!retry)
                            {
                                AppLogger.LogToGui(
                                    "The wired controller's speaker is not available yet. Thrum keeps looking for it.",
                                    true);
                            }

                            WaitForWiredController(request);
                            playbackToDispose = slots[slot];
                            slots[slot] = null;
                            if (!slots.Any(item => item != null))
                            {
                                StopCapture();
                            }

                            endpointMissing = true;
                            startFailed[slot] = true;
                        }
                        else if (slots[slot] != null && string.Equals(
                            slots[slot].EndpointId, endpoint.ID,
                            StringComparison.Ordinal))
                        {
                            slots[slot].SpeakerVolume = speakerVolume;
                            slots[slot].SetHapticsSource(request.RelayGameHaptics,
                                request.CaptureSource);
                            EnsureCaptureStarted(requestedCaptureEndpointId,
                                endpoint.ID, request.EndpointKind,
                                request.CaptureSource);
                            return;
                        }
                        else
                        {
                            playbackToDispose = slots[slot];
                            slots[slot] = null;
                            if (!slots.Any(item => item != null))
                            {
                                StopCapture();
                            }

                            WaveFormat outputFormat = endpoint.AudioClient.MixFormat;
                            var provider = new BufferedWaveProvider(outputFormat)
                            {
                                BufferDuration = TimeSpan.FromMilliseconds(250),
                                DiscardOnBufferOverflow = true,
                            };

                            var output = new WasapiOut(endpoint,
                                AudioClientShareMode.Shared, true, 40);
                            output.Init(provider);
                            output.Play();

                            slots[slot] = new SlotPlayback(endpoint.ID, output,
                                provider, outputFormat, speakerVolume,
                                request.Device);
                            slots[slot].SetHapticsSource(request.RelayGameHaptics,
                                request.CaptureSource);
                            EnsureCaptureStarted(requestedCaptureEndpointId,
                                endpoint.ID, request.EndpointKind,
                                request.CaptureSource);
                            AppLogger.LogToGui(
                                $"DualSense audio passthrough started for controller {slot + 1}: {endpoint.FriendlyName}",
                                false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogToGui($"DualSense audio passthrough failed to start: {ex.Message}", true);
                    lock (syncRoot)
                    {
                        failedPlayback = slots[slot];
                        startFailed[slot] = true;
                        slots[slot] = null;
                        if (!slots.Any(item => item != null))
                        {
                            StopCapture();
                        }
                    }
                }

                playbackToDispose?.Dispose();
                if (!ReferenceEquals(failedPlayback, playbackToDispose))
                {
                    failedPlayback?.Dispose();
                }

                if (endpointMissing)
                {
                    return;
                }
            }
        }

        public void Stop(int slot)
        {
            if (slot < 0 || slot >= slots.Length)
            {
                return;
            }

            lock (bluetoothStartGates[slot])
            {
                SlotPlayback playback;
                DualSenseBluetoothSpeakerPassthrough bluetoothPlayback;
                lock (syncRoot)
                {
                    playback = slots[slot];
                    slots[slot] = null;
                    pendingWiredStarts[slot] = null;
                    reportedGameHaptics[slot] = false;

                    bluetoothPlayback = bluetoothSlots[slot];
                    bluetoothSlots[slot] = null;
                    bluetoothStartPending[slot] = false;
                    bluetoothStartGeneration[slot]++;
                    startFailed[slot] = true;

                    if (!slots.Any(item => item != null))
                    {
                        StopCapture();
                    }
                }

                playback?.Dispose();
                bluetoothPlayback?.Dispose();
            }
        }

        public void ResetForServiceStop()
        {
            var playbacks = new SlotPlayback[slots.Length];
            var bluetoothPlaybacks = new DualSenseBluetoothSpeakerPassthrough[slots.Length];

            lock (syncRoot)
            {
                disposed = false;
                for (int i = 0; i < slots.Length; i++)
                {
                    playbacks[i] = slots[i];
                    slots[i] = null;
                    pendingWiredStarts[i] = null;
                    reportedGameHaptics[i] = false;
                    bluetoothPlaybacks[i] = bluetoothSlots[i];
                    bluetoothSlots[i] = null;
                    bluetoothStartPending[i] = false;
                    startFailed[i] = false;
                    bluetoothStartGeneration[i]++;
                }

                StopCapture();
            }

            for (int i = 0; i < slots.Length; i++)
            {
                lock (bluetoothStartGates[i])
                {
                    playbacks[i]?.Dispose();
                    bluetoothPlaybacks[i]?.Dispose();
                }
            }
        }

        public void Dispose()
        {
            var playbacks = new SlotPlayback[slots.Length];
            var bluetoothPlaybacks =
                new DualSenseBluetoothSpeakerPassthrough[bluetoothSlots.Length];
            lock (syncRoot)
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                captureWatchTimer?.Dispose();
                captureWatchTimer = null;
                for (int i = 0; i < slots.Length; i++)
                {
                    playbacks[i] = slots[i];
                    slots[i] = null;
                    pendingWiredStarts[i] = null;
                    bluetoothPlaybacks[i] = bluetoothSlots[i];
                    bluetoothSlots[i] = null;
                    bluetoothStartPending[i] = false;
                    startFailed[i] = false;
                    bluetoothStartGeneration[i]++;
                }

                StopCapture();
            }

            for (int i = 0; i < slots.Length; i++)
            {
                lock (bluetoothStartGates[i])
                {
                    playbacks[i]?.Dispose();
                    bluetoothPlaybacks[i]?.Dispose();
                }
            }
        }

        private void StartBluetooth(int slot, DualSenseDevice device, byte speakerVolume,
            DualSenseSpeakerCompression speakerCompression, byte speakerBassBoost,
            string requestedCaptureEndpointId, OutContType emulatedControllerType,
            ViiperOutDevice directSpeakerSource)
        {
            requestedCaptureEndpointId ??= string.Empty;
            ControllerAudioEndpointKind endpointKind = GetEndpointKind(emulatedControllerType);
            DirectSpeakerRouteDecision initialRoute =
                EvaluateDirectSpeakerRoute(requestedCaptureEndpointId,
                    endpointKind, directSpeakerSource);
            if (initialRoute == DirectSpeakerRouteDecision.Loopback)
            {
                directSpeakerSource = null;
            }

            int generation;
            lock (bluetoothStartGates[slot])
            {
                SlotPlayback usbPlayback;
                DualSenseBluetoothSpeakerPassthrough previous;
                lock (syncRoot)
                {
                    if (disposed)
                    {
                        return;
                    }

                    if (bluetoothSlots[slot]?.Matches(device, speakerVolume,
                        speakerCompression, speakerBassBoost,
                        requestedCaptureEndpointId, endpointKind,
                        directSpeakerSource) == true)
                    {
                        return;
                    }

                    usbPlayback = slots[slot];
                    slots[slot] = null;
                    pendingWiredStarts[slot] = null;
                    if (!slots.Any(item => item != null))
                    {
                        StopCapture();
                    }

                    previous = bluetoothSlots[slot];
                    bluetoothSlots[slot] = null;
                    generation = ++bluetoothStartGeneration[slot];
                    bluetoothStartPending[slot] = true;
                }

                usbPlayback?.Dispose();
                previous?.Dispose();
            }

            _ = Task.Run(() => StartBluetoothWithRetry(slot, device, speakerVolume,
                speakerCompression, speakerBassBoost, requestedCaptureEndpointId,
                endpointKind, directSpeakerSource, generation));
        }

        private void StartBluetoothWithRetry(int slot, DualSenseDevice device, byte speakerVolume,
            DualSenseSpeakerCompression speakerCompression, byte speakerBassBoost,
            string requestedCaptureEndpointId, ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice directSpeakerSource, int generation)
        {
            Exception lastError = null;
            for (int attempt = 0; attempt < BluetoothStartRetryAttempts;
                attempt++)
            {
                if (TryStartBluetoothOnce(slot, device, speakerVolume,
                    speakerCompression, speakerBassBoost,
                    requestedCaptureEndpointId, endpointKind,
                    directSpeakerSource, generation, out lastError))
                {
                    return;
                }

                lock (syncRoot)
                {
                    if (disposed || generation != bluetoothStartGeneration[slot])
                    {
                        return;
                    }
                }

                // Endpoint enumeration is not an ownership operation. Keep the
                // per-slot gate free while waiting so disconnect/profile-change
                // teardown is immediate and can cancel this generation.
                Thread.Sleep(BluetoothStartRetryDelayMilliseconds);
            }

            lock (syncRoot)
            {
                if (disposed || generation != bluetoothStartGeneration[slot])
                {
                    return;
                }

                bluetoothStartPending[slot] = false;
                startFailed[slot] = true;
            }

            AppLogger.LogToGui($"DualSense Bluetooth speaker passthrough could not start after waiting for the selected audio endpoint: {lastError?.Message}", true);
        }

        private bool TryStartBluetoothOnce(int slot,
            DualSenseDevice device, byte speakerVolume,
            DualSenseSpeakerCompression speakerCompression,
            byte speakerBassBoost, string requestedCaptureEndpointId,
            ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice directSpeakerSource, int generation,
            out Exception lastError)
        {
            lastError = null;
            // At most one actual transport construction may own this physical
            // slot. The short gate spans start/publish, never retry sleeps.
            lock (bluetoothStartGates[slot])
            {
                lock (syncRoot)
                {
                    if (disposed ||
                        generation != bluetoothStartGeneration[slot])
                    {
                        return false;
                    }
                }

                DirectSpeakerRouteDecision route =
                    EvaluateDirectSpeakerRoute(requestedCaptureEndpointId,
                        endpointKind, directSpeakerSource);
                if (route == DirectSpeakerRouteDecision.Pending)
                {
                    lastError = new InvalidOperationException(
                        "The selected VIIPER controller audio endpoint is still enumerating or its direct stream is recovering.");
                    return false;
                }

                ViiperOutDevice activeDirectSpeakerSource =
                    route == DirectSpeakerRouteDecision.Direct ?
                        directSpeakerSource : null;
                var bluetoothPlayback = new DualSenseBluetoothSpeakerPassthrough(device,
                    speakerVolume, speakerCompression, speakerBassBoost,
                    requestedCaptureEndpointId, endpointKind,
                    activeDirectSpeakerSource);
                try
                {
                    bluetoothPlayback.Start();
                    bool superseded;
                    lock (syncRoot)
                    {
                        superseded = disposed ||
                            generation != bluetoothStartGeneration[slot];
                        if (!superseded)
                        {
                            bluetoothSlots[slot] = bluetoothPlayback;
                            bluetoothStartPending[slot] = false;
                            startFailed[slot] = false;
                        }
                    }

                    if (superseded)
                    {
                        bluetoothPlayback.Dispose();
                        return false;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    bluetoothPlayback.Dispose();
                    return false;
                }
            }
        }

        private void StopBluetooth(int slot)
        {
            lock (bluetoothStartGates[slot])
            {
                DualSenseBluetoothSpeakerPassthrough bluetoothPlayback;
                lock (syncRoot)
                {
                    bluetoothPlayback = bluetoothSlots[slot];
                    bluetoothSlots[slot] = null;
                    bluetoothStartPending[slot] = false;
                    bluetoothStartGeneration[slot]++;
                    startFailed[slot] = true;
                }

                bluetoothPlayback?.Dispose();
            }
        }

        private void EnsureWatchTimer()
        {
            captureWatchTimer ??= new Timer(_ => WatchWiredPassthrough(), null,
                1000, 1000);
        }

        private void EnsureCaptureStarted(string requestedCaptureEndpointId,
            string speakerEndpointId, ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice captureSource)
        {
            requestedCaptureEndpointId ??= string.Empty;
            speakerEndpointId ??= string.Empty;
            lastRequestedCaptureEndpointId = requestedCaptureEndpointId;
            lastSpeakerEndpointId = speakerEndpointId;
            lastRequestedEndpointKind = endpointKind;
            lastCaptureSource = captureSource;
            int usbipPort = captureSource?.DirectSpeakerUsbipPort ?? -1;
            EnsureWatchTimer();

            if (capture != null && captureEndpointKind == endpointKind &&
                captureUsbipPort == usbipPort &&
                string.Equals(captureEndpointId, requestedCaptureEndpointId, StringComparison.Ordinal))
            {
                return;
            }

            StopCapture();
            captureLost = false;
            captureUsbipPort = usbipPort;
            bool ownSpeakerLogged = captureIsOwnSpeaker;
            captureIsOwnSpeaker = false;

            if (ProcessLoopbackWaveCapture.TryParseAutomaticEndpointId(
                    requestedCaptureEndpointId, out int automaticSlot))
            {
                capture = ProcessLoopbackWaveCapture.CreateAutomatic(
                    automaticSlot);
                captureEndpointId = requestedCaptureEndpointId;
                captureEndpointKind = endpointKind;
                captureFormat = capture.WaveFormat;
                capture.DataAvailable += Capture_DataAvailable;
                capture.RecordingStopped += Capture_RecordingStopped;
                StartCaptureOrDiscard();
                AppLogger.LogToGui(
                    "DualSense audio passthrough capture source: automatic game detection",
                    false);
                return;
            }

            if (ProcessLoopbackWaveCapture.TryParseEndpointId(
                    requestedCaptureEndpointId, out int processId))
            {
                capture = new ProcessLoopbackWaveCapture(processId);
                captureEndpointId = requestedCaptureEndpointId;
                captureEndpointKind = endpointKind;
                captureFormat = capture.WaveFormat;
                capture.DataAvailable += Capture_DataAvailable;
                capture.RecordingStopped += Capture_RecordingStopped;
                StartCaptureOrDiscard();
                AppLogger.LogToGui(
                    $"DualSense audio passthrough capture source: selected app (process {processId})",
                    false);
                return;
            }

            if (ProcessLoopbackWaveCapture.IsProcessEndpointId(
                    requestedCaptureEndpointId))
            {
                throw new InvalidOperationException(
                    "The selected app is not running, so its audio cannot be streamed to the controller.");
            }

            MMDevice sourceEndpoint = FindCaptureEndpoint(requestedCaptureEndpointId,
                speakerEndpointId, endpointKind, usbipPort,
                out bool sourceIsVirtualController);
            bool expectsControllerEndpoint =
                string.Equals(requestedCaptureEndpointId,
                    AutoDetectGameAudioEndpointId, StringComparison.Ordinal) ||
                (string.IsNullOrEmpty(requestedCaptureEndpointId) &&
                    endpointKind != ControllerAudioEndpointKind.Any);
            if (sourceEndpoint == null && expectsControllerEndpoint)
            {
                if (!captureMissingLogged)
                {
                    captureMissingLogged = true;
                    AppLogger.LogToGui(
                        "Emulated controller audio endpoint is not available yet. Waiting for the virtual controller to enumerate.",
                        true);
                }

                // Windows adds the virtual controller's audio device seconds
                // after the controller itself. This used to give up here.
                captureLost = true;
                if (captureMissingSince < 0)
                {
                    captureMissingSince = Environment.TickCount64;
                }

                return;
            }

            int defaultGeneration = DefaultRenderEndpointWatcher.Generation;
            // Every source that ends up on the default device, not only the
            // empty setting: "system audio" with the controller as the default
            // output fed the speaker its own sound.
            if (sourceEndpoint == null && DefaultEndpointMatches(speakerEndpointId))
            {
                if (!ownSpeakerLogged)
                {
                    AppLogger.LogToGui("The controller is the Windows default output, so its own sound cannot be the source for its speaker. Pick another default output in Windows, or another audio source in Thrum.", true);
                }

                captureIsOwnSpeaker = true;
                // Look again when Windows switches the default output.
                captureDefaultGeneration = defaultGeneration;
                return;
            }

            capture = sourceEndpoint != null ? new WasapiLoopbackCapture(sourceEndpoint) : new WasapiLoopbackCapture();
            captureIsVirtualController = sourceIsVirtualController;
            captureDefaultGeneration = sourceEndpoint == null ? defaultGeneration : -1;
            captureEndpointId = requestedCaptureEndpointId;
            captureEndpointKind = endpointKind;
            captureFormat = capture.WaveFormat;
            capture.DataAvailable += Capture_DataAvailable;
            capture.RecordingStopped += Capture_RecordingStopped;
            StartCaptureOrDiscard();

            string sourceName = sourceEndpoint?.FriendlyName ?? "Default";
            AppLogger.LogToGui($"DualSense audio passthrough capture source: {sourceName}", false);
        }

        // A capture that failed to start (device in exclusive use, audio
        // service restarting) used to stay installed: the reopen check saw it
        // as running and never retried, and the lane read Ready with silence.
        private void StartCaptureOrDiscard()
        {
            try
            {
                capture.StartRecording();
                captureMissingSince = -1;
                captureMissingLogged = false;
            }
            catch
            {
                StopCapture();
                throw;
            }
        }

        private void StopCapture()
        {
            IWaveIn oldCapture = capture;
            capture = null;
            captureFormat = null;
            captureDefaultGeneration = -1;
            captureEndpointId = string.Empty;
            captureEndpointKind = ControllerAudioEndpointKind.Any;
            captureIsVirtualController = false;

            if (oldCapture == null)
            {
                return;
            }

            oldCapture.DataAvailable -= Capture_DataAvailable;
            oldCapture.RecordingStopped -= Capture_RecordingStopped;

            // Every caller holds syncRoot, and Dispose joins the capture
            // thread, which can be blocked on syncRoot inside
            // Capture_DataAvailable: disposing here deadlocked both threads
            // (a speaker-passthrough restart or profile change hung for good).
            // Dispose once the caller has released the lock. StopRecording
            // goes with it, because an app capture joins its thread there.
            Task.Run(() =>
            {
                try { oldCapture.StopRecording(); } catch { }
                try { oldCapture.Dispose(); } catch { }
            });
        }

        private void Capture_RecordingStopped(object sender, StoppedEventArgs e)
        {
            // App (process) captures end with their app and have their own
            // detection; a device capture that stops is reopened.
            if (ReferenceEquals(sender, capture) &&
                sender is not ProcessLoopbackWaveCapture)
            {
                captureLost = true;
            }

            if (e.Exception != null)
            {
                AppLogger.LogToGui($"The audio source for the DualSense speaker stopped ({e.Exception.Message}). Thrum reconnects when it is available again.", true);
            }
        }

        private void WaitForWiredController(WiredStartRequest request)
        {
            long now = Environment.TickCount64;
            if (request.WaitingSince < 0)
            {
                request.WaitingSince = now;
            }

            request.Attempts++;
            request.NextAttempt = now +
                ControllerAudioEndpointSelector.RetryDelayMilliseconds(
                    now - request.WaitingSince);
            pendingWiredStarts[request.Slot] = request;
            EnsureWatchTimer();
        }

        // Timer thread, once a second.
        private void WatchWiredPassthrough()
        {
            try
            {
                CheckCaptureSource();
                RetryPendingWiredStarts();
                WatchGameHaptics();
            }
            catch (Exception ex)
            {
                // Nothing above a timer callback catches this; it would end
                // the app.
                AppLogger.LogToGui($"Wired controller audio check failed: {ex.Message}", true);
            }
        }

        private void RetryPendingWiredStarts()
        {
            long now = Environment.TickCount64;
            for (int slot = 0; slot < pendingWiredStarts.Length; slot++)
            {
                WiredStartRequest request;
                lock (syncRoot)
                {
                    request = pendingWiredStarts[slot];
                    if (disposed || request == null || now < request.NextAttempt)
                    {
                        continue;
                    }

                    // A search can take longer than a timer period.
                    request.NextAttempt = long.MaxValue;
                }

                StartWired(request, retry: true);
            }
        }

        private void WatchGameHaptics()
        {
            long now = Environment.TickCount64;
            for (int slot = 0; slot < slots.Length; slot++)
            {
                bool changed;
                lock (syncRoot)
                {
                    if (disposed)
                    {
                        return;
                    }

                    // A game that went silent sends no more audio, so the
                    // capture callback cannot end the hold on its own.
                    slots[slot]?.ReleaseIdleHaptics(now);
                    bool relays = RelaysGameHaptics(slots[slot]);
                    changed = relays != reportedGameHaptics[slot];
                    reportedGameHaptics[slot] = relays;
                }

                if (changed)
                {
                    GameHapticsRelayChanged?.Invoke(slot);
                }
            }
        }

        // The capture used to stay on the device it opened on: after Windows
        // switched the default output the controller speaker looped back a
        // device nothing played to, and a source that went away (unplugged,
        // audio service restart) was never reopened. Runs on a timer thread
        // once a second; failed reopens back off up to a minute.
        private void CheckCaptureSource()
        {
            int bound = Volatile.Read(ref captureDefaultGeneration);
            bool defaultMoved = bound >= 0 &&
                bound != DefaultRenderEndpointWatcher.Generation;
            if (!defaultMoved && !captureLost)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (now < Volatile.Read(ref nextCaptureReopenTick) ||
                Interlocked.Exchange(ref captureCheckRunning, 1) != 0)
            {
                return;
            }

            try
            {
                lock (syncRoot)
                {
                    if (disposed || !slots.Any(item => item != null))
                    {
                        captureLost = false;
                        captureMissingSince = -1;
                        captureMissingLogged = false;
                        return;
                    }

                    StopCapture();
                    try
                    {
                        EnsureCaptureStarted(lastRequestedCaptureEndpointId,
                            lastSpeakerEndpointId, lastRequestedEndpointKind,
                            lastCaptureSource);
                    }
                    catch (Exception)
                    {
                    }

                    if (capture == null && captureIsOwnSpeaker && !captureLost)
                    {
                        // Only another default output helps, and that has its
                        // own trigger above.
                        captureReopenFailures = 0;
                    }
                    else if (capture == null && captureMissingLogged)
                    {
                        captureLost = true;
                        Volatile.Write(ref nextCaptureReopenTick,
                            now + ControllerAudioEndpointSelector.
                                RetryDelayMilliseconds(now - captureMissingSince));
                    }
                    else if (capture == null)
                    {
                        captureLost = true;
                        if (captureMissingSince < 0)
                        {
                            captureMissingSince = now;
                        }

                        captureReopenFailures = Math.Min(captureReopenFailures + 1, 6);
                        Volatile.Write(ref nextCaptureReopenTick,
                            now + (1000L << captureReopenFailures));
                    }
                    else
                    {
                        captureReopenFailures = 0;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref captureCheckRunning, 0);
            }
        }

        private void Capture_DataAvailable(object sender, WaveInEventArgs e)
        {
            lock (syncRoot)
            {
                // A capture that was replaced while this buffer waited for the
                // lock may deliver once more; its data is in the old format.
                if (!ReferenceEquals(sender, capture) ||
                    captureFormat == null || captureFormat.Channels < 1)
                {
                    return;
                }

                int frames = e.BytesRecorded / captureFormat.BlockAlign;
                if (frames <= 0)
                {
                    return;
                }

                foreach (SlotPlayback slot in slots)
                {
                    slot?.WriteFromCapture(e.Buffer, frames, captureFormat,
                        RelaysGameHaptics(slot));
                }
            }
        }

        internal static ControllerEndpointCandidate DescribeControllerEndpoint(
            MMDevice endpoint,
            ControllerAudioEndpointKind preferredKind = ControllerAudioEndpointKind.Any)
        {
            string interfacePath = GetEndpointProperty(endpoint,
                PropertyKeys.PKEY_Device_InterfaceKey);
            int pathStart = interfacePath.IndexOf(@"\\?\",
                StringComparison.Ordinal);
            if (pathStart > 0)
            {
                interfacePath = interfacePath.Substring(pathStart);
            }

            ControllerEndpointAncestry ancestry =
                ControllerEndpointAncestry.Unresolved;
            int usbipPort = -1;
            if (!string.IsNullOrEmpty(interfacePath) &&
                Global.TryResolveUsbIpWin2Device(interfacePath,
                    out bool usbIpAncestor, out int endpointPort))
            {
                ancestry = usbIpAncestor ? ControllerEndpointAncestry.Usbip :
                    ControllerEndpointAncestry.Physical;
                usbipPort = usbIpAncestor ? endpointPort : -1;
            }

            return new ControllerEndpointCandidate(endpoint.ID,
                ClassifyEndpoint(endpoint), ancestry, usbipPort,
                EndpointScore(endpoint, preferredKind, null));
        }

        /// <summary>
        /// The virtual controller's own playback device: the one a game plays
        /// its controller audio and haptics to. Null while Windows has not
        /// added it yet.
        /// </summary>
        internal static MMDevice FindVirtualControllerEndpoint(
            MMDeviceEnumerator enumerator, ControllerAudioEndpointKind kind,
            int usbipPort, string playbackEndpointId = null)
        {
            List<MMDevice> endpoints = enumerator
                .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Where(IsControllerAudioEndpoint).ToList();
            int index = ControllerAudioEndpointSelector.PickVirtual(
                endpoints.Select(endpoint =>
                    DescribeControllerEndpoint(endpoint, kind)).ToList(),
                kind, usbipPort, playbackEndpointId);
            return index >= 0 ? endpoints[index] : null;
        }

        private MMDevice FindControllerEndpoint(WiredStartRequest request,
            bool logFailure)
        {
            int slot = request.Slot;
            string requestedSpeakerEndpointId = request.SpeakerEndpointId;
            HashSet<string> usedIds = slots
                .Where((item, index) => item != null && index != slot)
                .Select(item => item.EndpointId)
                .ToHashSet(StringComparer.Ordinal);

            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrEmpty(requestedSpeakerEndpointId))
            {
                try
                {
                    MMDevice requested = enumerator.GetDevice(requestedSpeakerEndpointId);
                    if (requested.State == DeviceState.Active && !usedIds.Contains(requested.ID))
                    {
                        if (!IsDualSenseEndpoint(requested) ||
                            DescribeControllerEndpoint(requested).Ancestry !=
                                ControllerEndpointAncestry.Usbip)
                        {
                            return requested;
                        }

                        if (logFailure)
                        {
                            AppLogger.LogToGui("The selected controller speaker belongs to the virtual controller. Thrum uses the real controller's speaker instead.", true);
                        }
                    }
                }
                catch
                {
                    if (logFailure)
                    {
                        AppLogger.LogToGui("Selected DualSense speaker endpoint was not found. Falling back to auto-detect.", true);
                    }
                }
            }

            // A virtual DualSense has the same name and USB id as the real
            // one, and Windows lists them in any order. Playing into it sent
            // the audio back to where it came from.
            List<MMDevice> controllerEndpoints = enumerator
                .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Where(IsDualSenseEndpoint).ToList();
            List<ControllerEndpointCandidate> candidates = controllerEndpoints
                .Select(endpoint => DescribeControllerEndpoint(endpoint)).ToList();
            int picked = ControllerAudioEndpointSelector.PickPhysical(candidates,
                usedIds, ControllerAudioEndpointSelector.AllowUnresolvedPhysical(
                    request.Attempts, request.SourceUsbipPort >= 0 ||
                        candidates.Any(candidate => candidate.Ancestry ==
                            ControllerEndpointAncestry.Usbip)));
            MMDevice autoEndpoint = picked >= 0 ? controllerEndpoints[picked] : null;

            if (autoEndpoint == null && logFailure)
            {
                string endpointNames = string.Join(", ", enumerator
                    .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                    .Where(device => !usedIds.Contains(device.ID))
                    .Select(endpoint => endpoint.FriendlyName));

                AppLogger.LogToGui(
                    string.IsNullOrEmpty(endpointNames) ?
                        "No active Windows playback endpoints were found for DualSense speaker passthrough." :
                        $"DualSense speaker auto-detect failed. Active playback endpoints: {endpointNames}",
                    true);
            }

            return autoEndpoint;
        }

        private static MMDevice FindCaptureEndpoint(string endpointId, string speakerEndpointId,
            ControllerAudioEndpointKind endpointKind, int usbipPort,
            out bool isVirtualController)
        {
            isVirtualController = false;
            bool useSystemDefault = string.Equals(endpointId,
                DefaultSystemAudioEndpointId, StringComparison.Ordinal) ||
                (string.IsNullOrEmpty(endpointId) &&
                endpointKind == ControllerAudioEndpointKind.Any);
            if (useSystemDefault)
            {
                return null;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                bool autoDetect = string.IsNullOrEmpty(endpointId) ||
                    string.Equals(endpointId, AutoDetectGameAudioEndpointId,
                        StringComparison.Ordinal);
                MMDevice endpoint = autoDetect ?
                    FindVirtualControllerEndpoint(enumerator, endpointKind,
                        usbipPort, speakerEndpointId) :
                    enumerator.GetDevice(endpointId);
                if (endpoint?.State != DeviceState.Active)
                {
                    return null;
                }

                if (string.Equals(endpoint.ID, speakerEndpointId, StringComparison.Ordinal))
                {
                    AppLogger.LogToGui("DualSense audio passthrough capture source cannot be the same as the speaker endpoint. Falling back to default audio endpoint.", true);
                    return null;
                }

                isVirtualController = autoDetect ||
                    (IsDualSenseEndpoint(endpoint) &&
                        DescribeControllerEndpoint(endpoint).Ancestry ==
                            ControllerEndpointAncestry.Usbip);
                return endpoint;
            }
            catch
            {
                AppLogger.LogToGui("Controller audio passthrough capture source was not found. Falling back to default audio endpoint.", true);
                return null;
            }
        }

        private static bool DefaultEndpointMatches(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId))
            {
                return false;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                MMDevice endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return string.Equals(endpoint?.ID, endpointId, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsDualSenseEndpoint(MMDevice device)
        {
            ControllerAudioEndpointKind kind = ClassifyEndpoint(device);
            if (kind == ControllerAudioEndpointKind.DualSense)
            {
                return true;
            }

            // Older endpoint property stores can omit their USB instance ID.
            // Keep the historic generic fallback, but never mistake a positively
            // identified DS4 endpoint for a physical DualSense speaker.
            return kind == ControllerAudioEndpointKind.Any &&
                GetEndpointIdentity(device).IndexOf("Wireless Controller",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsControllerAudioEndpoint(MMDevice device)
        {
            string identity = GetEndpointQuickIdentity(device);
            if (LooksLikeControllerAudioIdentity(identity))
            {
                return true;
            }

            // Avoid opening slow driver property stores for ordinary desktop
            // speakers, HDMI outputs, and virtual mixers. Only ambiguous devices
            // whose visible identity suggests a controller need the full probe.
            if (!LooksLikeAmbiguousControllerIdentity(identity))
            {
                return false;
            }

            identity = GetEndpointIdentity(device);
            return LooksLikeControllerAudioIdentity(identity);
        }

        private static string GetEndpointQuickIdentity(MMDevice endpoint)
        {
            if (endpoint == null)
            {
                return string.Empty;
            }

            try
            {
                return string.Join(" ", endpoint.ID ?? string.Empty,
                    endpoint.FriendlyName ?? string.Empty);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool LooksLikeControllerAudioIdentity(string identity)
        {
            return ClassifyEndpointIdentity(identity) != ControllerAudioEndpointKind.Any ||
                identity.IndexOf("Wireless Controller", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("VIIPER", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool LooksLikeAmbiguousControllerIdentity(string identity)
        {
            return identity.IndexOf("controller", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("sony", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("playstation", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("054c", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static MMDevice FindActiveGameAudioEndpoint(MMDeviceEnumerator enumerator,
            string previousEndpointId = null,
            ControllerAudioEndpointKind preferredKind = ControllerAudioEndpointKind.Any,
            int preferredUsbipPort = -1)
        {
            IEnumerable<MMDevice> endpoints = enumerator
                .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .Where(IsControllerAudioEndpoint);

            if (preferredKind != ControllerAudioEndpointKind.Any)
            {
                endpoints = endpoints.Where(endpoint =>
                {
                    ControllerAudioEndpointKind kind = ClassifyEndpoint(endpoint);
                    return kind == preferredKind || kind == ControllerAudioEndpointKind.Any;
                });
            }

            return endpoints
                .OrderByDescending(endpoint =>
                    EndpointMatchesUsbipPort(endpoint, preferredUsbipPort))
                .ThenByDescending(endpoint => EndpointScore(endpoint,
                    preferredKind, previousEndpointId))
                .FirstOrDefault();
        }

        private static bool EndpointMatchesUsbipPort(MMDevice endpoint,
            int preferredUsbipPort)
        {
            if (preferredUsbipPort < 0 || endpoint == null)
            {
                return false;
            }

            string interfacePath = GetEndpointProperty(endpoint,
                PropertyKeys.PKEY_Device_InterfaceKey);
            int pathStart = interfacePath.IndexOf(@"\\?\",
                StringComparison.Ordinal);
            if (pathStart > 0)
            {
                interfacePath = interfacePath.Substring(pathStart);
            }

            return !string.IsNullOrEmpty(interfacePath) &&
                Global.TryResolveUsbIpWin2Device(interfacePath,
                    out bool usbIpAncestor, out int endpointPort) &&
                usbIpAncestor && endpointPort == preferredUsbipPort;
        }

        internal static ControllerAudioEndpointKind GetEndpointKind(OutContType outputType)
        {
            outputType = outputType.Normalize();
            return outputType switch
            {
                OutContType.ViiperDS4 => ControllerAudioEndpointKind.DualShock4,
                OutContType.ViiperDualSense or OutContType.ViiperDualSenseEdge =>
                    ControllerAudioEndpointKind.DualSense,
                _ => ControllerAudioEndpointKind.Any,
            };
        }

        internal static bool IsDirectSpeakerRequest(string endpointId,
            bool explicitEndpointOwnedByDirectSource)
        {
            endpointId ??= string.Empty;
            if (ProcessLoopbackWaveCapture.IsProcessEndpointId(endpointId))
            {
                return false;
            }
            if (string.IsNullOrEmpty(endpointId) ||
                string.Equals(endpointId, AutoDetectGameAudioEndpointId,
                    StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(endpointId, DefaultSystemAudioEndpointId,
                StringComparison.Ordinal))
            {
                return false;
            }

            return explicitEndpointOwnedByDirectSource;
        }

        internal static DirectSpeakerRouteDecision DecideDirectSpeakerRoute(
            string endpointId, bool directSourceCapable,
            bool directStreamActive,
            DirectSpeakerEndpointOwnership explicitEndpointOwnership)
        {
            endpointId ??= string.Empty;
            if (ProcessLoopbackWaveCapture.IsProcessEndpointId(endpointId))
            {
                return DirectSpeakerRouteDecision.Loopback;
            }
            if (string.Equals(endpointId, DefaultSystemAudioEndpointId,
                StringComparison.Ordinal))
            {
                return DirectSpeakerRouteDecision.Loopback;
            }

            if (!directSourceCapable)
            {
                return DirectSpeakerRouteDecision.Loopback;
            }

            bool automatic = string.IsNullOrEmpty(endpointId) ||
                string.Equals(endpointId, AutoDetectGameAudioEndpointId,
                    StringComparison.Ordinal);
            if (automatic)
            {
                return directStreamActive ? DirectSpeakerRouteDecision.Direct :
                    DirectSpeakerRouteDecision.Pending;
            }

            return explicitEndpointOwnership switch
            {
                DirectSpeakerEndpointOwnership.Owned when directStreamActive =>
                    DirectSpeakerRouteDecision.Direct,
                DirectSpeakerEndpointOwnership.Owned =>
                    DirectSpeakerRouteDecision.Pending,
                DirectSpeakerEndpointOwnership.Unowned =>
                    DirectSpeakerRouteDecision.Loopback,
                _ => DirectSpeakerRouteDecision.Pending,
            };
        }

        internal static DirectSpeakerRouteDecision EvaluateDirectSpeakerRoute(
            string endpointId,
            ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice directSpeakerSource)
        {
            bool capable = directSpeakerSource?.CanProvideDirectSpeakerPcm == true;
            bool active = directSpeakerSource?.SupportsDirectSpeakerPcm == true;
            DirectSpeakerEndpointOwnership ownership =
                DirectSpeakerEndpointOwnership.Unresolved;
            bool explicitEndpoint = !string.IsNullOrEmpty(endpointId) &&
                !string.Equals(endpointId, AutoDetectGameAudioEndpointId,
                    StringComparison.Ordinal) &&
                !string.Equals(endpointId, DefaultSystemAudioEndpointId,
                    StringComparison.Ordinal);
            if (capable && explicitEndpoint)
            {
                ownership = ResolveExplicitEndpointOwnership(endpointId,
                    endpointKind, directSpeakerSource);
            }

            return DecideDirectSpeakerRoute(endpointId, capable, active,
                ownership);
        }

        private static DirectSpeakerEndpointOwnership
            ResolveExplicitEndpointOwnership(
            string endpointId, ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice directSpeakerSource)
        {
            if (string.IsNullOrEmpty(endpointId) ||
                directSpeakerSource == null)
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                List<MMDevice> activeEndpoints = enumerator
                    .EnumerateAudioEndPoints(DataFlow.Render,
                        DeviceState.Active).ToList();
                try
                {
                    MMDevice exactEndpoint = activeEndpoints.FirstOrDefault(
                        endpoint => string.Equals(endpoint.ID, endpointId,
                            StringComparison.Ordinal));
                    if (exactEndpoint != null)
                    {
                        if (IsControllerEndpointSelection(
                                ClassifyEndpoint(exactEndpoint), endpointKind))
                        {
                            return DirectSpeakerEndpointOwnership.Owned;
                        }

                        return ResolveEndpointOwnership(exactEndpoint,
                            endpointKind, directSpeakerSource);
                    }

                    DirectSpeakerEndpointOwnership replacementResult =
                        DirectSpeakerEndpointOwnership.Unresolved;
                    foreach (MMDevice candidate in activeEndpoints.Where(
                        endpoint => EndpointReplaces(endpoint, endpointId)))
                    {
                        if (IsControllerEndpointSelection(
                                ClassifyEndpoint(candidate), endpointKind))
                        {
                            return DirectSpeakerEndpointOwnership.Owned;
                        }

                        DirectSpeakerEndpointOwnership candidateResult =
                            ResolveEndpointOwnership(candidate, endpointKind,
                                directSpeakerSource);
                        if (candidateResult ==
                            DirectSpeakerEndpointOwnership.Owned)
                        {
                            return candidateResult;
                        }

                        if (candidateResult ==
                            DirectSpeakerEndpointOwnership.Unowned)
                        {
                            replacementResult = candidateResult;
                        }
                    }

                    if (replacementResult !=
                        DirectSpeakerEndpointOwnership.Unresolved)
                    {
                        return replacementResult;
                    }
                }
                finally
                {
                    foreach (MMDevice endpoint in activeEndpoints)
                    {
                        endpoint.Dispose();
                    }
                }

                try
                {
                    using MMDevice savedEndpoint =
                        enumerator.GetDevice(endpointId);
                    if (savedEndpoint != null &&
                        IsControllerEndpointSelection(
                            ClassifyEndpoint(savedEndpoint), endpointKind))
                    {
                        return DirectSpeakerEndpointOwnership.Owned;
                    }

                    if (savedEndpoint?.State == DeviceState.Active)
                    {
                        return ResolveEndpointOwnership(savedEndpoint,
                            endpointKind, directSpeakerSource);
                    }

                }
                catch
                {
                    // Missing and inactive saved endpoints are both transient:
                    // the VIIPER USB audio function may still be enumerating.
                }

                return DirectSpeakerEndpointOwnership.Unresolved;
            }
            catch
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }
        }

        internal static bool IsControllerEndpointSelection(
            ControllerAudioEndpointKind savedEndpointKind,
            ControllerAudioEndpointKind currentOutputKind)
        {
            bool savedIsSpecificController =
                savedEndpointKind == ControllerAudioEndpointKind.DualShock4 ||
                savedEndpointKind == ControllerAudioEndpointKind.DualSense;
            bool currentIsSpecificController =
                currentOutputKind == ControllerAudioEndpointKind.DualShock4 ||
                currentOutputKind == ControllerAudioEndpointKind.DualSense;
            // Concrete Sony endpoint GUIDs are recreated when VIIPER restarts
            // or changes persona. Preserve the user's controller-audio intent
            // across both same-persona recreation and DS4/DualSense changes.
            // Non-controller endpoints keep literal loopback semantics.
            return savedIsSpecificController && currentIsSpecificController;
        }

        private static DirectSpeakerEndpointOwnership ResolveEndpointOwnership(
            MMDevice endpoint, ControllerAudioEndpointKind endpointKind,
            ViiperOutDevice directSpeakerSource)
        {
            bool identityMatches = EndpointKindMatches(endpoint, endpointKind);
            string interfacePath = GetEndpointProperty(endpoint,
                PropertyKeys.PKEY_Device_InterfaceKey);
            int pathStart = interfacePath.IndexOf(@"\\?\",
                StringComparison.Ordinal);
            if (pathStart > 0)
            {
                interfacePath = interfacePath.Substring(pathStart);
            }

            bool interfacePathAvailable =
                !string.IsNullOrEmpty(interfacePath);
            int endpointPort = -1;
            bool usbIpAncestor = false;
            bool usbIpQueryResolved = interfacePathAvailable &&
                Global.TryResolveUsbIpWin2Device(interfacePath,
                    out usbIpAncestor, out endpointPort);

            return ClassifyDirectSpeakerEndpointOwnership(
                endpoint?.State == DeviceState.Active, identityMatches,
                interfacePathAvailable, usbIpQueryResolved, usbIpAncestor,
                endpointPort, directSpeakerSource?.DirectSpeakerUsbipPort ?? -1);
        }

        internal static DirectSpeakerEndpointOwnership
            ClassifyDirectSpeakerEndpointOwnership(bool endpointActive,
            bool controllerIdentityMatches, bool interfacePathAvailable,
            bool usbIpQueryResolved, bool usbIpAncestor, int endpointPort,
            int sourcePort)
        {
            if (!endpointActive)
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }

            if (!controllerIdentityMatches)
            {
                return DirectSpeakerEndpointOwnership.Unowned;
            }

            if (!interfacePathAvailable)
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }

            if (!usbIpQueryResolved)
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }

            if (!usbIpAncestor)
            {
                return DirectSpeakerEndpointOwnership.Unowned;
            }

            if (endpointPort < 0 || sourcePort < 0)
            {
                return DirectSpeakerEndpointOwnership.Unresolved;
            }

            return endpointPort == sourcePort ?
                DirectSpeakerEndpointOwnership.Owned :
                DirectSpeakerEndpointOwnership.Unowned;
        }

        private static bool EndpointKindMatches(MMDevice endpoint,
            ControllerAudioEndpointKind expectedKind)
        {
            if (!IsControllerAudioEndpoint(endpoint))
            {
                return false;
            }

            ControllerAudioEndpointKind actualKind = ClassifyEndpoint(endpoint);
            return expectedKind == ControllerAudioEndpointKind.Any ||
                actualKind == expectedKind ||
                actualKind == ControllerAudioEndpointKind.Any;
        }

        internal static ControllerAudioEndpointKind ClassifyEndpointIdentity(string identity)
        {
            identity ??= string.Empty;
            string normalized = identity.Replace(" ", string.Empty)
                .Replace("_", string.Empty)
                .Replace("-", string.Empty);

            if (ContainsSonyUsbIdentity(normalized, "05C4") ||
                ContainsSonyUsbIdentity(normalized, "09CC") ||
                identity.IndexOf("DualShock", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("DS4", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ControllerAudioEndpointKind.DualShock4;
            }

            if (ContainsSonyUsbIdentity(normalized, "0CE6") ||
                ContainsSonyUsbIdentity(normalized, "0DF2") ||
                identity.IndexOf("DualSense", StringComparison.OrdinalIgnoreCase) >= 0 ||
                identity.IndexOf("PS5", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return ControllerAudioEndpointKind.DualSense;
            }

            return ControllerAudioEndpointKind.Any;
        }

        private static ControllerAudioEndpointKind ClassifyEndpoint(MMDevice endpoint)
        {
            return ClassifyEndpointIdentity(GetEndpointIdentity(endpoint));
        }

        private static bool ContainsSonyUsbIdentity(string normalizedIdentity,
            string productId)
        {
            return normalizedIdentity.IndexOf("VID054C", StringComparison.OrdinalIgnoreCase) >= 0 &&
                normalizedIdentity.IndexOf("PID" + productId,
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetEndpointIdentity(MMDevice endpoint)
        {
            if (endpoint == null)
            {
                return string.Empty;
            }

            var values = new List<string>
            {
                endpoint.ID ?? string.Empty,
                endpoint.FriendlyName ?? string.Empty,
                endpoint.DeviceFriendlyName ?? string.Empty,
            };

            AddEndpointProperty(values, endpoint, PropertyKeys.PKEY_Device_InstanceId);
            AddEndpointProperty(values, endpoint, PropertyKeys.PKEY_Device_ControllerDeviceId);
            AddEndpointProperty(values, endpoint, PropertyKeys.PKEY_Device_InterfaceKey);
            return string.Join(" ", values);
        }

        private static string GetEndpointProperty(MMDevice endpoint,
            PropertyKey propertyKey)
        {
            try
            {
                return endpoint?.Properties[propertyKey]?.Value?.ToString() ??
                    string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void AddEndpointProperty(List<string> values, MMDevice endpoint,
            PropertyKey propertyKey)
        {
            try
            {
                object value = endpoint.Properties[propertyKey]?.Value;
                if (value != null)
                {
                    values.Add(value.ToString());
                }
            }
            catch
            {
                // Endpoint property availability differs by Windows audio driver.
            }
        }

        private static int EndpointScore(MMDevice endpoint,
            ControllerAudioEndpointKind preferredKind, string previousEndpointId)
        {
            int score = 0;
            ControllerAudioEndpointKind actualKind = ClassifyEndpoint(endpoint);
            if (preferredKind != ControllerAudioEndpointKind.Any && actualKind == preferredKind)
            {
                score += 100;
            }
            else if (actualKind != ControllerAudioEndpointKind.Any)
            {
                score += 20;
            }

            string identity = GetEndpointIdentity(endpoint);
            if (identity.IndexOf("VIIPER", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                score += 10;
            }

            if (!string.IsNullOrEmpty(previousEndpointId) &&
                (string.Equals(endpoint.ID, previousEndpointId, StringComparison.Ordinal) ||
                EndpointReplaces(endpoint, previousEndpointId)))
            {
                score += 1000;
            }

            return score;
        }

        private static bool EndpointReplaces(MMDevice endpoint, string previousEndpointId)
        {
            string endpointId = endpoint?.ID ?? string.Empty;
            int keyStart = endpointId.LastIndexOf(".{", StringComparison.Ordinal);
            if (keyStart < 0)
            {
                return false;
            }

            try
            {
                string endpointKeyName = endpointId.Substring(keyStart + 1);
                using RegistryKey properties = Registry.LocalMachine.OpenSubKey(
                    RenderEndpointRegistryPath + endpointKeyName + @"\Properties");
                object history = properties?.GetValue(EndpointHistoryValueName);
                if (history is string[] endpointIds)
                {
                    return endpointIds.Any(id => string.Equals(id, previousEndpointId,
                        StringComparison.OrdinalIgnoreCase));
                }

                return history is string id && string.Equals(id, previousEndpointId,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private sealed class WiredStartRequest
        {
            public WiredStartRequest(int slot, DualSenseDevice device,
                byte speakerVolume, string captureEndpointId,
                string speakerEndpointId, ControllerAudioEndpointKind endpointKind,
                ViiperOutDevice captureSource, bool relayGameHaptics)
            {
                Slot = slot;
                Device = device;
                SpeakerVolume = speakerVolume;
                CaptureEndpointId = captureEndpointId;
                SpeakerEndpointId = speakerEndpointId;
                EndpointKind = endpointKind;
                CaptureSource = captureSource;
                RelayGameHaptics = relayGameHaptics;
            }

            public int Slot { get; }
            public DualSenseDevice Device { get; }
            public byte SpeakerVolume { get; }
            public string CaptureEndpointId { get; }
            public string SpeakerEndpointId { get; }
            public ControllerAudioEndpointKind EndpointKind { get; }
            public ViiperOutDevice CaptureSource { get; }
            public int SourceUsbipPort =>
                CaptureSource?.DirectSpeakerUsbipPort ?? -1;
            public bool RelayGameHaptics { get; }
            public long WaitingSince { get; set; } = -1;
            public long NextAttempt { get; set; }
            public int Attempts { get; set; }
        }

        private sealed class SlotPlayback : IDisposable
        {
            private readonly WasapiOut output;
            private readonly BufferedWaveProvider provider;
            private readonly WaveFormat outputFormat;
            // outputFormat is the endpoint's WAVE_FORMAT_EXTENSIBLE mix format,
            // whose Encoding is Extensible, so no WriteSample branch matched it
            // and wired USB speaker passthrough wrote pure silence. Samples are
            // encoded in the standard form of the same format; the provider
            // keeps the extensible one (and its channel mask).
            private readonly WaveFormat sampleFormat;
            private readonly byte[] outputBuffer;
            private readonly HapticsOwnershipHold hapticsHold;

            public string EndpointId { get; }
            public byte SpeakerVolume { get; set; }
            public bool RelayGameHaptics { get; private set; }
            public ViiperOutDevice CaptureSource { get; private set; }
            public int OutputChannels => outputFormat.Channels;

            public SlotPlayback(string endpointId, WasapiOut output, BufferedWaveProvider provider,
                WaveFormat outputFormat, byte speakerVolume, DualSenseDevice device)
            {
                EndpointId = endpointId;
                this.output = output;
                this.provider = provider;
                this.outputFormat = outputFormat;
                sampleFormat = outputFormat.AsStandardWaveFormat();
                SpeakerVolume = speakerVolume;
                outputBuffer = new byte[4096 * outputFormat.BlockAlign];
                hapticsHold = new HapticsOwnershipHold(() =>
                    device?.ConnectionType == ConnectionType.USB
                        ? device.AcquireUsbAudioHapticsOutputOwnership()
                        : null);
            }

            public void SetHapticsSource(bool relayGameHaptics,
                ViiperOutDevice captureSource)
            {
                RelayGameHaptics = relayGameHaptics;
                CaptureSource = captureSource;
            }

            public void WriteFromCapture(byte[] captureBuffer, int frames,
                WaveFormat captureFormat, bool relayHaptics)
            {
                int framesToWrite = Math.Min(frames, outputBuffer.Length / outputFormat.BlockAlign);
                float peak = WiredControllerFrameMapper.Write(captureBuffer,
                    captureFormat, framesToWrite, outputBuffer, sampleFormat,
                    SpeakerVolume / 255.0f, relayHaptics);

                // Before the samples are queued: the endpoint plays them at
                // least 40 ms later, so the controller has left rumble mode
                // by then.
                hapticsHold.Update(peak, Environment.TickCount64);
                provider.AddSamples(outputBuffer, 0, framesToWrite * outputFormat.BlockAlign);
            }

            public void ReleaseIdleHaptics(long nowMilliseconds) =>
                hapticsHold.ReleaseIfIdle(nowMilliseconds);

            public void Dispose()
            {
                try
                {
                    output.Stop();
                }
                catch { }

                output.Dispose();
                hapticsHold.Release();
            }
        }
    }
}
