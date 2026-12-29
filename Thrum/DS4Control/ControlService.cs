/*
DS4Windows
Copyright (C) 2023  Travis Nickles

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/

using DS4Windows.DS4Control;
using DS4WinWPF.DS4Control;
using Microsoft.Win32;
using NLog;
using Sensorit.Base;
using SharpOSC;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using DS4WinWPF.DS4Forms;
using static DS4Windows.Global;

namespace DS4Windows
{
    public partial class ControlService
    {
        private readonly DualSenseAudioPassthrough dualSenseAudioPassthrough = new DualSenseAudioPassthrough();
        private readonly DualShock4AudioPassthrough dualShock4AudioPassthrough = new DualShock4AudioPassthrough();
        private readonly DualSenseMicrophonePassthrough dualSenseMicrophonePassthrough = new DualSenseMicrophonePassthrough();
        private readonly AudioHapticsService audioHapticsService = new AudioHapticsService();
        private readonly object audioHapticsOwnerLock = new object();
        private readonly ViiperOutDevice[] playStationFeatureOutputDevices =
            new ViiperOutDevice[MAX_DS4_CONTROLLER_COUNT];
        private readonly object playStationFeatureOutputLock = new object();
        // Last logged audio-class refusal reason per controller, as
        // ViiperVirtualDeviceBlock. -1 = nothing refused yet, so the first
        // refusal always speaks and a repeat of the same reason stays quiet.
        private readonly int[] playStationAudioRefusalLogged =
            Enumerable.Repeat(-1, MAX_DS4_CONTROLLER_COUNT).ToArray();
        private readonly GameBarIntegration gameBarIntegration = new GameBarIntegration();
        private readonly object hidHideSessionLock = new object();
        private readonly HashSet<string> hidHideSessionManagedInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Device paths whose exclusive open failed during the last scan, and
        // the controllers already announced in the tray this session.
        private readonly object exclusiveRefusalLock = new object();
        private readonly HashSet<string> exclusiveOpenRefusedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> exclusiveRefusalTrayShown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> hidHidePersistentManagedInstanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool? hidHideActiveStateBeforeManagedSession;
        private HidHideOwnershipRecord hidHideOwnership;

        /// <summary>The on-disk record of HidHide entries Thrum added. Call
        /// under <see cref="hidHideSessionLock"/>.</summary>
        private HidHideOwnershipRecord HidHideOwnershipLocked()
        {
            if (hidHideOwnership == null)
            {
                hidHideOwnership = HidHideOwnershipRecord.Load(Global.appdatapath);
                // Cloaking an earlier session turned on and could not turn off
                // again (crash, forced exit) is put back at the next Stop.
                if (hidHideOwnership.CloakingBefore.HasValue)
                {
                    hidHideActiveStateBeforeManagedSession ??=
                        hidHideOwnership.CloakingBefore;
                }
            }

            return hidHideOwnership;
        }

        /// <summary>
        /// Whether an entry already in HidHide's hidden-device list is Thrum's.
        /// Only the recorded ones are. Without a record every entry used to count
        /// as Thrum's, so a controller the user had hidden before Thrum's first
        /// start was shown to games again at the first Stop.
        /// Call under <see cref="hidHideSessionLock"/>.
        /// </summary>
        private bool HidHideEntryIsOursLocked(string instanceId) =>
            HidHideOwnershipLocked().OwnsHiddenDevice(instanceId);

        // Tests replace this, so none of them reaches the real driver.
        internal Func<bool, HidHideAPIDevice> openHidHide =
            writeAccess => new HidHideAPIDevice(writeAccess);
        private readonly HashSet<string> hidHideForeignEntriesReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Might be useful for ScpVBus build
        public const int EXPANDED_CONTROLLER_COUNT = 8;
        public const int MAX_DS4_CONTROLLER_COUNT = Global.MAX_DS4_CONTROLLER_COUNT;
#if FORCE_4_INPUT
        public static int CURRENT_DS4_CONTROLLER_LIMIT = Global.OLD_XINPUT_CONTROLLER_COUNT;
#else
        public static int CURRENT_DS4_CONTROLLER_LIMIT = Global.IsWin8OrGreater() ? MAX_DS4_CONTROLLER_COUNT : Global.OLD_XINPUT_CONTROLLER_COUNT;
#endif
        public static bool USING_MAX_CONTROLLERS = CURRENT_DS4_CONTROLLER_LIMIT == EXPANDED_CONTROLLER_COUNT;
        public DS4Device[] DS4Controllers = new DS4Device[MAX_DS4_CONTROLLER_COUNT];
        public int activeControllers = 0;
        public Mouse[] touchPad = new Mouse[MAX_DS4_CONTROLLER_COUNT];
        public bool running = false;
        /// <summary>
        /// True from the moment Stop begins until the next Start. Not the
        /// opposite of <see cref="running"/>, which is also false during Start.
        /// </summary>
        internal volatile bool ServiceStopping;
        public bool loopControllers = true;
        public bool inServiceTask = false;
        private DS4State[] MappedState = new DS4State[MAX_DS4_CONTROLLER_COUNT];
        private DS4State[] CurrentState = new DS4State[MAX_DS4_CONTROLLER_COUNT];
        private DS4State[] PreviousState = new DS4State[MAX_DS4_CONTROLLER_COUNT];
        private DS4State[] TempState = new DS4State[MAX_DS4_CONTROLLER_COUNT];
        public DS4StateExposed[] ExposedState = new DS4StateExposed[MAX_DS4_CONTROLLER_COUNT];
        public ControllerSlotManager slotManager = new ControllerSlotManager();
        public bool recordingMacro = false;
        public event EventHandler<DebugEventArgs> Debug = null;
        bool[] buttonsdown = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        bool[] held = new bool[MAX_DS4_CONTROLLER_COUNT];
        int[] oldmouse = new int[MAX_DS4_CONTROLLER_COUNT] { -1, -1, -1, -1, -1, -1, -1, -1 };
        private int[] startupReportDiagCounts = new int[MAX_DS4_CONTROLLER_COUNT];
        private System.Threading.Timer gameBarStateTimer;
        private int gameBarStateUpdateGate = 0;
        public OutputDevice[] outputDevices = new OutputDevice[MAX_DS4_CONTROLLER_COUNT] { null, null, null, null, null, null, null, null };
        private OneEuroFilter3D[] udpEuroPairAccel = new OneEuroFilter3D[UdpServer.NUMBER_SLOTS]
        {
            new OneEuroFilter3D(), new OneEuroFilter3D(),
            new OneEuroFilter3D(), new OneEuroFilter3D(),
        };
        private OneEuroFilter3D[] udpEuroPairGyro = new OneEuroFilter3D[UdpServer.NUMBER_SLOTS]
        {
            new OneEuroFilter3D(), new OneEuroFilter3D(),
            new OneEuroFilter3D(), new OneEuroFilter3D(),
        };
        Thread eventDispatchThread;
        Dispatcher eventDispatcher;
        public bool suspending;

        private UdpServer _udpServer;
        private OutputSlotManager outputslotMan;

        private HashSet<string> hidDeviceHidingAffectedDevs = new HashSet<string>();
        private HashSet<string> hidDeviceHidingExemptedDevs = new HashSet<string>();
        private bool hidDeviceHidingForced = false;
        private bool hidDeviceHidingEnabled = false;
        private bool stickMouseFakerInputNoticeShown = false;
        private bool stickMouseFakerInputMissingNoticeShown = false;
        private readonly object outputKbmHandlerLock = new object();

        private ControlServiceDeviceOptions deviceOptions;
        public ControlServiceDeviceOptions DeviceOptions { get => deviceOptions; }

        private DS4WinWPF.ArgumentParser cmdParser;
        private static readonly Logger startupDiagLogger = LogManager.GetCurrentClassLogger();

        public event EventHandler ServiceStarted;
        public event EventHandler PreServiceStop;
        public event EventHandler ServiceStopped;
        public event EventHandler RunningChanged;
        //public event EventHandler HotplugFinished;
        public delegate void HotplugControllerHandler(ControlService sender, DS4Device device, int index);
        public event HotplugControllerHandler HotplugController;

        private byte[][] udpOutBuffers = new byte[UdpServer.NUMBER_SLOTS][]
        {
            new byte[UdpServer.DATA_RSP_PACKET_LEN], new byte[UdpServer.DATA_RSP_PACKET_LEN],
            new byte[UdpServer.DATA_RSP_PACKET_LEN], new byte[UdpServer.DATA_RSP_PACKET_LEN],
        };

        private DS4State[] oscState = new DS4State[MAX_DS4_CONTROLLER_COUNT];
        public HandleOscPacket oscCallback;

        public OscListener oscListener;
        public UDPSender oscSender;

        void GetPadDetailForIdx(int padIdx, ref DualShockPadMeta meta)
        {
            //meta = new DualShockPadMeta();
            meta.PadId = (byte)padIdx;
            meta.Model = DsModel.DS4;

            var d = DS4Controllers[padIdx];
            if (d == null)
            {
                meta.PadMacAddress = null;
                meta.PadState = DsState.Disconnected;
                meta.ConnectionType = DsConnection.None;
                meta.Model = DsModel.None;
                meta.BatteryStatus = 0;
                meta.IsActive = false;
                return;
                //return meta;
            }

            bool isValidSerial = false;
            string stringMac = d.getMacAddress();
            if (!string.IsNullOrEmpty(stringMac))
            {
                stringMac = string.Join("", stringMac.Split(':'));
                //stringMac = stringMac.Replace(":", "").Trim();
                meta.PadMacAddress = System.Net.NetworkInformation.PhysicalAddress.Parse(stringMac);
                isValidSerial = d.isValidSerial();
            }

            if (!isValidSerial)
            {
                //meta.PadMacAddress = null;
                meta.PadState = DsState.Disconnected;
            }
            else
            {
                if (d.isSynced() || d.IsAlive())
                    meta.PadState = DsState.Connected;
                else
                    meta.PadState = DsState.Reserved;
            }

            meta.ConnectionType = (d.getConnectionType() == ConnectionType.USB) ? DsConnection.Usb : DsConnection.Bluetooth;
            meta.IsActive = !d.isDS4Idle();

            int batteryLevel = d.getBattery();
            if (d.isCharging() && batteryLevel >= 100)
                meta.BatteryStatus = DsBattery.Charged;
            else
            {
                if (batteryLevel >= 95)
                    meta.BatteryStatus = DsBattery.Full;
                else if (batteryLevel >= 70)
                    meta.BatteryStatus = DsBattery.High;
                else if (batteryLevel >= 50)
                    meta.BatteryStatus = DsBattery.Medium;
                else if (batteryLevel >= 20)
                    meta.BatteryStatus = DsBattery.Low;
                else if (batteryLevel >= 5)
                    meta.BatteryStatus = DsBattery.Dying;
                else
                    meta.BatteryStatus = DsBattery.None;
            }

            //return meta;
        }

        public ControlService(DS4WinWPF.ArgumentParser cmdParser)
        {
            this.cmdParser = cmdParser;

            Crc32Algorithm.InitializeTable(DS4Device.DefaultPolynomial);

            eventDispatchThread = new Thread(() =>
            {
                Dispatcher currentDis = Dispatcher.CurrentDispatcher;
                eventDispatcher = currentDis;
                Dispatcher.Run();
            });
            eventDispatchThread.IsBackground = true;
            eventDispatchThread.Priority = ThreadPriority.BelowNormal;
            eventDispatchThread.Name = "ControlService Events";
            eventDispatchThread.Start();

            for (int i = 0, arlength = DS4Controllers.Length; i < arlength; i++)
            {
                MappedState[i] = new DS4State();
                CurrentState[i] = new DS4State();
                TempState[i] = new DS4State();
                PreviousState[i] = new DS4State();
                ExposedState[i] = new DS4StateExposed(CurrentState[i]);
                oscState[i] = new DS4State();

                int tempDev = i;
                Global.L2OutputSettings[i].TwoStageModeChanged += (sender, e) =>
                {
                    Mapping.l2TwoStageMappingData[tempDev].Reset();
                };

                Global.R2OutputSettings[i].TwoStageModeChanged += (sender, e) =>
                {
                    Mapping.r2TwoStageMappingData[tempDev].Reset();
                };
            }

            outputslotMan = new OutputSlotManager(
                EnsureHidHideDoesNotCloakVirtualSonyOutputs);
            //outputslotMan.SlotAssigned += OutputslotMan_SlotAssigned;
            CreateOutputRecovery();
            deviceOptions = Global.DeviceOptions;
            dualSenseAudioPassthrough.GameHapticsRelayChanged +=
                WiredGameHapticsRelayChanged;

            DS4Devices.ExclusiveOpenRefused += DS4Devices_ExclusiveOpenRefused;
            DS4Devices.PrepareDS4Init = PrepareDS4DeviceInit;
            DS4Devices.PostDS4Init = PostDS4DeviceInit;
            DS4Devices.PreparePendingDevice = CheckForSupportedDevice;

            Global.UDPServerSmoothingMincutoffChanged += ChangeUdpSmoothingAttrs;
            Global.UDPServerSmoothingBetaChanged += ChangeUdpSmoothingAttrs;

            CreateOSCCallback();

            SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;
            //oscListener = new UDPListener(Global.getOSCServerPortNum(), callback: oscCallback);
            //AppLogger.LogToGui("OSC LISTENER STARTED", false);
        }

        private void SystemEvents_DisplaySettingsChanged(object sender, EventArgs e)
        {
            Global.PrepareAbsMonitorBounds(string.Empty);
        }

        //private void OutputslotMan_SlotAssigned(OutputSlotManager sender, int slotNum, OutSlotDevice outSlotDev)
        //{
        //    LogDebug($"Associated input controller #{outSlotDev.InputIndex + 1} ({outSlotDev.InputDisplayString}) to virtual {outSlotDev.OutputDevice.GetDeviceType()} Controller in{(outSlotDev.PermanentType != OutContType.None ? " permanent" : "")} output slot #{outSlotDev.Index + 1}");
        //}

        private string[] MapMonitoringOscMessageToCommand(string[] command)
        {
            // Overwrite "monitor" with the controller Id
            command[2] = command[3];

            switch (command[4])
            {
                case "battery":
                    command[3] = "battery";
                    break;
                case "l2":
                case "r2":
                    command[3] = "trigger";
                    break;
                case "rx":
                case "ry":
                case "lx":
                case "ly":
                    command[3] = "stick";
                    break;
                default:
                    command[3] = "press";
                    break;
            }

            return command;
        }

        private void CreateOSCCallback()
        {
            oscCallback = delegate (OscPacket packet)
            {
                var messageReceived = packet as OscMessage;

                // If typecase fails, exit
                if (messageReceived == null)
                {
                    return;
                }

                string[] command = null;
                try
                {
                    command = messageReceived.Address.Split("/");
                }
                catch (Exception e)
                {
                    AppLogger.LogToGui("Error Receiving OSC Message: " + e.Message, false, true);
                }

                if (command == null)
                {
                    return;
                }

                if (command[1] != "ds4windows")
                {
                    return;
                }

                if (command[2] == "monitor")
                {
                    if (Global.isInterpretingOscMonitoring())
                    {
                        command = MapMonitoringOscMessageToCommand(command);
                    }
                    else
                    {
                        return;
                    }
                }

                int stateInd = -1;
                if (!int.TryParse(command[2], out stateInd))
                {
                    stateInd = -1;
                }

                if (stateInd == -1)
                {
                    AppLogger.LogToGui("Received malformed OSC address: " + messageReceived.Address, false);
                    return;
                }

                if (command[3] == "battery")
                {
                    if (!isUsingOSCSender() || oscSender == null)
                    {
                        AppLogger.LogToGui("Battery level requested, but the OSC Sender isn't active. Turn it on in Settings.", false);
                    }
                    else
                    {
                        SendOsc(new SharpOSC.OscMessage("/ds4windows/monitor/" + stateInd + "/battery", oscState[stateInd].Battery));
                    }
                    return;
                }
                else if (command[3] == "press")
                {
                    int messageValue = Convert.ToInt32(messageReceived.Arguments[0]);
                    bool buttonBool = messageValue == 1 ? true : false;

                    switch (command[4])
                    {
                        case "cross":
                            oscState[stateInd].Cross = buttonBool;
                            break;
                        case "square":
                            oscState[stateInd].Square = buttonBool;
                            break;
                        case "circle":
                            oscState[stateInd].Circle = buttonBool;
                            break;
                        case "triangle":
                            oscState[stateInd].Triangle = buttonBool;
                            break;
                        case "r1":
                            oscState[stateInd].R1 = buttonBool;
                            break;
                        case "r2":
                            oscState[stateInd].R2 = Convert.ToByte(buttonBool ? 255 : 0);
                            break;
                        case "r3":
                            oscState[stateInd].R3 = buttonBool;
                            break;
                        case "l1":
                            oscState[stateInd].L1 = buttonBool;
                            break;
                        case "l2":
                            oscState[stateInd].L2 = Convert.ToByte(buttonBool ? 255 : 0);
                            break;
                        case "l3":
                            oscState[stateInd].L3 = buttonBool;
                            break;
                        case "dpadup":
                        case "dup":
                            oscState[stateInd].DpadUp = buttonBool;
                            break;
                        case "dpaddown":
                        case "ddown":
                            oscState[stateInd].DpadDown = buttonBool;
                            break;
                        case "dpadleft":
                        case "dleft":
                            oscState[stateInd].DpadLeft = buttonBool;
                            break;
                        case "dpadright":
                        case "dright":
                            oscState[stateInd].DpadRight = buttonBool;
                            break;
                        case "options":
                            oscState[stateInd].Options = buttonBool;
                            break;
                        case "share":
                            oscState[stateInd].Share = buttonBool;
                            break;
                    }
                }
                else if (command[3] == "stick" && messageReceived.Arguments.Count == 1)
                {
                    switch (command[4])
                    {
                        case "lx":
                            oscState[stateInd].LX = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                        case "ly":
                            oscState[stateInd].LY = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                        case "rx":
                            oscState[stateInd].RX = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                        case "ry":
                            oscState[stateInd].RY = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                    }
                }
                else if (command[3] == "stick" && messageReceived.Arguments.Count == 2)
                {
                    float xValue = Convert.ToSingle(messageReceived.Arguments[0]);
                    float yValue = Convert.ToSingle(messageReceived.Arguments[1]);

                    if (command[4] == "left")
                    {
                        oscState[stateInd].LX = Convert.ToByte(xValue * 255);
                        oscState[stateInd].LY = Convert.ToByte(yValue * 255);
                    }
                    else if (command[4] == "right")
                    {
                        oscState[stateInd].RX = Convert.ToByte(xValue * 255);
                        oscState[stateInd].RY = Convert.ToByte(yValue * 255);
                    }
                }
                else if (command[3] == "trigger")
                {
                    switch (command[4])
                    {
                        case "r2":
                            oscState[stateInd].R2 = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                        case "l2":
                            oscState[stateInd].L2 = Convert.ToByte(Convert.ToSingle(messageReceived.Arguments[0]));
                            break;
                    }
                }
            };
        }

        public void RefreshOutputKBMHandler()
        {
            lock (outputKbmHandlerLock)
            {
                if (Global.outputKBMHandler != null)
                {
                    Global.outputKBMHandler.Disconnect();
                    Global.outputKBMHandler = null;
                }

                if (Global.outputKBMMapping != null)
                {
                    Global.outputKBMMapping = null;
                }

                InitOutputKBMHandler();
            }
        }

        private void InitOutputKBMHandler()
        {
            string attemptVirtualkbmHandler = cmdParser.VirtualkbmHandler;
            InitOutputKBMHandler(attemptVirtualkbmHandler);
        }

        private void InitOutputKBMHandler(string attemptVirtualkbmHandler)
        {
            StartupDiag($"InitOutputKBMHandler begin requested={attemptVirtualkbmHandler}");
            Global.InitOutputKBMHandler(attemptVirtualkbmHandler);
            StartupDiag($"InitOutputKBMHandler created handler={Global.outputKBMHandler?.GetIdentifier()}");

            bool handlerConnected = false;
            try
            {
                StartupDiag($"OutputKBM.Connect begin handler={Global.outputKBMHandler?.GetIdentifier()}");
                handlerConnected = Global.outputKBMHandler.Connect();
                StartupDiag($"OutputKBM.Connect end handler={Global.outputKBMHandler?.GetIdentifier()} connected={handlerConnected}");
            }
            catch (Exception ex)
            {
                StartupDiag($"OutputKBM.Connect exception handler={Global.outputKBMHandler?.GetIdentifier()} {ex.GetType().Name}: {ex.Message}");
            }

            if (!handlerConnected &&
                attemptVirtualkbmHandler != VirtualKBMFactory.GetFallbackHandlerIdentifier())
            {
                StartupDiag($"OutputKBM falling back to {VirtualKBMFactory.GetFallbackHandlerIdentifier()}");
                Global.outputKBMHandler = VirtualKBMFactory.GetFallbackHandler();
            }
            else
            {
                // Connection was made. Check if version number should get populated
                if (outputKBMHandler.GetIdentifier() == FakerInputHandler.IDENTIFIER)
                {
                    Global.outputKBMHandler.Version = Global.fakerInputVersion;
                }
            }

            Global.InitOutputKBMMapping(Global.outputKBMHandler.GetIdentifier());
            Global.outputKBMMapping.PopulateConstants();
            Global.outputKBMMapping.PopulateMappings();
            StartupDiag($"InitOutputKBMHandler end active={Global.outputKBMHandler?.GetFullDisplayName()} mapping={Global.outputKBMMapping?.GetType().Name}");
        }

        private bool SwitchOutputKBMHandler(string identifier)
        {
            lock (outputKbmHandlerLock)
            {
                if (Global.outputKBMHandler != null &&
                    Global.outputKBMHandler.GetIdentifier() == identifier)
                {
                    return true;
                }

                VirtualKBMBase oldHandler = Global.outputKBMHandler;
                VirtualKBMMapping oldMapping = Global.outputKBMMapping;

                try
                {
                    InitOutputKBMHandler(identifier);
                    if (Global.outputKBMHandler?.GetIdentifier() == identifier)
                    {
                        RefreshLoadedActionAliases();
                        oldHandler?.Disconnect();
                        return true;
                    }
                }
                catch { }

                Global.outputKBMHandler?.Disconnect();
                Global.outputKBMHandler = oldHandler;
                Global.outputKBMMapping = oldMapping;
                return false;
            }
        }

        private void EnsureVirtualMouseForStickMouseProfile(int ind)
        {
            if (!ProfileUsesStickMouse(ind))
            {
                return;
            }

            if (Global.outputKBMHandler?.GetIdentifier() == FakerInputHandler.IDENTIFIER)
            {
                return;
            }

            Global.RefreshFakerInputInfo();
            if (Global.fakerInputInstalled)
            {
                bool switched = SwitchOutputKBMHandler(FakerInputHandler.IDENTIFIER);
                if (switched && !stickMouseFakerInputNoticeShown)
                {
                    stickMouseFakerInputNoticeShown = true;
                    LogDebug("Stick mouse profile detected. Using FakerInput virtual mouse so Windows keeps a real pointer device available.");
                }
                else if (!switched && !stickMouseFakerInputMissingNoticeShown)
                {
                    stickMouseFakerInputMissingNoticeShown = true;
                    LogDebug($"Stick mouse profile detected, but {ProductInfo.ProductName} could not connect to FakerInput. SendInput will remain active.");
                }

                return;
            }

            if (!stickMouseFakerInputMissingNoticeShown)
            {
                stickMouseFakerInputMissingNoticeShown = true;
                string helpURL = "https://github.com/Ryochan7/FakerInput/";
                // Log line only. The tray toast that accompanied it returned on
                // every launch (the "shown" flag is per session), which is a
                // toast on a normal launch for an optional driver.
                LogDebug($"Stick mouse profile detected, but FakerInput is not installed. Install FakerInput to expose a persistent virtual mouse and avoid hidden cursor behavior on couch/TV setups: {helpURL}");
            }
        }

        private static bool ProfileUsesStickMouse(int ind)
        {
            return StickDirectionMapsToMouse(ind, DS4Controls.LXNeg) ||
                StickDirectionMapsToMouse(ind, DS4Controls.LXPos) ||
                StickDirectionMapsToMouse(ind, DS4Controls.LYNeg) ||
                StickDirectionMapsToMouse(ind, DS4Controls.LYPos) ||
                StickDirectionMapsToMouse(ind, DS4Controls.RXNeg) ||
                StickDirectionMapsToMouse(ind, DS4Controls.RXPos) ||
                StickDirectionMapsToMouse(ind, DS4Controls.RYNeg) ||
                StickDirectionMapsToMouse(ind, DS4Controls.RYPos);
        }

        private static bool StickDirectionMapsToMouse(int ind, DS4Controls control)
        {
            DS4ControlSettings setting = GetDS4CSetting(ind, control);
            return ActionMapsToMouse(setting.actionType, setting.action.actionBtn) ||
                ActionMapsToMouse(setting.shiftActionType, setting.shiftAction.actionBtn);
        }

        private static bool ActionMapsToMouse(DS4ControlSettings.ActionType actionType, X360Controls outputControl)
        {
            if (actionType != DS4ControlSettings.ActionType.Button)
            {
                return false;
            }

            return outputControl >= X360Controls.MouseUp &&
                outputControl <= X360Controls.AbsMouseRight;
        }

        private static void RefreshLoadedActionAliases()
        {
            for (int device = 0; device < Global.MAX_DS4_CONTROLLER_COUNT; device++)
            {
                foreach (DS4Controls control in Enum.GetValues(typeof(DS4Controls)))
                {
                    DS4ControlSettings setting = GetDS4CSetting(device, control);
                    Global.RefreshActionAlias(setting, false);
                    Global.RefreshActionAlias(setting, true);
                }
            }
        }

        public void PostDS4DeviceInit(DS4Device device)
        {
            if (device.DeviceType == InputDevices.InputDeviceType.JoyConL ||
                device.DeviceType == InputDevices.InputDeviceType.JoyConR)
            {
                if (deviceOptions.JoyConDeviceOpts.LinkedMode == JoyConDeviceOptions.LinkMode.Joined)
                {
                    InputDevices.JoyConDevice tempJoyDev = device as InputDevices.JoyConDevice;
                    tempJoyDev.PerformStateMerge = true;

                    if (device.DeviceType == InputDevices.InputDeviceType.JoyConL)
                    {
                        tempJoyDev.PrimaryDevice = true;
                        if (deviceOptions.JoyConDeviceOpts.JoinGyroProv == JoyConDeviceOptions.JoinedGyroProvider.JoyConL)
                        {
                            tempJoyDev.OutputMapGyro = true;
                        }
                        else
                        {
                            tempJoyDev.OutputMapGyro = false;
                        }
                    }
                    else
                    {
                        tempJoyDev.PrimaryDevice = false;
                        if (deviceOptions.JoyConDeviceOpts.JoinGyroProv == JoyConDeviceOptions.JoinedGyroProvider.JoyConR)
                        {
                            tempJoyDev.OutputMapGyro = true;
                        }
                        else
                        {
                            tempJoyDev.OutputMapGyro = false;
                        }
                    }
                }
            }
        }

        private void PrepareDS4DeviceSettingHooks(DS4Device device)
        {
            if (device.DeviceType == InputDevices.InputDeviceType.DualSense)
            {
                InputDevices.DualSenseDevice tempDSDev = device as InputDevices.DualSenseDevice;

                DualSenseControllerOptions dSOpts = tempDSDev.NativeOptionsStore;
                dSOpts.LedModeChanged += (sender, e) => { tempDSDev.CheckControllerNumDeviceSettings(activeControllers); };
            }
            else if (device.DeviceType == InputDevices.InputDeviceType.JoyConL ||
                device.DeviceType == InputDevices.InputDeviceType.JoyConR)
            {
            }
        }

        public bool CheckForSupportedDevice(HidDevice device, VidPidInfo metaInfo)
        {
            bool result = false;
            switch (metaInfo.inputDevType)
            {
                case InputDevices.InputDeviceType.DS4:
                    result = deviceOptions.DS4DeviceOpts.Enabled;
                    break;
                case InputDevices.InputDeviceType.DualSense:
                    result = deviceOptions.DualSenseOpts.Enabled;
                    break;
                case InputDevices.InputDeviceType.SwitchPro:
                    result = deviceOptions.SwitchProDeviceOpts.Enabled;
                    break;
                case InputDevices.InputDeviceType.JoyConL:
                case InputDevices.InputDeviceType.JoyConR:
                case InputDevices.InputDeviceType.JoyConGrip:
                    result = deviceOptions.JoyConDeviceOpts.Enabled;
                    break;
                case InputDevices.InputDeviceType.DS3:
                    result = deviceOptions.DS3DeviceOpts.Enabled;
                    break;
                default:
                    break;
            }

            return result;
        }

        public void PrepareDS4DeviceInit(DS4Device device)
        {
            // Does nothing now
        }

        public void ShutDown()
        {
            ReleaseHidHideManagedDevices();
            outputslotMan.ShutDown();
            OutputSlotPersist.WriteConfig(outputslotMan);

            // Tolerates a second call (the app's shutdown path can reach this twice).
            eventDispatcher?.InvokeShutdown();
            eventDispatcher = null;

            eventDispatchThread?.Join();
            eventDispatchThread = null;
        }

        private void DS4Devices_ExclusiveOpenRefused(string devicePath)
        {
            // Called during the device scan. The device is opened in shared
            // mode; the warning is given once it is known which controller it
            // is and whether HidHide hides it anyway.
            lock (exclusiveRefusalLock)
            {
                exclusiveOpenRefusedPaths.Add(devicePath);
            }
        }

        public void CheckHidHidePresence(string ExePath = "", string ExeName = "Autoprofile Exe", bool AddExe = true) // Default value for D4W Startup
        {
            if (Global.hidHideInstalled)
            {
                LogDebug("HidHide control device found");
                using (HidHideAPIDevice hidHideDevice = openHidHide(true))
                {
                    if (!hidHideDevice.IsOpen())
                    {
                        return;
                    }
                    // Catch Blank Values and initialize for Startup. Also catches empty Values.
                    // Also Catches Empty values in auto-profiler, and defaults to trying to re-add D4W. Will fail harmlessly later.
                    if (ExePath == "") { ExePath = Global.exelocation; ExeName = ProductInfo.ExeBaseName; AddExe = true; }

                    // Check for inverse application cloak. If setting is being used in HidHide,
                    // skip checking HidHide whitelist for DS4Windows.
                    bool inverseAppCloak = hidHideDevice.GetWhiteListInverseState();
                    if (inverseAppCloak)
                    {
                        return;
                    }


                    if (!hidHideDevice.TryGetWhitelist(out List<string> dosPaths,
                        out string whitelistFailure))
                    {
                        StartupDiag(whitelistFailure);
                        LogDebug($"The list of programs HidHide allows could not be read, so it was not changed. If {ExeName} cannot see your controller, add it in the HidHide Configuration Client.", true);
                        return;
                    }

                    int maxPathCheckLength = 512;
                    StringBuilder sb = new StringBuilder(maxPathCheckLength);

                    DirectoryInfo dirInfo = new DirectoryInfo(Path.GetDirectoryName(ExePath));
                    // Check if exe is placed in a junction symlink directory (done with Scoop).
                    // Good enough
                    if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                        dirInfo.LinkTarget != null)
                    {
                        // App directory is a junction. Find real directory and get proper path
                        // for inserting into HidHide
                        ExePath = Path.Combine(dirInfo.LinkTarget, Path.GetFileName(ExePath));
                    }

                    string driveLetter = Path.GetPathRoot(ExePath).Replace("\\", "");
                    uint _ = NativeMethods.QueryDosDevice(driveLetter, sb, maxPathCheckLength);
                    //int error = Marshal.GetLastWin32Error();

                    string dosDrivePath = sb.ToString();
                    // Strip a possible \??\ prefix.
                    if (dosDrivePath.StartsWith(@"\??\"))
                    {
                        dosDrivePath = dosDrivePath.Remove(0, 4);
                    }

                    string partial = ExePath.Replace(driveLetter, "");
                    // Need to trim starting '\\' from path2 or Path.Combine will
                    // treat it as an absolute path and only return path2
                    string realPath = Path.Combine(dosDrivePath, partial.TrimStart('\\'));
                    bool exists = dosPaths.Contains(realPath);
                    bool ownExe = string.Equals(ExePath, Global.exelocation,
                        StringComparison.OrdinalIgnoreCase);
                    if (!exists && AddExe)
                    {
                        LogDebug($"{ExeName} not found in HidHide whitelist. Adding to list");
                        dosPaths.Add(realPath);
                        if (hidHideDevice.SetWhitelist(dosPaths) && !ownExe)
                        {
                            lock (hidHideSessionLock)
                            {
                                HidHideOwnershipLocked().AddAllowedApplication(realPath);
                            }
                        }
                    }
                    if (exists && !AddExe)
                    {
                        bool ours;
                        lock (hidHideSessionLock)
                        {
                            ours = HidHideOwnershipLocked().OwnsAllowedApplication(realPath);
                        }

                        if (!ours)
                        {
                            // Allowed by the user in the HidHide client (for example
                            // Steam). Saving an auto profile used to remove it.
                            StartupDiag($"{ExeName} is allowed in HidHide by the user; left as is");
                        }
                        else
                        {
                            LogDebug($"{ExeName} found in HidHide whitelist. Removing from list");
                            dosPaths.Remove(realPath);
                            if (hidHideDevice.SetWhitelist(dosPaths))
                            {
                                lock (hidHideSessionLock)
                                {
                                    HidHideOwnershipLocked().RemoveAllowedApplication(realPath);
                                }
                            }
                        }
                    }
                }
            }
        }

        public void LoadPermanentSlotsConfig()
        {
            OutputSlotPersist.ReadConfig(outputslotMan);
        }

        public void UpdateHidHideAttributes()
        {
            if (Global.hidHideInstalled)
            {
                hidDeviceHidingAffectedDevs.Clear();
                hidDeviceHidingExemptedDevs.Clear(); // No known equivalent in HidHide
                hidDeviceHidingForced = false; // No known equivalent in HidHide
                hidDeviceHidingEnabled = false;

                using (HidHideAPIDevice hidHideDevice = openHidHide(false))
                {
                    if (!hidHideDevice.IsOpen())
                    {
                        return;
                    }

                    hidHideDevice.TryGetActiveState(out bool active);
                    List<string> instances = hidHideDevice.GetBlacklist();

                    hidDeviceHidingEnabled = active;
                    foreach (string instance in instances)
                    {
                        hidDeviceHidingAffectedDevs.Add(instance.ToUpper());
                    }
                }
            }
        }

        public void UpdateHidHiddenAttributes()
        {
            if (Global.hidHideInstalled)
            {
                UpdateHidHideAttributes();
            }
        }

        private bool CheckAffected(DS4Device dev)
        {
            bool result = false;
            if (dev != null && hidDeviceHidingEnabled)
            {
                string deviceInstanceId = Global.GetInstanceIdFromDevicePath(dev.HidDevice.DevicePath);
                if (Global.hidHideInstalled)
                {
                    result = Global.CheckHidHideAffectedStatus(deviceInstanceId,
                        hidDeviceHidingAffectedDevs, hidDeviceHidingExemptedDevs, hidDeviceHidingForced);
                }
            }

            return result;
        }

        /// <summary>
        /// Obtain extra mappable controls not on a DS4 that should be added
        /// to the checked inputs list. Keeps Mapping class from having to check
        /// extra Switch Pro and JoyCon buttons for DS4 controllers
        /// </summary>
        /// <param name="dev">Instance of input device</param>
        /// <returns>List of extra controls to check in Mapping class</returns>
        private List<DS4Controls> GetKnownExtraButtons(DS4Device dev)
        {
            List<DS4Controls> result = new List<DS4Controls>();
            switch (dev.DeviceType)
            {
                case InputDevices.InputDeviceType.DualSense:
                    {
                        InputDevices.DualSenseDevice tempDev = dev as InputDevices.DualSenseDevice;
                        if (tempDev != null &&
                            tempDev.SubType == InputDevices.DualSenseDevice.DeviceSubType.DSEdge)
                        {
                            // Added extra DualSense Edge buttons as extra in the mapper.
                            // Keeps from checking non-existent buttons on other device types.
                            result.AddRange(new DS4Controls[] { DS4Controls.FnL, DS4Controls.FnR, DS4Controls.BLP, DS4Controls.BRP });
                        }
                    }

                    break;
                case InputDevices.InputDeviceType.JoyConL:
                case InputDevices.InputDeviceType.JoyConR:
                    result.AddRange(new DS4Controls[] { DS4Controls.Capture, DS4Controls.SideL, DS4Controls.SideR, DS4Controls.FnL, DS4Controls.FnR });
                    break;
                case InputDevices.InputDeviceType.SwitchPro:
                    result.AddRange(new DS4Controls[] { DS4Controls.Capture });
                    break;
                default:
                    break;
            }

            return result;
        }

        private void ChangeExclusiveStatus(DS4Device dev)
        {
            if (Global.hidHideInstalled)
            {
                dev.CurrentExclusiveStatus = DS4Device.ExclusiveStatus.HidHideAffected;
            }
        }

        /// <summary>
        /// Adds the device to HidHide while the DS4Windows service is running.
        /// Stop releases managed entries and Start acquires them again.
        /// </summary>
        private bool EnsureHidHideSessionForDevice(DS4Device dev)
        {
            if (!Global.hidHideInstalled || dev == null) return false;

            string instanceId = Global.GetInstanceIdFromDevicePath(dev.HidDevice.DevicePath);
            return !string.IsNullOrEmpty(instanceId) &&
                EnsureHidHideSession(instanceId, dev);
        }

        internal bool EnsureHidHideSession(string instanceId, DS4Device dev)
        {
            bool alreadyManaged;
            lock (hidHideSessionLock)
            {
                HidHideOwnershipLocked();
                alreadyManaged = hidHideSessionManagedInstanceIds.Contains(instanceId) ||
                    hidHidePersistentManagedInstanceIds.Contains(instanceId);
            }

            try
            {
                using (HidHideAPIDevice hidHideDevice = openHidHide(true))
                {
                    if (!hidHideDevice.IsOpen()) return false;

                    if (!hidHideDevice.TryGetActiveState(out bool active))
                    {
                        // Unknown, so it could not be put back at Stop either.
                        StartupDiag($"HidHide cloaking state could not be read; not hiding {dev.DisplayName} ({instanceId})");
                        return false;
                    }

                    lock (hidHideSessionLock)
                    {
                        hidHideActiveStateBeforeManagedSession ??= active;
                    }

                    if (!active)
                    {
                        if (!hidHideDevice.SetActiveState(true))
                        {
                            StartupDiag($"HidHide failed to enable cloaking for {dev.DisplayName} ({instanceId})");
                            return false;
                        }

                        lock (hidHideSessionLock)
                        {
                            HidHideOwnershipLocked().SetCloakingBefore(false);
                        }
                    }

                    if (!alreadyManaged && !AdoptPersistentHidHideBlacklist(hidHideDevice, instanceId, dev))
                    {
                        if (hidHideDevice.AddSessionBlacklist(new List<string> { instanceId }))
                        {
                            lock (hidHideSessionLock)
                            {
                                hidHideSessionManagedInstanceIds.Add(instanceId);
                            }

                            LogDebug($"HidHide session hiding enabled for {dev.DisplayName} ({instanceId})", false);
                        }
                        else if (!EnsurePersistentHidHideBlacklist(hidHideDevice, instanceId, dev))
                        {
                            return false;
                        }
                    }

                    UpdateHidHideAttributes();
                    return true;
                }
            }
            catch (Exception ex)
            {
                LogDebug($"HidHide session setup failed for {dev.DisplayName}: {ex.Message}", true);
                return false;
            }
        }

        private bool AdoptPersistentHidHideBlacklist(HidHideAPIDevice hidHideDevice, string instanceId, DS4Device dev)
        {
            bool exists = hidHideDevice.GetBlacklist()
                .Any(item => string.Equals(item, instanceId, StringComparison.OrdinalIgnoreCase));

            if (!exists) return false;

            lock (hidHideSessionLock)
            {
                if (!HidHideEntryIsOursLocked(instanceId))
                {
                    // The user hid it in the HidHide client: it is hidden, and
                    // stays hidden after Thrum stops. Thrum used to take such an
                    // entry over and delete it at Stop.
                    // An entry left by a crash of an old version, which kept no
                    // record, looks the same; the message says how to remove it.
                    StartupDiag($"HidHide entry for {dev.DisplayName} ({instanceId}) was added outside Thrum; left as is");
                    if (hidHideForeignEntriesReported.Add(instanceId))
                    {
                        LogDebug($"{dev.DisplayName} was already hidden in HidHide, so it stays hidden from other programs when {ProductInfo.ProductName} stops. To show it to them again, untick it in the HidHide Configuration Client.");
                    }

                    return true;
                }

                hidHidePersistentManagedInstanceIds.Add(instanceId);
                HidHideOwnershipLocked().AddHiddenDevice(instanceId);
            }

            StartupDiag($"HidHide adopted existing blacklist entry for {dev.DisplayName} ({instanceId})");
            return true;
        }

        private bool EnsurePersistentHidHideBlacklist(HidHideAPIDevice hidHideDevice, string instanceId, DS4Device dev)
        {
            if (!hidHideDevice.TryGetBlacklist(out List<string> current))
            {
                // Writing back a list that was not read would drop every other
                // hidden device.
                StartupDiag($"HidHide blacklist could not be read; not adding {instanceId}");
                return false;
            }

            List<string> instances = current
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .ToList();

            if (instances.Any(item => string.Equals(item, instanceId, StringComparison.OrdinalIgnoreCase)))
            {
                lock (hidHideSessionLock)
                {
                    if (HidHideEntryIsOursLocked(instanceId))
                    {
                        hidHidePersistentManagedInstanceIds.Add(instanceId);
                        HidHideOwnershipLocked().AddHiddenDevice(instanceId);
                    }
                }

                StartupDiag($"HidHide persistent blacklist already contains {instanceId}");
                return true;
            }

            // Recorded before the write: if Thrum dies right after it, the next
            // session knows the entry is its own and releases it.
            lock (hidHideSessionLock)
            {
                HidHideOwnershipLocked().AddHiddenDevice(instanceId);
            }

            instances.Add(instanceId);
            if (!hidHideDevice.SetBlacklist(instances))
            {
                StartupDiag($"HidHide persistent blacklist fallback failed for {dev.DisplayName} ({instanceId})");
                lock (hidHideSessionLock)
                {
                    HidHideOwnershipLocked().RemoveHiddenDevices(new[] { instanceId });
                }

                return false;
            }

            lock (hidHideSessionLock)
            {
                hidHidePersistentManagedInstanceIds.Add(instanceId);
            }

            LogDebug($"HidHide persistent hiding enabled for {dev.DisplayName} ({instanceId})", false);
            return true;
        }

        internal void ReleaseHidHideManagedDevices()
        {
            if (!Global.hidHideInstalled) return;

            List<string> sessionIds;
            List<string> persistentIds;
            bool? restoreActiveState;
            lock (hidHideSessionLock)
            {
                sessionIds = hidHideSessionManagedInstanceIds.ToList();
                // Plus entries an earlier session left (a crash), even for a
                // controller that has not connected this time.
                persistentIds = hidHidePersistentManagedInstanceIds
                    .Union(HidHideOwnershipLocked().HiddenDevices,
                        StringComparer.OrdinalIgnoreCase)
                    .ToList();
                restoreActiveState = hidHideActiveStateBeforeManagedSession;
            }

            if (sessionIds.Count == 0 && persistentIds.Count == 0 && restoreActiveState is null) return;

            try
            {
                using (HidHideAPIDevice hidHideDevice = openHidHide(true))
                {
                    if (!hidHideDevice.IsOpen())
                    {
                        StartupDiag("Could not open HidHide while releasing managed controllers; cleanup will be retried");
                        return;
                    }

                    bool sessionReleased = sessionIds.Count == 0;
                    if (sessionIds.Count > 0)
                    {
                        sessionReleased = hidHideDevice.ClearSessionBlacklist();
                        StartupDiag(sessionReleased
                            ? $"Released {sessionIds.Count} {ProductInfo.ProductName}-managed HidHide session entries"
                            : "HidHide session release failed; cleanup will be retried");
                    }

                    bool persistentReleased = persistentIds.Count == 0;
                    List<string> current = null;
                    if (persistentIds.Count > 0 &&
                        !hidHideDevice.TryGetBlacklist(out current))
                    {
                        StartupDiag("HidHide blacklist could not be read; cleanup will be retried");
                    }
                    else if (persistentIds.Count > 0)
                    {
                        List<string> instances = current
                            .Where(item => !string.IsNullOrWhiteSpace(item))
                            .ToList();

                        int removed = instances.RemoveAll(item =>
                            persistentIds.Any(managed => string.Equals(managed, item, StringComparison.OrdinalIgnoreCase)));

                        persistentReleased = removed == 0 || hidHideDevice.SetBlacklist(instances);
                        if (removed > 0 && persistentReleased)
                        {
                            StartupDiag($"Released {removed} {ProductInfo.ProductName}-managed HidHide blacklist entries");
                        }
                        else if (!persistentReleased)
                        {
                            StartupDiag("HidHide persistent blacklist release failed; cleanup will be retried");
                        }
                    }

                    bool activeStateRestored = restoreActiveState != false;
                    if (restoreActiveState == false)
                    {
                        activeStateRestored = hidHideDevice.SetActiveState(false);
                        if (!activeStateRestored)
                        {
                            StartupDiag("HidHide cloaking state restore failed; cleanup will be retried");
                        }
                    }

                    lock (hidHideSessionLock)
                    {
                        if (sessionReleased)
                        {
                            hidHideSessionManagedInstanceIds.ExceptWith(sessionIds);
                        }

                        if (persistentReleased)
                        {
                            hidHidePersistentManagedInstanceIds.ExceptWith(persistentIds);
                            HidHideOwnershipLocked().RemoveHiddenDevices(persistentIds);
                        }

                        if (activeStateRestored)
                        {
                            HidHideOwnershipLocked().SetCloakingBefore(null);
                        }

                        if (activeStateRestored &&
                            hidHideSessionManagedInstanceIds.Count == 0 &&
                            hidHidePersistentManagedInstanceIds.Count == 0)
                        {
                            hidHideActiveStateBeforeManagedSession = null;
                        }
                    }

                    UpdateHidHideAttributes();
                }
            }
            catch (Exception ex)
            {
                StartupDiag($"ReleaseHidHideManagedDevices exception {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void EnsureHidHideForVirtualOutput(int index, DS4Device device, OutContType contType)
        {
            contType = contType.Normalize();
            if (device == null || !DS4Devices.isExclusiveMode)
            {
                return;
            }

            if (!ViiperOutDevice.IsViiperType(contType))
            {
                return;
            }

            if (EnsureHidHideSessionForDevice(device))
            {
                ChangeExclusiveStatus(device);
                StartupDiag($"HidHide virtual-output containment ready index={index} type={contType}");
            }
            else if (ViiperOutDevice.IsViiperType(contType) && !device.isExclusive())
            {
                // An exclusive open already hides the pad from games; the
                // warning used to fire on every connect in that case too.
                LogDebug($"VIIPER {contType} output is active but the physical {device.DisplayName} could not be hidden with HidHide. Games may detect both the physical controller and the virtual controller.", true);
            }
        }

        /// <summary>
        /// A VIIPER Sony output is a complete USB/IP HID, so an instance path
        /// accidentally retained in HidHide's persistent blacklist makes the
        /// virtual controller healthy and writable inside DS4Windows while it
        /// is invisible to games. Remove only paths that are, at this moment, on
        /// the usbip port of one of our outputs; physical controllers stay cloaked.
        /// </summary>
        private void EnsureHidHideDoesNotCloakVirtualSonyOutputs(
            IReadOnlyCollection<string> devicePaths)
        {
            if (!Global.hidHideInstalled || devicePaths == null ||
                devicePaths.Count == 0)
            {
                return;
            }

            List<string> confirmedPaths = devicePaths
                .Where(DS4Devices.IsConfirmedOwnVirtualSonyOutput)
                .ToList();
            if (confirmedPaths.Count != devicePaths.Count)
            {
                StartupDiag(
                    $"HidHide exemption refused {devicePaths.Count - confirmedPaths.Count} path(s) not confirmed as an owned VIIPER virtual Sony output");
            }

            HashSet<string> instanceIds = new HashSet<string>(
                confirmedPaths.Select(Global.GetInstanceIdFromDevicePath)
                    .Where(instanceId => !string.IsNullOrWhiteSpace(instanceId)),
                StringComparer.OrdinalIgnoreCase);
            if (instanceIds.Count == 0)
            {
                return;
            }

            try
            {
                using (HidHideAPIDevice hidHideDevice = new HidHideAPIDevice())
                {
                    if (!hidHideDevice.IsOpen())
                    {
                        StartupDiag(
                            "Could not open HidHide while exempting a VIIPER virtual Sony output");
                        return;
                    }

                    if (!hidHideDevice.TryGetBlacklist(out List<string> current))
                    {
                        StartupDiag(
                            "HidHide blacklist could not be read while exempting a VIIPER virtual Sony output");
                        return;
                    }

                    List<string> blacklist = current
                        .Where(item => !string.IsNullOrWhiteSpace(item))
                        .ToList();

                    // An output can be removed while HidHide was being opened and
                    // read, so ask once more right before writing.
                    instanceIds = new HashSet<string>(
                        confirmedPaths
                            .Where(DS4Devices.IsOwnVirtualSonyOutputStillOwned)
                            .Select(Global.GetInstanceIdFromDevicePath)
                            .Where(instanceId => !string.IsNullOrWhiteSpace(instanceId)),
                        StringComparer.OrdinalIgnoreCase);
                    int removed = blacklist.RemoveAll(item =>
                        instanceIds.Contains(item));
                    if (removed == 0)
                    {
                        return;
                    }

                    if (!hidHideDevice.SetBlacklist(blacklist))
                    {
                        StartupDiag(
                            $"HidHide failed to exempt {removed} VIIPER virtual Sony output entr{(removed == 1 ? "y" : "ies")}");
                        return;
                    }

                    lock (hidHideSessionLock)
                    {
                        hidHidePersistentManagedInstanceIds.ExceptWith(instanceIds);
                        HidHideOwnershipLocked().RemoveHiddenDevices(instanceIds);
                    }

                    StartupDiag(
                        $"HidHide exempted {removed} VIIPER virtual Sony output entr{(removed == 1 ? "y" : "ies")}: {string.Join(", ", instanceIds)}");
                    UpdateHidHideAttributes();
                }
            }
            catch (Exception ex)
            {
                StartupDiag(
                    $"HidHide VIIPER virtual-output exemption failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void TestQueueBus(Action temp)
        {
            eventDispatcher.BeginInvoke(() =>
            {
                temp?.Invoke();
            });
        }

        public void ChangeUDPStatus(bool state, bool openPort = true)
        {

            if (state && _udpServer == null)
            {
                udpChangeStatus = true;
                TestQueueBus(() =>
                {
                    _udpServer = new UdpServer(GetPadDetailForIdx);
                    if (openPort)
                    {
                        // Change thread affinity of object to have normal priority
                        Task.Run(() =>
                        {
                            var UDP_SERVER_PORT = Global.getUDPServerPortNum();
                            var UDP_SERVER_LISTEN_ADDRESS = Global.getUDPServerListenAddress();

                            try
                            {
                                _udpServer.Start(UDP_SERVER_PORT, UDP_SERVER_LISTEN_ADDRESS);
                                LogDebug($"UDP server listening on address {UDP_SERVER_LISTEN_ADDRESS} port {UDP_SERVER_PORT}");
                            }
                            catch (System.Net.Sockets.SocketException ex)
                            {
                                var errMsg = String.Format("Couldn't start UDP server on address {0}:{1}, outside applications won't be able to access pad data ({2})", UDP_SERVER_LISTEN_ADDRESS, UDP_SERVER_PORT, ex.SocketErrorCode);

                                LogDebug(errMsg, true);
                                AppLogger.LogToTray(errMsg, true, true);
                            }
                        }).Wait();
                    }

                    udpChangeStatus = false;
                });
            }
            else if (!state && _udpServer != null)
            {
                TestQueueBus(() =>
                {
                    udpChangeStatus = true;
                    _udpServer.Stop();
                    _udpServer = null;
                    AppLogger.LogToGui("Closed UDP server", false);
                    udpChangeStatus = false;

                    for (int i = 0; i < UdpServer.NUMBER_SLOTS; i++)
                    {
                        ResetUdpSmoothingFilters(i);
                    }
                });
            }
        }

        public void ChangeOSCListenerStatus(bool state)
        {
            if (state)
            {
                // The callback runs on the listener's own thread, so an
                // exception there ended the whole app: an OSC bundle failed the
                // cast, and a short address, a missing argument or an
                // out-of-range controller number indexed past an array -
                // any sender can cause those. An unreadable packet
                // is now dropped and reported once per session. A port that is
                // already taken no longer aborts the controller service start.
                try
                {
                    oscListener = new OscListener(Global.getOSCServerPortNum(),
                        Global.isOSCServerOpenToNetwork(),
                        packet => oscCallback(packet), LogUnreadableOsc);
                }
                catch (Exception e)
                {
                    oscListener = null;
                    AppLogger.LogToGui($"The OSC server could not start on port {Global.getOSCServerPortNum()}: {e.Message}", true);
                    return;
                }

                AppLogger.LogToGui("OSC LISTENER STARTED AT PORT: " + Global.getOSCServerPortNum(), false);
                if (Global.TakeOSCServerNetworkNotice())
                {
                    AppLogger.LogToGui("The OSC server now accepts messages from this PC only. " +
                        "To send commands from a phone or another computer, turn on " +
                        "\"Accept messages from other devices\" under Settings > Advanced settings.", true);
                }
            }
            else if (oscListener != null)
            {
                oscListener.Close();
                oscListener = null;
                AppLogger.LogToGui("OSC LISTENER STOPPED", false);
            }
        }

        private int oscUnreadablePacketLogged;

        private void LogUnreadableOsc(Exception e)
        {
            if (Interlocked.Exchange(ref oscUnreadablePacketLogged, 1) == 0)
            {
                AppLogger.LogToGui("Ignored an OSC message that could not be read: " + e.Message, false);
            }
        }

        public void ChangeOSCSenderStatus(bool state)
        {
            if (state)
            {
                // A bad address or port used to throw out of ControlService.Start
                // and leave the Start/Stop button disabled.
                try
                {
                    oscSender = new UDPSender(Global.getOSCSenderAddress(), Global.getOSCSenderPortNum());
                }
                catch (Exception e)
                {
                    oscSender = null;
                    AppLogger.LogToGui($"The OSC sender could not start for {Global.getOSCSenderAddress()} port {Global.getOSCSenderPortNum()}: {e.Message}", true);
                    return;
                }

                AppLogger.LogToGui("OSC SENDER STARTED AT IP: " + Global.getOSCSenderAddress() + " PORT: " + Global.getOSCSenderPortNum(), false);
            }
            else
            {
                AppLogger.LogToGui("OSC SENDER STOPPED", false);
                // Clear the field first: controller input threads send through it.
                UDPSender sender = oscSender;
                oscSender = null;
                sender?.Close();
            }
        }

        private int oscSendFailureLogged;

        /// <summary>
        /// Sends from controller input threads. A sender closed by the Settings
        /// switch mid-report, or a network error to a LAN target (Wi-Fi drop),
        /// used to throw on the input thread and end the process.
        /// </summary>
        private void SendOsc(OscMessage message)
        {
            UDPSender sender = oscSender;
            if (sender == null)
            {
                return;
            }

            try
            {
                sender.Send(message);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException ||
                ex is ObjectDisposedException || ex is NullReferenceException ||
                ex is InvalidOperationException)
            {
                if (Interlocked.Exchange(ref oscSendFailureLogged, 1) == 0)
                {
                    AppLogger.LogToGui($"OSC send to {Global.getOSCSenderAddress()} failed: {ex.Message}. Later failures are not logged.", true);
                }
            }
        }

        public void ChangeMotionEventStatus(bool state)
        {
            IEnumerable<DS4Device> devices = DS4Devices.getDS4Controllers();
            if (state)
            {
                foreach (DS4Device dev in devices)
                {
                    // Bind to the controller's slot, as the connect path does. The
                    // enumeration position used here pointed at an empty slot when
                    // slot 1 was free, and the first motion report then threw on
                    // the controller's input thread.
                    int slot = dev.DeviceSlotNumber;
                    dev.queueEvent(() =>
                    {
                        if (slot >= 0 && slot < UdpServer.NUMBER_SLOTS)
                        {
                            PrepareDevUDPMotion(dev, slot);
                        }
                    });
                }
            }
            else
            {
                foreach (DS4Device dev in devices)
                {
                    dev.queueEvent(() =>
                    {
                        if (dev.MotionEvent != null)
                        {
                            dev.Report -= dev.MotionEvent;
                            dev.MotionEvent = null;
                        }
                    });
                }
            }
        }

        private bool udpChangeStatus = false;
        public bool changingUDPPort = false;
        public async void UseUDPPort()
        {
            changingUDPPort = true;
            IEnumerable<DS4Device> devices = DS4Devices.getDS4Controllers();
            foreach (DS4Device dev in devices)
            {
                dev.queueEvent(() =>
                {
                    if (dev.MotionEvent != null)
                    {
                        dev.Report -= dev.MotionEvent;
                    }
                });
            }

            await Task.Delay(100);

            var UDP_SERVER_PORT = Global.getUDPServerPortNum();
            var UDP_SERVER_LISTEN_ADDRESS = Global.getUDPServerListenAddress();

            try
            {
                _udpServer.Start(UDP_SERVER_PORT, UDP_SERVER_LISTEN_ADDRESS);
                foreach (DS4Device dev in devices)
                {
                    dev.queueEvent(() =>
                    {
                        if (dev.MotionEvent != null)
                        {
                            dev.Report += dev.MotionEvent;
                        }
                    });
                }
                LogDebug($"UDP server listening on address {UDP_SERVER_LISTEN_ADDRESS} port {UDP_SERVER_PORT}");
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                var errMsg = String.Format("Couldn't start UDP server on address {0}:{1}, outside applications won't be able to access pad data ({2})", UDP_SERVER_LISTEN_ADDRESS, UDP_SERVER_PORT, ex.SocketErrorCode);

                LogDebug(errMsg, true);
                AppLogger.LogToTray(errMsg, true, true);
            }

            changingUDPPort = false;
        }

        private void WarnExclusiveModeFailure(DS4Device device, bool hiddenByHidHide)
        {
            bool firstTrayNotice;
            lock (exclusiveRefusalLock)
            {
                // The HID handle's own mode: device.isExclusive() also reads true
                // once HidHide has hidden the pad (status HidHideAffected, set just
                // before this runs), which suppressed the warning in exactly the
                // case where another program still had the pad open.
                if (!exclusiveOpenRefusedPaths.Remove(device.HidDevice.DevicePath) ||
                    device.HidDevice.IsExclusive)
                {
                    return;
                }

                firstTrayNotice = exclusiveRefusalTrayShown.Add(device.getMacAddress());
            }

            string controllerName = $"{device.DisplayName} ({device.getMacAddress()})";
            IReadOnlyList<string> running = ControllerHolderHint.RunningKnownPrograms();
            string message = hiddenByHidHide
                ? ControllerHolderHint.BuildHidHideMessage(controllerName, running)
                : ControllerHolderHint.BuildMessage(controllerName, running);
            LogDebug(message, true);
            if (firstTrayNotice)
            {
                AppLogger.LogToTray(message, true);
            }
        }

        public void AssignInitialDevices()
        {
            foreach (OutSlotDevice slotDevice in outputslotMan.OutputSlots)
            {
                if (slotDevice.CurrentReserveStatus ==
                    OutSlotDevice.ReserveStatus.Permanent)
                {
                    OutputDevice outDevice = EstablishOutDevice(0, slotDevice.PermanentType);
                    outputslotMan.DeferredPlugin(outDevice, -1, "", outputDevices, slotDevice.PermanentType, slotDevice.Index);
                }
            }
            /*OutSlotDevice slotDevice =
                outputslotMan.FindExistUnboundSlotType(OutContType.X360);

            if (slotDevice == null)
            {
                slotDevice = outputslotMan.FindOpenSlot();
                slotDevice.CurrentReserveStatus = OutSlotDevice.ReserveStatus.Permanent;
                slotDevice.PermanentType = OutContType.X360;
                OutputDevice outDevice = EstablishOutDevice(0, OutContType.X360);
                Xbox360OutDevice tempXbox = outDevice as Xbox360OutDevice;
                outputslotMan.DeferredPlugin(tempXbox, -1, outputDevices, OutContType.X360);
            }
            */

            /*slotDevice = outputslotMan.FindExistUnboundSlotType(OutContType.X360);
            if (slotDevice == null)
            {
                slotDevice = outputslotMan.FindOpenSlot();
                slotDevice.CurrentReserveStatus = OutSlotDevice.ReserveStatus.Permanent;
                slotDevice.DesiredType = OutContType.X360;
                OutputDevice outDevice = EstablishOutDevice(1, OutContType.X360);
                Xbox360OutDevice tempXbox = outDevice as Xbox360OutDevice;
                outputslotMan.DeferredPlugin(tempXbox, 1, outputDevices);
            }*/
        }

        private OutputDevice EstablishOutDevice(int index, OutContType contType)
        {
            contType = contType.Normalize();
            StartupDiag($"EstablishOutDevice begin index={index} contType={contType}");
            OutputDevice temp = outputslotMan.AllocateController(contType);
            if (temp is ViiperOutDevice viiperOutput)
            {
                viiperOutput.OutputFailed += VirtualOutput_Failed;
            }
            StartupDiag($"EstablishOutDevice end index={index} contType={contType} result={temp?.GetType().Name ?? "null"}");
            return temp;
        }

        public void AttachNewUnboundOutDev(OutContType contType)
        {
            contType = contType.Normalize();
            OutSlotDevice slotDevice = outputslotMan.FindOpenSlot();
            if (slotDevice != null &&
                slotDevice.CurrentAttachedStatus == OutSlotDevice.AttachedStatus.UnAttached)
            {
                OutputDevice outDevice = EstablishOutDevice(-1, contType);
                outputslotMan.DeferredPlugin(outDevice, -1, "", outputDevices, contType);
            }
        }

        public void AttachUnboundOutDev(OutSlotDevice slotDevice, OutContType contType)
        {
            contType = contType.Normalize();
            if (slotDevice.CurrentAttachedStatus == OutSlotDevice.AttachedStatus.UnAttached &&
                slotDevice.CurrentInputBound == OutSlotDevice.InputBound.Unbound)
            {
                OutputDevice outDevice = EstablishOutDevice(-1, contType);
                outputslotMan.DeferredPlugin(outDevice, -1, "", outputDevices, contType, slotDevice.Index);
            }
        }

        /// <summary>
        /// Puts a new device of the same kind into a slot whose device stopped
        /// working. Returns the slot, or null when there is none or the new
        /// device could not be created.
        /// </summary>
        private OutSlotDevice ReplaceLostSlotDevice(OutSlotDevice slotDevice, OutContType contType)
        {
            if (slotDevice == null)
            {
                return null;
            }

            if (slotDevice.OutputDevice is OutputDevice lost)
            {
                outputslotMan.DeferredRemoval(lost, -1, outputDevices, true);
            }

            outputslotMan.DeferredPlugin(EstablishOutDevice(-1, contType), -1, "",
                outputDevices, contType, slotDevice.Index);
            return slotDevice.OutputDevice != null ? slotDevice : null;
        }

        public void DetachUnboundOutDev(OutSlotDevice slotDevice)
        {
            if (slotDevice.CurrentInputBound == OutSlotDevice.InputBound.Unbound)
            {
                OutputDevice dev = slotDevice.OutputDevice;
                string tempType = dev.GetDeviceType();
                slotDevice.CurrentInputBound = OutSlotDevice.InputBound.Unbound;
                outputslotMan.DeferredRemoval(dev, -1, outputDevices, false);
            }
        }

        public void PluginOutDev(int index, DS4Device device)
        {
            OutContType contType = Global.OutContType[index].Normalize();
            Global.OutContType[index] = contType;
            Global.outDevTypeTemp[index] = Global.outDevTypeTemp[index].Normalize();
            StartupDiag($"PluginOutDev enter index={index} contType={contType} useDInputOnly={useDInputOnly[index]} profileDInputOnly={getDInputOnly(index)}");

            OutSlotDevice slotDevice = null;
            if (!getDInputOnly(index))
            {
                slotDevice = outputslotMan.FindExistUnboundSlotType(contType);
                if (slotDevice == null && useDInputOnly[index])
                {
                    slotDevice = ReplaceLostSlotDevice(
                        outputslotMan.FindLostUnboundSlotType(contType), contType);
                }
                StartupDiag($"PluginOutDev existingSlot index={index} found={slotDevice != null} slot={(slotDevice != null ? slotDevice.Index + 1 : 0)}");
            }

            if (useDInputOnly[index])
            {
                EnsureHidHideForVirtualOutput(index, device, contType);

                bool success = false;
                if (ViiperOutDevice.IsViiperType(contType))
                {
                    activeOutDevType[index] = contType;
                    if (slotDevice == null)
                    {
                        slotDevice = outputslotMan.FindOpenSlot();
                        if (slotDevice != null)
                        {
                            OutputDevice tempViiper = EstablishOutDevice(index, contType);
                            outputslotMan.DeferredPlugin(tempViiper, index,
                                $"{device.DisplayName} [{device.MacAddress}]", outputDevices, contType);
                            // Another controller may have taken the slot found
                            // above in the meantime. Ask which one it got.
                            slotDevice = outputslotMan.GetOutSlotDevice(tempViiper);
                            success = slotDevice != null;
                        }
                        else
                        {
                            LogDebug("Failed. No open output slot found");
                        }
                    }
                    else
                    {
                        slotDevice.BindInput(index, $"{device.DisplayName} [{device.MacAddress}]");
                        outputDevices[index] = slotDevice.OutputDevice;
                        slotDevice.CurrentType = contType;
                        success = true;
                    }
                }

                if (success && slotDevice.OutputDevice != null)
                {
                    LogDebug($"Associated input controller #{index + 1} ({device.DisplayName}) to virtual {slotDevice.CurrentType.ToDisplayName()} Controller in{(slotDevice.PermanentType != OutContType.None ? " permanent" : "")} output slot #{slotDevice.Index + 1}");
                    useDInputOnly[index] = false;
                    StartupDiag($"PluginOutDev success index={index} slot={slotDevice.Index + 1} output={slotDevice.OutputDevice.GetDeviceType()}");
                }
                else
                {
                    LogDebug("Failed. No output device was associated");
                    StartupDiag($"PluginOutDev failed index={index} success={success} slotNull={slotDevice == null} slotOutputNull={slotDevice?.OutputDevice == null}");
                }
            }
            else
            {
                StartupDiag($"PluginOutDev skipped index={index} useDInputOnly=false");
            }
        }

        public void UnplugOutDev(int index, DS4Device device, bool immediate = false, bool force = false)
        {
            if (!useDInputOnly[index])
            {
                try
                {
                    //OutContType contType = Global.OutContType[index];
                    OutputDevice dev = outputDevices[index];
                    OutSlotDevice slotDevice = outputslotMan.GetOutSlotDevice(dev);
                    if (dev != null && slotDevice != null)
                    {
                        string tempType = slotDevice.CurrentType.ToDisplayName();
                        LogDebug($"Disassociated virtual {tempType} Controller in{(slotDevice.CurrentReserveStatus == OutSlotDevice.ReserveStatus.Permanent ? " permanent" : "")} output slot #{slotDevice.Index + 1} from input controller #{index + 1} ({device.DisplayName})", false);

                        OutContType currentType = activeOutDevType[index];
                        outputDevices[index] = null;
                        activeOutDevType[index] = OutContType.None;
                        if ((slotDevice.CurrentAttachedStatus == OutSlotDevice.AttachedStatus.Attached &&
                            slotDevice.CurrentReserveStatus == OutSlotDevice.ReserveStatus.Dynamic) || force)
                        {
                            //slotDevice.CurrentInputBound = OutSlotDevice.InputBound.Unbound;
                            outputslotMan.DeferredRemoval(dev, index, outputDevices, immediate);
                        }
                        else if (slotDevice.CurrentAttachedStatus == OutSlotDevice.AttachedStatus.Attached)
                        {
                            slotDevice.UnbindInput();
                            dev.ResetState();
                            dev.RemoveFeedbacks();
                        }
                        //dev.Disconnect();
                        //LogDebug(tempType + " Controller # " + (index + 1) + " unplugged");
                    }
                }
                finally
                {
                    outputDevices[index] = null;
                    activeOutDevType[index] = OutContType.None;
                    useDInputOnly[index] = true;
                }
            }
        }

        public bool Start(bool showlog = true)
        {
            StartupDiag($"ControlService.Start enter showlog={showlog} running={running} inServiceTask={inServiceTask} admin={Global.IsAdministrator()}");
            inServiceTask = true;
            ServiceStopping = false;
            {
                // Initialize output KBM handler at start of ControlService
                StartupDiag("ControlService.Start before InitOutputKBMHandler");
                InitOutputKBMHandler();
                StartupDiag($"ControlService.Start after InitOutputKBMHandler handler={Global.outputKBMHandler?.GetFullDisplayName()}");

                if (showlog)
                    LogDebug(DS4WinWPF.Properties.Resources.Starting);

                bool runningAsAdmin = Global.IsAdministrator();
                if (Global.outputKBMHandler.GetIdentifier() != FakerInputHandler.IDENTIFIER && !runningAsAdmin)
                {
                    // Verbose diagnostics only. As a normal log line this
                    // warned on every start for everyone who is not admin
                    // (the required setup) and pointed at another product's
                    // site. The explanation lives in USERGUIDE.md >
                    // Troubleshooting ("Keyboard or mouse output does not
                    // reach an app").
                    StartupDiag("SendInput cannot reach apps running as administrator while " +
                        ProductInfo.ProductName + " runs without admin rights (Windows UIPI).");
                }

                LogDebug($"Using output KB+M handler: {Global.outputKBMHandler.GetFullDisplayName()}");

                // Probed, not proclaimed: this is the same status the Settings
                // card reads, so the log cannot claim a backend the UI says is
                // missing.
                // DS4Windows paused 2 s here on every start, after connecting
                // to ViGEmBus; with that gone it only delayed controllers,
                // including on every restart. The one thing worth waiting for
                // now is a backend Thrum launched moments ago (at startup),
                // which virtual outputs plugged below need to be answering.
                StartupDiag("Viiper recent-start wait begin");
                bool waitedServerUp = ViiperSetupManager.WaitForRecentlyStartedServer(TimeSpan.FromSeconds(2));
                StartupDiag($"Viiper recent-start wait end answered={waitedServerUp}");

                StartupDiag("Viiper status probe begin");
                ViiperPrerequisiteStatus viiperStatus = ViiperSetupManager.GetStatus();
                StartupDiag($"Viiper status probe end ready={viiperStatus.Ready} helper={viiperStatus.ViiperInstalled} usbip={viiperStatus.UsbipInstalled} server={viiperStatus.ServerRunning}");
                LogDebug(viiperStatus.StartupLogLine);

                // Lifecycle invariant (d): a session that dies hard leaves its
                // backend and pads running, and the next session - this one -
                // correctly refuses to touch them. That refusal must not be
                // silent, or the user is left with a stale virtual controller
                // and no lead. One warning line, pointing at the card that can
                // act on it.
                ViiperUnownedBackendReport unownedBackend =
                    ViiperSetupManager.AssessUnownedBackend(viiperStatus.ServerRunning);
                if (unownedBackend.State == ViiperUnownedBackendState.UnownedInUse)
                {
                    LogDebug("A VIIPER backend " + ProductInfo.ProductName +
                        " does not manage is running and holding " +
                        unownedBackend.DescribeHoldings() +
                        ". If these are leftovers of a session that did not exit cleanly, " +
                        "Settings > VIIPER Virtual Controller Support > Backend process can stop it.",
                        true);
                }

                DS4Devices.isExclusiveMode = getUseExclusiveMode(); //Re-enable Exclusive Mode

                StartupDiag($"UpdateHidHiddenAttributes begin exclusive={DS4Devices.isExclusiveMode}");
                UpdateHidHiddenAttributes();
                StartupDiag("UpdateHidHiddenAttributes end");

                if (showlog)
                {
                    LogDebug(DS4WinWPF.Properties.Resources.SearchingController);
                    LogDebug(DS4Devices.isExclusiveMode ? DS4WinWPF.Properties.Resources.UsingExclusive : DS4WinWPF.Properties.Resources.UsingShared);
                }

                if (isUsingOSCServer() && oscListener == null)
                {
                    StartupDiag("OSC listener start begin");
                    ChangeOSCListenerStatus(true);
                    StartupDiag("OSC listener start requested");
                }

                if (isUsingOSCSender() && oscSender == null)
                {
                    StartupDiag("OSC sender start begin");
                    ChangeOSCSenderStatus(true);
                    StartupDiag("OSC sender start requested");
                }

                if (isUsingUDPServer() && _udpServer == null)
                {
                    StartupDiag("UDP change-status start begin");
                    ChangeUDPStatus(true, false);
                    while (udpChangeStatus == true)
                    {
                        Thread.SpinWait(500);
                    }
                    StartupDiag("UDP change-status start end");
                }

                try
                {
                    loopControllers = true;
                    StartupDiag("AssignInitialDevices begin");
                    AssignInitialDevices();
                    StartupDiag("AssignInitialDevices end");

                    // This used to detach "stale" local VIIPER imports before
                    // HID discovery so a force-closed prior session's output
                    // could not be ingested as an input and recursed on. It
                    // detaches nothing now: identified only by controller
                    // VID/PID and a localhost URL, another application's live
                    // virtual pad is indistinguishable from a leftover, and on
                    // 2026-07-31 the sweep disconnected one mid-game. The pass
                    // runs purely for its log line — any unmanaged local
                    // import is named, with a pointer to the Settings
                    // backend-process card, which can attribute leftovers and
                    // clear them with consent. The self-ingestion case that
                    // motivated the old detach is closed at the correct layer
                    // instead: input discovery refuses any pad attached
                    // through the usbip-win2 controller
                    // (UsbipAttachedInputPolicy), which needs no memory of who
                    // created it. Without usbip-win2 there is nothing to
                    // observe, and querying anyway logged a WARN on every
                    // start for everyone who never installed it.
                    if (viiperStatus.UsbipInstalled)
                        ViiperUsbipPortManager.ObserveLocalImports();

                    StartupDiag("DS4Devices.findControllers dispatch begin");
                    eventDispatcher.Invoke(() =>
                    {
                        DS4Devices.findControllers();
                    });
                    StartupDiag("DS4Devices.findControllers dispatch end");

                    IEnumerable<DS4Device> devices = DS4Devices.getDS4Controllers();
                    int numControllers = devices.Count();
                    StartupDiag($"DS4Devices.getDS4Controllers count={numControllers}");
                    activeControllers = numControllers;
                    DS4LightBar.defaultLight = false;
                    int i = 0;
                    InputDevices.JoyConDevice tempPrimaryJoyDev = null;
                    for (var devEnum = devices.GetEnumerator();
                        devEnum.MoveNext() && loopControllers; i++)
                    {
                        DS4Device device = devEnum.Current;
                        StartupDiag($"Prepare controller loop index={i} type={device.DeviceType} display={device.DisplayName} mac={device.MacAddress} conn={device.ConnectionType} synced={device.isSynced()} primary={device.PrimaryDevice}");

                        StartupDiag($"BeginPrepareConnectedInputController begin index={i}");
                        BeginPrepareConnectedInputController(device, showlog: true);
                        StartupDiag($"BeginPrepareConnectedInputController end index={i}");

                        if (deviceOptions.JoyConDeviceOpts.LinkedMode == JoyConDeviceOptions.LinkMode.Joined)
                        {
                            if ((device.DeviceType == InputDevices.InputDeviceType.JoyConL ||
                                device.DeviceType == InputDevices.InputDeviceType.JoyConR) && device.PerformStateMerge)
                            {
                                if (tempPrimaryJoyDev == null)
                                {
                                    tempPrimaryJoyDev = device as InputDevices.JoyConDevice;
                                }
                                else
                                {
                                    InputDevices.JoyConDevice currentJoyDev = device as InputDevices.JoyConDevice;
                                    tempPrimaryJoyDev.JointDevice = currentJoyDev;
                                    currentJoyDev.JointDevice = tempPrimaryJoyDev;

                                    tempPrimaryJoyDev.JointState = currentJoyDev.JointState;

                                    InputDevices.JoyConDevice parentJoy = tempPrimaryJoyDev;
                                    tempPrimaryJoyDev.Removal += (sender, args) =>
                                    {
                                        currentJoyDev.JointDevice = null;
                                    };
                                    currentJoyDev.Removal += (sender, args) =>
                                    {
                                        parentJoy.JointDevice = null;
                                    };

                                    tempPrimaryJoyDev = null;
                                }
                            }
                        }

                        DS4Controllers[i] = device;
                        device.DeviceSlotNumber = i;
                        StartupDiag($"PrepareConnectedInputControllerSettingEvents begin index={i}");
                        PrepareConnectedInputControllerSettingEvents(numControllers, device, index: i);
                        StartupDiag($"PrepareConnectedInputControllerSettingEvents end index={i}");

                        if (i >= CURRENT_DS4_CONTROLLER_LIMIT) // out of Xinput devices!
                            break;
                    }
                }
                catch (Exception e)
                {
                    StartupDiag($"ControlService.Start managed exception {e.GetType().Name}: {e.Message}");
                    LogDebug(e.Message, true);
                    AppLogger.LogToTray(e.Message, true);
                }

                StartupDiag("ControlService.Start setting running=true");
                running = true;
                StartGameBarStateTimer();

                if (_udpServer != null)
                {
                    //var UDP_SERVER_PORT = 26760;
                    var UDP_SERVER_PORT = Global.getUDPServerPortNum();
                    var UDP_SERVER_LISTEN_ADDRESS = Global.getUDPServerListenAddress();

                    try
                    {
                        StartupDiag($"UDP server Start begin address={UDP_SERVER_LISTEN_ADDRESS} port={UDP_SERVER_PORT}");
                        _udpServer.Start(UDP_SERVER_PORT, UDP_SERVER_LISTEN_ADDRESS);
                        LogDebug($"UDP server listening on address {UDP_SERVER_LISTEN_ADDRESS} port {UDP_SERVER_PORT}");
                        StartupDiag("UDP server Start end");
                    }
                    catch (System.Net.Sockets.SocketException ex)
                    {
                        StartupDiag($"UDP server Start exception {ex.SocketErrorCode}: {ex.Message}");
                        var errMsg = string.Format("Couldn't start UDP server on address {0}:{1}, outside applications won't be able to access pad data ({2})", UDP_SERVER_LISTEN_ADDRESS, UDP_SERVER_PORT, ex.SocketErrorCode);

                        LogDebug(errMsg, true);
                        AppLogger.LogToTray(errMsg, true, true);
                    }
                }
            }
            inServiceTask = false;
            runHotPlug = true;
            StartupDiag("ControlService.Start before ServiceStarted events");
            ServiceStarted?.Invoke(this, EventArgs.Empty);
            RunningChanged?.Invoke(this, EventArgs.Empty);
            StartupDiag("ControlService.Start after RunningChanged");
            using var process = Process.GetCurrentProcess();
            // Clamped: an out-of-range saved value threw here after the service
            // had already reported itself started.
            process.PriorityClass = MainWindow.PriorityForSetting(Global.ProcessPriority);
            StartupDiag($"ControlService.Start exit priority={process.PriorityClass}");
            return true;
        }

        private void PrepareDevUDPMotion(DS4Device device, int index)
        {
            int tempIdx = index;
            DS4Device.ReportHandler<EventArgs> tempEvnt = (sender, args) =>
            {
                DualShockPadMeta padDetail = new DualShockPadMeta();
                GetPadDetailForIdx(tempIdx, ref padDetail);
                DS4State stateForUdp = TempState[tempIdx];

                CurrentState[tempIdx].CopyTo(stateForUdp);
                if (Global.IsUsingUDPServerSmoothing())
                {
                    if (stateForUdp.elapsedTime == 0)
                    {
                        // No timestamp was found. Exit out of routine
                        return;
                    }

                    double rate = 1.0 / stateForUdp.elapsedTime;
                    OneEuroFilter3D accelFilter = udpEuroPairAccel[tempIdx];
                    stateForUdp.Motion.accelXG = accelFilter.axis1Filter.Filter(stateForUdp.Motion.accelXG, rate);
                    stateForUdp.Motion.accelYG = accelFilter.axis2Filter.Filter(stateForUdp.Motion.accelYG, rate);
                    stateForUdp.Motion.accelZG = accelFilter.axis3Filter.Filter(stateForUdp.Motion.accelZG, rate);

                    OneEuroFilter3D gyroFilter = udpEuroPairGyro[tempIdx];
                    stateForUdp.Motion.angVelYaw = gyroFilter.axis1Filter.Filter(stateForUdp.Motion.angVelYaw, rate);
                    stateForUdp.Motion.angVelPitch = gyroFilter.axis2Filter.Filter(stateForUdp.Motion.angVelPitch, rate);
                    stateForUdp.Motion.angVelRoll = gyroFilter.axis3Filter.Filter(stateForUdp.Motion.angVelRoll, rate);
                }

                _udpServer?.NewReportIncoming(ref padDetail, stateForUdp, udpOutBuffers[tempIdx]);
            };

            device.MotionEvent = tempEvnt;
            device.Report += tempEvnt;
        }

        private void CheckQuickCharge(object sender, EventArgs e)
        {
            DS4Device device = sender as DS4Device;
            if (device.ConnectionType == ConnectionType.BT && getQuickCharge() &&
                device.Charging)
            {
                // Set disconnect flag here. Later Hotplug event will check
                // for presence of flag and remove the device then
                device.ReadyQuickChargeDisconnect = true;
            }
        }

        public void PrepareAbort()
        {
            for (int i = 0, arlength = DS4Controllers.Length; i < arlength; i++)
            {
                DS4Device tempDevice = DS4Controllers[i];
                if (tempDevice != null)
                {
                    tempDevice.PrepareAbort();
                }
            }
        }

        public bool Stop(bool showlog = true, bool immediateUnplug = false)
        {
            StartupDiag($"ControlService.Stop enter showlog={showlog} immediate={immediateUnplug} running={running}");
            if (running)
            {
                ServiceStopping = true;
                running = false;
                runHotPlug = false;
                inServiceTask = true;
                StopOutputRecovery();
                StopGameBarStateTimer();
                StopAllGameBarCompatibilityOutputs();
                StartupDiag("ControlService.Stop PreServiceStop begin");
                PreServiceStop?.Invoke(this, EventArgs.Empty);
                StartupDiag("ControlService.Stop PreServiceStop end");

                if (showlog)
                    LogDebug(DS4WinWPF.Properties.Resources.StoppingX360);

                LogDebug("Closing VIIPER virtual-controller connections");

                bool anyUnplugged = false;
                for (int i = 0, arlength = DS4Controllers.Length; i < arlength; i++)
                {
                    DS4Device tempDevice = DS4Controllers[i];
                    if (tempDevice != null)
                    {
                        StartupDiag($"ControlService.Stop controller loop index={i} display={tempDevice.DisplayName} mac={tempDevice.MacAddress} conn={tempDevice.ConnectionType} charging={tempDevice.isCharging()}");
                        if ((DCBTatStop && !tempDevice.isCharging()) || suspending)
                        {
                            if (tempDevice.getConnectionType() == ConnectionType.BT)
                            {
                                tempDevice.StopUpdate();
                                tempDevice.DisconnectBT(true);
                            }
                            else if (tempDevice.getConnectionType() == ConnectionType.SONYWA)
                            {
                                // Controller disconnect will complete on next attempted read.
                                // Do not use StopUpdate here
                                tempDevice.DisconnectDongle(true);
                            }
                            else
                            {
                                tempDevice.StopUpdate();
                            }
                        }
                        else
                        {
                            if (!immediateUnplug)
                            {
                                DS4LightBar.forcelight[i] = false;
                                DS4LightBar.forcedFlash[i] = 0;
                                DS4LightBar.defaultLight = true;
                                DS4LightBar.updateLightBar(DS4Controllers[i], i);
                            }

                            tempDevice.IsRemoved = true;
                            tempDevice.StopUpdate();
                            DS4Devices.RemoveDevice(tempDevice);
                            Thread.Sleep(50);
                        }

                        CurrentState[i].Battery = PreviousState[i].Battery = 0; // Reset for the next connection's initial status change.
                        OutputDevice tempout = outputDevices[i];
                        if (tempout != null)
                        {
                            StartupDiag($"ControlService.Stop UnplugOutDev begin index={i} type={tempout.GetDeviceType()}");
                            UnplugOutDev(i, tempDevice, immediate: immediateUnplug, force: true);
                            StartupDiag($"ControlService.Stop UnplugOutDev end index={i}");
                            anyUnplugged = true;
                        }

                        //outputDevices[i] = null;
                        //useDInputOnly[i] = true;
                        //Global.activeOutDevType[i] = OutContType.None;
                        useDInputOnly[i] = true;
                        DS4Controllers[i] = null;
                        oscState[i] = new DS4State();
                        touchPad[i] = null;
                        lag[i] = false;
                        inWarnMonitor[i] = false;
                    }
                }

                if (showlog)
                    LogDebug(DS4WinWPF.Properties.Resources.StoppingDS4);

                StartupDiag("ControlService.Stop DualSenseAudio reset begin");
                dualSenseAudioPassthrough.ResetForServiceStop();
                StartupDiag("ControlService.Stop DualSenseAudio reset end");
                StartupDiag("ControlService.Stop DualShock4Audio reset begin");
                dualShock4AudioPassthrough.ResetForServiceStop();
                StartupDiag("ControlService.Stop DualShock4Audio reset end");
                StartupDiag("ControlService.Stop DualSenseMicrophone stop begin");
                dualSenseMicrophonePassthrough.Stop();
                StartupDiag("ControlService.Stop DualSenseMicrophone stop end");
                StartupDiag("ControlService.Stop AudioHaptics reset begin");
                audioHapticsService.ResetForServiceStop();
                StartupDiag("ControlService.Stop AudioHaptics reset end");
                StartupDiag("ControlService.Stop PlayStation feature outputs begin");
                StopAllPlayStationFeatureOutputs();
                StartupDiag("ControlService.Stop PlayStation feature outputs end");
                StartupDiag("ControlService.Stop DS4Devices.stopControllers begin");
                DS4Devices.stopControllers();
                StartupDiag("ControlService.Stop DS4Devices.stopControllers end");
                slotManager.ClearControllerList();

                if (oscListener != null)
                {
                    ChangeOSCListenerStatus(false);
                }

                if (oscSender != null)
                {
                    ChangeOSCSenderStatus(false);
                }

                if (_udpServer != null)
                {
                    StartupDiag("ControlService.Stop UDP stop begin");
                    ChangeUDPStatus(false);
                    StartupDiag("ControlService.Stop UDP stop requested");
                }

                if (showlog)
                    LogDebug(DS4WinWPF.Properties.Resources.StoppedDS4Windows);

                Stopwatch outputQueueWait = Stopwatch.StartNew();
                while (outputslotMan.RunningQueue && outputQueueWait.ElapsedMilliseconds < 2000)
                {
                    Thread.Sleep(1);
                }

                if (outputslotMan.RunningQueue)
                {
                    StartupDiag("ControlService.Stop timed out waiting for output slot queue");
                }

                StartupDiag("ControlService.Stop outputslotMan.Stop begin");
                outputslotMan.Stop(true);
                StartupDiag("ControlService.Stop outputslotMan.Stop end");

                if (anyUnplugged)
                {
                    Thread.Sleep(OutputSlotManager.DELAY_TIME);
                }

                // The input threads are stopped by now: release what their
                // mappings held before the output handler goes away (Stop never
                // ran the final commit the removal path runs).
                for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
                {
                    try
                    {
                        Mapping.ReleaseSyntheticState(i);
                    }
                    catch (Exception ex)
                    {
                        StartupDiag($"ControlService.Stop release synthetic input {i} failed: {ex.Message}");
                    }
                }

                // Disconnect from KBM system when stopping ControlService
                StartupDiag($"ControlService.Stop outputKBM Disconnect begin handler={outputKBMHandler?.GetFullDisplayName()}");
                LogDebug($"Closing connection to output handler {outputKBMHandler.GetDisplayName()}");
                outputKBMHandler.Disconnect();
                StartupDiag("ControlService.Stop outputKBM Disconnect end");
                inServiceTask = false;
                activeControllers = 0;
            }

            runHotPlug = false;
            // Release only entries for controllers managed by this service run after all
            // controller handles are closed. Unrelated HidHide entries remain untouched.
            // Start will reacquire hiding as each managed controller is discovered again.
            ReleaseHidHideManagedDevices();
            StartupDiag("ControlService.Stop before stopped events");
            ServiceStopped?.Invoke(this, EventArgs.Empty);
            RunningChanged?.Invoke(this, EventArgs.Empty);
            StartupDiag("ControlService.Stop exit");
            return true;
        }

        public bool HotPlug()
        {
            if (running)
            {
                inServiceTask = true;
                loopControllers = true;
                eventDispatcher.Invoke(() =>
                {
                    DS4Devices.findControllers();
                });

                IEnumerable<DS4Device> devices = DS4Devices.getDS4Controllers();
                int numControllers = devices.Count();
                activeControllers = numControllers;
                InputDevices.JoyConDevice tempPrimaryJoyDev = null;
                InputDevices.JoyConDevice tempSecondaryJoyDev = null;

                if (deviceOptions.JoyConDeviceOpts.LinkedMode == JoyConDeviceOptions.LinkMode.Joined)
                {
                    tempPrimaryJoyDev = devices.Where(d =>
                        (d.DeviceType == InputDevices.InputDeviceType.JoyConL || d.DeviceType == InputDevices.InputDeviceType.JoyConR)
                         && d.PrimaryDevice && d.JointDeviceSlotNumber == -1).FirstOrDefault() as InputDevices.JoyConDevice;

                    tempSecondaryJoyDev = devices.Where(d =>
                        (d.DeviceType == InputDevices.InputDeviceType.JoyConL || d.DeviceType == InputDevices.InputDeviceType.JoyConR)
                        && !d.PrimaryDevice && d.JointDeviceSlotNumber == -1).FirstOrDefault() as InputDevices.JoyConDevice;
                }

                for (var devEnum = devices.GetEnumerator(); devEnum.MoveNext() && loopControllers;)
                {
                    DS4Device device = devEnum.Current;

                    if (device.isDisconnectingStatus())
                        continue;

                    // Use local method rather than Func
                    bool checkAlreadyExists()
                    {
                        for (int Index = 0, arlength = DS4Controllers.Length; Index < arlength; Index++)
                        {
                            if (DS4Controllers[Index] != null &&
                                DS4Controllers[Index].getMacAddress() == device.getMacAddress())
                            {
                                device.CheckControllerNumDeviceSettings(numControllers);
                                return true;
                            }
                        }

                        return false;
                    }

                    if (checkAlreadyExists())
                    {
                        continue;
                    }

                    for (int Index = 0, arlength = DS4Controllers.Length;
                        Index < arlength && Index < CURRENT_DS4_CONTROLLER_LIMIT; Index++)
                    {
                        if (DS4Controllers[Index] == null)
                        {
                            BeginPrepareConnectedInputController(device);

                            if (deviceOptions.JoyConDeviceOpts.LinkedMode == JoyConDeviceOptions.LinkMode.Joined)
                            {
                                if ((device.DeviceType == InputDevices.InputDeviceType.JoyConL ||
                                    device.DeviceType == InputDevices.InputDeviceType.JoyConR) && device.PerformStateMerge)
                                {
                                    if (device.PrimaryDevice &&
                                        tempSecondaryJoyDev != null)
                                    {
                                        InputDevices.JoyConDevice currentJoyDev = device as InputDevices.JoyConDevice;
                                        tempSecondaryJoyDev.JointDevice = currentJoyDev;
                                        currentJoyDev.JointDevice = tempSecondaryJoyDev;

                                        tempSecondaryJoyDev.JointState = currentJoyDev.JointState;

                                        InputDevices.JoyConDevice secondaryJoy = tempSecondaryJoyDev;
                                        secondaryJoy.Removal += (sender, args) =>
                                        {
                                            currentJoyDev.JointDevice = null;
                                        };
                                        currentJoyDev.Removal += (sender, args) =>
                                        {
                                            secondaryJoy.JointDevice = null;
                                        };

                                        tempSecondaryJoyDev = null;
                                        tempPrimaryJoyDev = null;
                                    }
                                    else if (!device.PrimaryDevice &&
                                        tempPrimaryJoyDev != null)
                                    {
                                        InputDevices.JoyConDevice currentJoyDev = device as InputDevices.JoyConDevice;
                                        tempPrimaryJoyDev.JointDevice = currentJoyDev;
                                        currentJoyDev.JointDevice = tempPrimaryJoyDev;

                                        tempPrimaryJoyDev.JointState = currentJoyDev.JointState;

                                        InputDevices.JoyConDevice parentJoy = tempPrimaryJoyDev;
                                        tempPrimaryJoyDev.Removal += (sender, args) =>
                                        {
                                            currentJoyDev.JointDevice = null;
                                        };
                                        currentJoyDev.Removal += (sender, args) =>
                                        {
                                            parentJoy.JointDevice = null;
                                        };

                                        tempPrimaryJoyDev = null;
                                    }
                                }
                            }

                            DS4Controllers[Index] = device;
                            device.DeviceSlotNumber = Index;
                            PrepareConnectedInputControllerSettingEvents(numControllers, device, Index);

                            HotplugController?.Invoke(this, device, Index);
                            break;
                        }
                    }
                }

                inServiceTask = false;
            }

            return true;
        }

        private void PrepareConnectedInputControllerSettingEvents(int numControllers, DS4Device device, int index)
        {
            StartupDiag($"Controller prep begin index={index} numControllers={numControllers} display={device.DisplayName} mac={device.MacAddress} type={device.DeviceType}");
            StartupDiag($"RefreshExtrasButtons begin index={index}");
            Global.RefreshExtrasButtons(index, GetKnownExtraButtons(device));
            StartupDiag($"RefreshExtrasButtons end index={index}");
            StartupDiag($"LoadControllerConfigs begin index={index}");
            Global.LoadControllerConfigs(device);
            StartupDiag($"LoadControllerConfigs end index={index}");
            StartupDiag($"device.LoadStoreSettings begin index={index}");
            device.LoadStoreSettings();
            StartupDiag($"device.LoadStoreSettings end index={index}");
            StartupDiag($"CheckControllerNumDeviceSettings begin index={index}");
            device.CheckControllerNumDeviceSettings(numControllers);
            StartupDiag($"CheckControllerNumDeviceSettings end index={index}");

            slotManager.AddController(device, index);
            if (isUsingOSCSender() && oscSender != null)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/plug", 1));
            }
            device.Removal += this.On_DS4Removal;
            device.Removal += DS4Devices.On_Removal;
            device.SyncChange += this.On_SyncChange;
            device.SyncChange += DS4Devices.UpdateSerial;
            device.SerialChange += this.On_SerialChange;
            device.ChargingChanged += CheckQuickCharge;

            StartupDiag($"TouchPad create begin index={index}");
            touchPad[index] = new Mouse(index, device);
            StartupDiag($"TouchPad create end index={index}");
            bool profileLoaded = false;
            bool useAutoProfile = useTempProfile[index];
            if (!useAutoProfile)
            {
                if (device.isValidSerial() && containsLinkedProfile(device.getMacAddress()))
                {
                    ProfilePath[index] = getLinkedProfile(device.getMacAddress());
                    Global.linkedProfileCheck[index] = true;
                }
                else
                {
                    ProfilePath[index] = OlderProfilePath[index];
                    Global.linkedProfileCheck[index] = false;
                }

                // A slot with no remembered profile loads nothing at all: no
                // mappings, no lightbar routine, no output, and no explanation
                // on screen - the controller simply does nothing. The ordinary
                // way to reach that state is enabling a device family the
                // configuration has never seen, because the per-slot entries in
                // Profiles.xml only exist for slots that have already been
                // used. Fall back to the default profile the application writes
                // for exactly this purpose.
                ProfilePath[index] = Global.ResolveProfileOrDefault(
                    ProfilePath[index]);

                // Now attempt to load requested profile and settings
                StartupDiag($"LoadProfile begin index={index} profile=\"{ProfilePath[index]}\" linked={Global.linkedProfileCheck[index]}");
                profileLoaded = LoadProfile(index, false, this, false, false);
                StartupDiag($"LoadProfile end index={index} loaded={profileLoaded} profile=\"{ProfilePath[index]}\" dinputOnly={getDInputOnly(index)} outType={Global.OutContType[index]}");
            }
            else
            {
                StartupDiag($"LoadProfile skipped for auto/temp profile index={index} tempProfile=\"{tempprofilename[index]}\"");
            }

            if (profileLoaded || useAutoProfile)
            {
                device.LightBarColor = getMainColor(index);

                if (!getDInputOnly(index) && device.isSynced())
                {
                    if (device.PrimaryDevice)
                    {
                        StartupDiag($"PluginOutDev begin index={index} outType={Global.OutContType[index]}");
                        PluginOutDev(index, device);
                        StartupDiag($"PluginOutDev end index={index} useDInputOnly={useDInputOnly[index]} activeOut={activeOutDevType[index]} outDev={outputDevices[index]?.GetDeviceType() ?? "null"}");
                    }
                    else if (device.JointDeviceSlotNumber != DS4Device.DEFAULT_JOINT_SLOT_NUMBER)
                    {
                        int otherIdx = device.JointDeviceSlotNumber;
                        OutputDevice tempOutDev = outputDevices[otherIdx];
                        if (tempOutDev != null)
                        {
                            OutContType tempConType = activeOutDevType[otherIdx];
                            outputDevices[index] = tempOutDev;
                            Global.activeOutDevType[index] = tempConType;
                        }
                    }
                }
                else
                {
                    useDInputOnly[index] = true;
                    Global.activeOutDevType[index] = OutContType.None;
                }

                if (device.PrimaryDevice && device.OutputMapGyro)
                {
                    StartupDiag($"TouchPadOn begin index={index}");
                    TouchPadOn(index, device);
                    StartupDiag($"TouchPadOn end index={index}");
                }
                else if (device.JointDeviceSlotNumber != DS4Device.DEFAULT_JOINT_SLOT_NUMBER)
                {
                    int otherIdx = device.JointDeviceSlotNumber;
                    DS4Device tempDev = DS4Controllers[otherIdx];
                    if (tempDev != null)
                    {
                        int mappedIdx = tempDev.PrimaryDevice ? otherIdx : index;
                        DS4Device gyroDev = device.OutputMapGyro ? device : (tempDev.OutputMapGyro ? tempDev : null);
                        if (gyroDev != null)
                        {
                            TouchPadOn(mappedIdx, gyroDev);
                        }
                    }
                }

                StartupDiag($"CheckProfileOptions begin index={index}");
                CheckProfileOptions(index, device);
                StartupDiag($"CheckProfileOptions end index={index}");
                StartupDiag($"SetupInitialHookEvents begin index={index}");
                SetupInitialHookEvents(index, device);
                StartupDiag($"SetupInitialHookEvents end index={index}");
            }
            else
            {
                StartupDiag($"Controller prep profile not loaded index={index} profile=\"{ProfilePath[index]}\"");
            }

            int tempIdx = index;
            device.Report += (sender, e) =>
            {
                this.On_Report(sender, e, tempIdx);
            };
            StartupDiag($"Report hook added index={index}");

            if (_udpServer != null && index < UdpServer.NUMBER_SLOTS)
            {
                StartupDiag($"PrepareDevUDPMotion begin index={index}");
                PrepareDevUDPMotion(device, tempIdx);
                StartupDiag($"PrepareDevUDPMotion end index={index}");
            }

            StartupDiag($"device.StartUpdate begin index={index}");
            device.StartUpdate();
            StartupDiag($"device.StartUpdate end index={index}");
            if ((profileLoaded || useAutoProfile) &&
                device is InputDevices.DualSenseDevice)
            {
                // The profile is authoritative and StartUpdate has now made the
                // physical stream ready. Do not rely on a later UI refresh to
                // repair the pre-profile defaults applied during discovery.
                ApplyAudioHapticsDeviceOptions(index);
            }
            StartupDiag($"Controller prep end index={index}");
        }

        private void BeginPrepareConnectedInputController(DS4Device device, bool showlog = false)
        {
            bool hiddenByHidHide = false;
            if (DS4Devices.isExclusiveMode && EnsureHidHideSessionForDevice(device))
            {
                ChangeExclusiveStatus(device);
                hiddenByHidHide = true;
            }
            else if (hidDeviceHidingEnabled && CheckAffected(device))
            {
                ChangeExclusiveStatus(device);
                hiddenByHidHide = true;
            }

            WarnExclusiveModeFailure(device, hiddenByHidHide);

            PrepareDS4DeviceSettingHooks(device);
        }

        public void ResetUdpSmoothingFilters(int idx)
        {
            if (idx < UdpServer.NUMBER_SLOTS)
            {
                OneEuroFilter3D temp = udpEuroPairAccel[idx] = new OneEuroFilter3D();
                temp.SetFilterAttrs(Global.UDPServerSmoothingMincutoff, Global.UDPServerSmoothingBeta);

                temp = udpEuroPairGyro[idx] = new OneEuroFilter3D();
                temp.SetFilterAttrs(Global.UDPServerSmoothingMincutoff, Global.UDPServerSmoothingBeta);
            }
        }

        private void ChangeUdpSmoothingAttrs(object sender, EventArgs e)
        {
            for (int i = 0; i < udpEuroPairAccel.Length; i++)
            {
                OneEuroFilter3D temp = udpEuroPairAccel[i];
                temp.SetFilterAttrs(Global.UDPServerSmoothingMincutoff, Global.UDPServerSmoothingBeta);
            }

            for (int i = 0; i < udpEuroPairGyro.Length; i++)
            {
                OneEuroFilter3D temp = udpEuroPairGyro[i];
                temp.SetFilterAttrs(Global.UDPServerSmoothingMincutoff, Global.UDPServerSmoothingBeta);
            }
        }

        /// <summary>
        /// Returns the VIIPER device that owns the Windows PlayStation audio
        /// endpoints for a controller. PlayStation profiles use their primary
        /// virtual pad; Xbox and Switch profiles use a HID-free audio sidecar.
        /// </summary>
        internal ViiperOutDevice GetPlayStationFeatureOutput(int index)
        {
            if (index < 0 || index >= MAX_DS4_CONTROLLER_COUNT)
            {
                return null;
            }

            ViiperOutDevice primary = outputDevices[index] as ViiperOutDevice;
            if (primary != null &&
                PlayStationFeatureOutputPolicy.IsPlayStationAudioOutput(
                    primary.OutputType))
            {
                return primary;
            }

            lock (playStationFeatureOutputLock)
            {
                return playStationFeatureOutputDevices[index];
            }
        }

        internal OutContType GetPlayStationFeatureOutputType(int index)
        {
            return GetPlayStationFeatureOutput(index)?.OutputType ??
                OutContType.None;
        }

        private ViiperOutDevice EnsurePlayStationFeatureOutput(
            int index, DS4Device source)
        {
            ViiperOutDevice primary = outputDevices[index] as ViiperOutDevice;
            OutContType primaryType = primary?.OutputType ??
                Global.OutContType[index].Normalize();

            if (primary?.IsRuntimeConnected == true &&
                PlayStationFeatureOutputPolicy.IsPlayStationAudioOutput(
                    primaryType))
            {
                DisconnectPlayStationFeatureOutput(index);
                return primary;
            }

            // The sidecar is an audio-only virtual device, so it is squarely
            // the thing the audio-class gate governs. Two properties matter
            // here and both are deliberate:
            //
            //  - It is no longer created implicitly. Before plan task 2.3 a
            //    Sony pad on Bluetooth with an Xbox or Switch profile output
            //    grew a second virtual device carrying USB audio interfaces
            //    with nobody asking, which put ordinary use on the exact
            //    teardown path the known kernel defect lives on.
            //  - A sidecar that is already attached keeps the gate open. If the
            //    setting is turned off mid-session, this method still runs on
            //    the next profile change, and refusing here would disconnect a
            //    live audio endpoint - which is the race trigger itself. The
            //    switch takes effect for the next connection, never this one.
            bool sidecarAlreadyAttached;
            lock (playStationFeatureOutputLock)
            {
                sidecarAlreadyAttached =
                    playStationFeatureOutputDevices[index]?.IsRuntimeConnected
                        == true;
            }

            ViiperVirtualDeviceDecision audioDecision =
                ViiperVirtualDeviceGuard.Decide(ViiperFeatureClass.Audio,
                    sidecarAlreadyAttached);

            // What the hardware matrix alone would want, kept separate from what
            // the gate permits so a refusal can be told apart from "this pad
            // never had a sidecar anyway". Only the first is worth explaining.
            OutContType matrixSidecar = primary?.IsRuntimeConnected == true
                ? PlayStationFeatureOutputPolicy.GetAudioOnlySidecarType(
                    source, primaryType, getDInputOnly(index),
                    audioClassAllowed: true)
                : OutContType.None;

            OutContType desiredSidecar = primary?.IsRuntimeConnected == true
                ? PlayStationFeatureOutputPolicy.GetAudioOnlySidecarType(
                    source, primaryType, getDInputOnly(index),
                    audioDecision.Allowed)
                : OutContType.None;

            if (desiredSidecar == OutContType.None)
            {
                if (!audioDecision.Allowed && matrixSidecar != OutContType.None)
                {
                    LogAudioClassRefusal(index, audioDecision);
                }

                DisconnectPlayStationFeatureOutput(index);
                return null;
            }

            lock (playStationFeatureOutputLock)
            {
                ViiperOutDevice existing =
                    playStationFeatureOutputDevices[index];
                if (existing?.IsRuntimeConnected == true &&
                    existing.OutputType == desiredSidecar)
                {
                    existing.BindPhysicalController(index);
                    return existing;
                }

                if (existing != null)
                {
                    playStationFeatureOutputDevices[index] = null;
                    existing.Disconnect();
                }

                ViiperOutDevice sidecar = new ViiperOutDevice(
                    desiredSidecar,
                    PlayStationFeatureOutputPolicy.GetViiperType(
                        desiredSidecar),
                    audioOnlySidecar: true);
                sidecar.OutputFailed += VirtualOutput_Failed;
                try
                {
                    StartupDiag(
                        $"PlayStation audio sidecar connect begin index={index} type={desiredSidecar}");
                    sidecar.Connect();
                    sidecar.BindPhysicalController(index);
                    playStationFeatureOutputDevices[index] = sidecar;
                    StartupDiag(
                        $"PlayStation audio sidecar ready index={index} type={desiredSidecar} port={sidecar.DirectSpeakerUsbipPort}");
                    return sidecar;
                }
                catch (Exception ex)
                {
                    sidecar.Disconnect();
                    AppLogger.LogToGui(
                        $"Could not create the {desiredSidecar.ToDisplayName()} audio interface for controller #{index + 1}: {ex.Message}",
                        true);
                    StartupDiag(
                        $"PlayStation audio sidecar failed index={index} type={desiredSidecar} {ex.GetType().Name}: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>
        /// Says once, per controller and per reason, why the PlayStation audio
        /// interface was not created. <c>CheckProfileOptions</c> runs on every
        /// profile change, so an unconditional line here would bury the log;
        /// but a user whose controller speaker silently stopped appearing needs
        /// to be able to find out why, so it must be said at least once.
        /// </summary>
        private void LogAudioClassRefusal(int index,
            ViiperVirtualDeviceDecision decision)
        {
            if (index < 0 || index >= playStationAudioRefusalLogged.Length)
            {
                return;
            }

            int reason = (int)decision.Block;
            if (Interlocked.Exchange(
                ref playStationAudioRefusalLogged[index], reason) == reason)
            {
                return;
            }

            // Audio endpoints turned off is the user's own choice, so this
            // used to print the full kernel-risk paragraph on every launch for
            // nothing. The Settings card and the Output Slots note already
            // explain the switch; only a refusal for any other reason (such
            // as a driver release without the upstream fix) reaches the log.
            if (decision.Block != ViiperVirtualDeviceBlock.AudioClassNotEnabled)
            {
                AppLogger.LogToGui(
                    $"Controller #{index + 1}: no PlayStation audio interface was created. " +
                    decision.Reason, false);
            }
            StartupDiag(
                $"PlayStation audio sidecar gated index={index} block={decision.Block}");
        }

        private void DisconnectPlayStationFeatureOutput(int index)
        {
            ViiperOutDevice sidecar = null;
            lock (playStationFeatureOutputLock)
            {
                if (index >= 0 && index <
                    playStationFeatureOutputDevices.Length)
                {
                    sidecar = playStationFeatureOutputDevices[index];
                    playStationFeatureOutputDevices[index] = null;
                }
            }

            if (sidecar != null)
            {
                StartupDiag(
                    $"PlayStation audio sidecar disconnect index={index} type={sidecar.OutputType}");
                sidecar.Disconnect();
            }
        }

        private void StopAllPlayStationFeatureOutputs()
        {
            for (int index = 0; index <
                playStationFeatureOutputDevices.Length; index++)
            {
                DisconnectPlayStationFeatureOutput(index);
            }
        }

        public void CheckProfileOptions(int ind, DS4Device device, bool startUp = false)
        {
            EnsureVirtualMouseForStickMouseProfile(ind);

            ViiperOutDevice playStationFeatureOutput =
                EnsurePlayStationFeatureOutput(ind, device);
            OutContType playStationFeatureOutputType =
                playStationFeatureOutput?.OutputType ?? OutContType.None;
            bool nativeAudioPath = NativeAudioPathOwnsControllerAudio(ind,
                playStationFeatureOutput);

            device.ModifyFeatureSetFlag(VidPidFeatureSet.NoOutputData, !getEnableOutputDataToDS4(ind));
            if (!getEnableOutputDataToDS4(ind))
                LogDebug($"Output data to DS4 disabled. Lightbar and rumble events are not written to DS4 gamepad. If the gamepad is connected over BT then IdleDisconnect option is recommended to let {ProductInfo.ProductName} to close the connection after long period of idling.");

            device.setIdleTimeout(getIdleDisconnectTimeout(ind));
            device.setBTPollRate(getBTPollRate(ind));

            touchPad[ind].ResetTrackAccel(getTrackballFriction(ind));
            touchPad[ind].ResetToggleGyroModes();

            //Global.TouchOutMode[ind] = TouchpadOutMode.MouseJoystick;
            touchPad[ind].PostSetup();

            if (Global.L2OutputSettings[ind].TrigEffectSettings.maxValue == 0)
            {
                Global.L2OutputSettings[ind].TrigEffectSettings.maxValue = (byte)(Math.Max(Global.L2ModInfo[ind].maxOutput, Global.L2ModInfo[ind].maxZone) / 100.0 * 255);
            }

            if (Global.R2OutputSettings[ind].TrigEffectSettings.maxValue == 0)
            {
                Global.R2OutputSettings[ind].TrigEffectSettings.maxValue = (byte)(Math.Max(Global.R2ModInfo[ind].maxOutput, Global.R2ModInfo[ind].maxZone) / 100.0 * 255);
            }

            TriggerLabProfileSettings triggerLab = Global.store.triggerLabSettings[ind].Normalize();
            if (device is InputDevices.DualSenseDevice triggerLabDevice && triggerLab.HasActiveOverride)
            {
                TriggerLabEffectEncoder.ApplyToDevice(triggerLabDevice,
                    InputDevices.TriggerId.LeftTrigger, triggerLab.Left,
                    triggerLab.LeftActive);
                TriggerLabEffectEncoder.ApplyToDevice(triggerLabDevice,
                    InputDevices.TriggerId.RightTrigger, triggerLab.Right,
                    triggerLab.RightActive);
            }
            else
            {
                device.PrepareTriggerEffect(InputDevices.TriggerId.LeftTrigger, Global.L2OutputSettings[ind].TriggerEffect,
                    Global.L2OutputSettings[ind].TrigEffectSettings);
                device.PrepareTriggerEffect(InputDevices.TriggerId.RightTrigger, Global.R2OutputSettings[ind].TriggerEffect,
                    Global.R2OutputSettings[ind].TrigEffectSettings);
            }

            device.RumbleAutostopTime = getRumbleAutostopTime(ind);
            device.setRumble(0, 0);
            device.LightBarColor = Global.getMainColor(ind);

            // DualSense specific profile settings
            if (device is InputDevices.DualSenseDevice dualsense)
            {
                dualShock4AudioPassthrough.Stop(ind);
                switch (DualSenseRumbleEmulationMode[ind])
                {
                    case InputDevices.DualSenseDevice.RumbleEmulationMode.Disabled:
                        dualsense.UseRumble = false;
                        dualsense.UseAccurateRumble = false;
                        break;
                    case InputDevices.DualSenseDevice.RumbleEmulationMode.Legacy:
                        dualsense.UseRumble = true;
                        dualsense.UseAccurateRumble = false;
                        break;
                    case InputDevices.DualSenseDevice.RumbleEmulationMode.Accurate:
                    default:
                        dualsense.UseRumble = true;
                        dualsense.UseAccurateRumble = true;
                        break;
                }
                dualsense.HapticPowerLevel = DualSenseHapticPowerLevel[ind];
                // "Stream audio to controller" streams the chosen source. In
                // Native PS5 mode the game's own speaker and haptics audio on
                // the virtual pad is relayed with it off too, from the virtual
                // endpoint only. Over Bluetooth that audio and the haptics
                // share one carrier, so without the relay the game got neither.
                bool streamAudioToController = IsControllerSpeakerEnabled(ind);
                bool speakerEnabled = streamAudioToController || nativeAudioPath;
                string speakerCaptureEndpointId = streamAudioToController
                    ? GetControllerSpeakerCaptureEndpointId(ind)
                    : DualSenseAudioPassthrough.AutoDetectGameAudioEndpointId;
                dualsense.EnableSpeakerOutput = speakerEnabled;
                dualsense.SpeakerVolume = DualSenseSpeakerVolume[ind];
                dualsense.HeadphoneVolume = DualSenseHeadphoneVolume[ind];
                bool headsetOnlyAudio = IsControllerHeadsetOnlyAudio(ind);
                dualsense.HeadsetOnlyAudio = headsetOnlyAudio;
                bool useViiperControllerMicrophone =
                    ControllerMicrophoneRoutePolicy.CanRouteDirectViiperMicrophone(
                        DualSenseEnableMicrophonePassthrough[ind], dualsense,
                        playStationFeatureOutputType,
                        playStationFeatureOutput);
                // The profile volume is applied once in the shared software
                // microphone processor. Request the top of the profile range;
                // DualSenseDevice maps it to the controller's 0x40 ADC ceiling
                // at the physical protocol boundary.
                dualsense.MicrophoneVolume = useViiperControllerMicrophone ?
                    byte.MaxValue : DualSenseMicrophoneVolume[ind];

                if (speakerEnabled)
                {
                    dualSenseAudioPassthrough.Start(ind, dualsense, DualSenseSpeakerVolume[ind],
                        (DualSenseSpeakerCompression)Global.DualSenseSpeakerCompression[ind],
                        Global.DualSenseSpeakerBassBoost[ind],
                        speakerCaptureEndpointId,
                        DualSenseAudioSpeakerEndpointId[ind],
                        playStationFeatureOutputType,
                        playStationFeatureOutput,
                        relayGameHaptics: nativeAudioPath);
                }
                else
                {
                    dualSenseAudioPassthrough.Stop(ind);
                }

                if (DualSenseEnableMicrophonePassthrough[ind] &&
                    !useViiperControllerMicrophone)
                {
                    dualSenseMicrophonePassthrough.Start(DualSenseMicrophoneVolume[ind],
                        DualSenseMicrophoneCaptureEndpointId[ind],
                        DualSenseMicrophoneOutputEndpointId[ind]);
                }
                else
                {
                    dualSenseMicrophonePassthrough.Stop();
                }

                ApplyAudioHapticsDeviceOptions(ind);
            }
            else
            {
                dualSenseAudioPassthrough.Stop(ind);
                bool speakerEnabled = IsControllerSpeakerEnabled(ind);
                string speakerCaptureEndpointId =
                    GetControllerSpeakerCaptureEndpointId(ind);
                bool headsetOnlyAudio = IsControllerHeadsetOnlyAudio(ind);
                byte physicalSpeakerVolume = headsetOnlyAudio
                    ? (byte)0
                    : DualSenseSpeakerVolume[ind];
                bool useViiperControllerMicrophone =
                    ControllerMicrophoneRoutePolicy.CanRouteDirectViiperMicrophone(
                        DualSenseEnableMicrophonePassthrough[ind], device,
                        playStationFeatureOutputType,
                        playStationFeatureOutput);
                // VIIPER opens the physical microphone only while a Windows
                // client is actively recording. Do not arm it during profile
                // load and consume Bluetooth bandwidth before that point.
                bool microphoneEnabled =
                    ControllerMicrophoneRoutePolicy.ShouldArmPhysicalBluetoothMicrophone(
                        DualSenseEnableMicrophonePassthrough[ind], device,
                        playStationFeatureOutputType,
                        playStationFeatureOutput);
                bool audioConfigured = device.ConfigureBluetoothAudioForProfile(
                    speakerEnabled,
                    microphoneEnabled,
                    physicalSpeakerVolume,
                    DualSenseHeadphoneVolume[ind],
                    useViiperControllerMicrophone ? byte.MaxValue :
                        DualSenseMicrophoneVolume[ind]);

                if (audioConfigured && speakerEnabled)
                {
                    dualShock4AudioPassthrough.Start(ind, device,
                        physicalSpeakerVolume,
                        (DualSenseSpeakerCompression)Global.DualSenseSpeakerCompression[ind],
                        Global.DualSenseSpeakerBassBoost[ind],
                        speakerCaptureEndpointId,
                        playStationFeatureOutputType,
                        playStationFeatureOutput,
                        headsetOnlyAudio);
                }
                else
                {
                    dualShock4AudioPassthrough.Stop(ind);
                }

                dualSenseMicrophonePassthrough.Stop();
            }

            StartOrSuspendAudioHaptics(ind, device, playStationFeatureOutput);

            if (!startUp)
            {
                CheckLauchProfileOption(ind, device);
            }
        }

        // Issue #87: with the game as the haptics source, Audio Haptics is
        // switched off for that profile rather than stacking a second source
        // onto the same stream.
        private void StartOrSuspendAudioHaptics(int ind, DS4Device device,
            ViiperOutDevice playStationFeatureOutput)
        {
            // Also called from the wired relay's timer thread.
            lock (audioHapticsOwnerLock)
            {
                AudioHapticsProfileSettings audioHapticsSettings =
                    Global.store.audioHapticsSettings[ind];
                bool wiredDualSense = IsWiredDualSense(device);
                if (audioHapticsSettings?.Enabled == true &&
                    ControllerRuntimeStatusPolicy.ShouldSuspendAudioHaptics(
                        NativeAudioPathOwnsControllerAudio(ind,
                            playStationFeatureOutput),
                        wiredDualSense, wiredDualSense &&
                            dualSenseAudioPassthrough.CarriesGameHaptics(ind)))
                {
                    if (audioHapticsService.SuspendForNativeHaptics(ind))
                    {
                        LogDebug($"Audio Haptics is off for controller {ind + 1}: " +
                            "the game drives haptics through the virtual " +
                            $"{Global.OutContType[ind].Normalize().ToDisplayName()}.");
                    }
                }
                else
                {
                    audioHapticsService.Start(ind, device,
                        audioHapticsSettings,
                        playStationFeatureOutput?.OutputType ?? OutContType.None,
                        DualSenseAudioSpeakerEndpointId[ind],
                        playStationFeatureOutput?.DirectSpeakerUsbipPort ?? -1);
                }
            }
        }

        private static bool IsWiredDualSense(DS4Device device) =>
            device is InputDevices.DualSenseDevice &&
            device.ConnectionType != ConnectionType.BT;

        // The virtual controller's audio device appears seconds after the
        // profile is applied, and can go away again.
        private void WiredGameHapticsRelayChanged(int ind)
        {
            DS4Device device = DS4Controllers[ind];
            if (!running || device == null || device.IsRemoving ||
                !IsWiredDualSense(device))
            {
                return;
            }

            StartOrSuspendAudioHaptics(ind, device,
                GetPlayStationFeatureOutput(ind));

            // The controller can be unplugged, or the service stopped, while
            // the line above runs on this timer thread.
            if (!running || device.IsRemoving ||
                !ReferenceEquals(DS4Controllers[ind], device))
            {
                audioHapticsService.Stop(ind);
            }
        }

        internal bool ApplyAudioHapticsToGameReport(int deviceIndex,
            byte[] report, int sampleOffset, int sampleLength)
        {
            return audioHapticsService.ApplyToGameHaptics(deviceIndex,
                report, sampleOffset, sampleLength);
        }

        public AudioHapticsRuntimeStatus GetAudioHapticsStatus(
            int deviceIndex)
        {
            return audioHapticsService.GetStatus(deviceIndex);
        }

        public float GetAudioHapticsInputLevel(int deviceIndex)
        {
            return audioHapticsService.GetInputLevel(deviceIndex);
        }

        internal static bool IsAudioHapticsSpeakerOverrideActive(int index)
        {
            if (index < 0 || index >= Global.store.audioHapticsSettings.Length)
            {
                return false;
            }

            AudioHapticsProfileSettings settings =
                Global.store.audioHapticsSettings[index];
            return settings?.Enabled == true &&
                settings.Source == AudioHapticsSourceKind.AppSession &&
                settings.StreamAppAudioToController;
        }

        /// <summary>
        /// Pushes the Audio Haptics profile settings for one slot onto the
        /// device's <c>BTHaptics*</c> options so that the Bluetooth haptics
        /// streamer picks up the change through its existing event wiring.
        /// </summary>
        internal void ApplyAudioHapticsDeviceOptions(int deviceIndex)
        {
            if (deviceIndex < 0 ||
                deviceIndex >= Global.store.audioHapticsSettings.Length)
            {
                return;
            }

            InputDevices.DualSenseDevice ds = DS4Controllers[deviceIndex] as
                InputDevices.DualSenseDevice;
            if (ds?.NativeOptionsStore == null) return;

            // While the game owns haptics (issue #87) Audio Haptics is
            // suspended, and the Bluetooth streamer has to stand down with it:
            // it kept vibrating the pad from system audio while the Audio
            // Haptics page said it was off.
            AudioHapticsProfileSettings settings =
                NativeAudioPathOwnsControllerAudio(deviceIndex,
                    GetPlayStationFeatureOutput(deviceIndex))
                    ? null
                    : Global.store.audioHapticsSettings[deviceIndex];
            AudioHapticsStreamerMapping.BTHapticsOptions opts =
                AudioHapticsStreamerMapping.Map(settings);

            ds.NativeOptionsStore.ApplyBTHapticsOptions(opts.Mode, opts.Gain,
                opts.LowPassHz, opts.HFTexture, opts.EndpointId);
        }

        private static bool IsControllerSpeakerEnabled(int index) =>
            Global.DualSenseEnableSpeakerOutput[index] ||
            IsAudioHapticsSpeakerOverrideActive(index);

        // Issue #87: a virtual DualSense/Edge with audio interfaces makes the
        // game the source of the pad's speaker and haptics (channels 1/2 and
        // 3/4 of the virtual endpoint). Asks the same gate the persona ladder
        // asked to decide whether the audio class is actually permitted.
        private bool NativeAudioPathOwnsControllerAudio(int index,
            ViiperOutDevice playStationFeatureOutput)
        {
            return !getDInputOnly(index) &&
                ControllerRuntimeStatusPolicy.NativeHapticsPathOwnsAudioHaptics(
                    Global.OutContType[index],
                    ViiperVirtualDeviceGuard.Decide(ViiperFeatureClass.Audio,
                        alreadyAttached: playStationFeatureOutput?
                            .SupportsAtomicAudioHaptics == true).Allowed);
        }

        private static bool IsControllerHeadsetOnlyAudio(int index)
        {
            if (IsAudioHapticsSpeakerOverrideActive(index))
            {
                return Global.store.audioHapticsSettings[index]
                    .StreamAppAudioToHeadsetOnly;
            }

            return Global.DualSenseHeadsetOnlyAudio[index];
        }

        private static string GetControllerSpeakerCaptureEndpointId(int index)
        {
            if (!IsAudioHapticsSpeakerOverrideActive(index))
            {
                return Global.DualSenseAudioCaptureEndpointId[index];
            }

            AudioHapticsProfileSettings settings =
                Global.store.audioHapticsSettings[index];
            if (settings?.AutomaticGameDetection == true)
            {
                return ProcessLoopbackWaveCapture
                    .BuildAutomaticEndpointId(index);
            }
            int processId = ProcessLoopbackWaveCapture.ResolveProcessId(settings);
            if (processId <= 0)
            {
                // Keep this as an explicit app endpoint instead of silently
                // falling back to system audio. The worker will remain in its
                // starting/error state until the selected app is available.
                processId = settings?.ProcessId ?? 0;
            }

            return processId > 0
                ? ProcessLoopbackWaveCapture.BuildEndpointId(processId)
                : ProcessLoopbackWaveCapture.EndpointPrefix + "unavailable";
        }

        private void CheckLauchProfileOption(int ind, DS4Device device)
        {
            string programPath = LaunchProgram[ind];
            if (programPath != string.Empty)
            {
                Process[] localAll = Process.GetProcesses();
                bool procFound = false;
                for (int procInd = 0, procsLen = localAll.Length; !procFound && procInd < procsLen; procInd++)
                {
                    try
                    {
                        string temp = localAll[procInd].MainModule.FileName;
                        if (temp == programPath)
                        {
                            procFound = true;
                        }
                    }
                    // Ignore any process for which this information
                    // is not exposed
                    catch { }
                }

                if (!procFound)
                {
                    Task processTask = new Task(() =>
                    {
                        Thread.Sleep(5000);
                        Process tempProcess = new Process();
                        tempProcess.StartInfo.FileName = programPath;
                        tempProcess.StartInfo.WorkingDirectory = new FileInfo(programPath).Directory.ToString();
                        //tempProcess.StartInfo.UseShellExecute = false;
                        try { tempProcess.Start(); }
                        catch { }
                    });

                    processTask.Start();
                }
            }
        }

        private void SetupInitialHookEvents(int ind, DS4Device device)
        {
            ResetUdpSmoothingFilters(ind);

            // Set up filter for new input device
            OneEuroFilter tempFilter = new OneEuroFilter(OneEuroFilterPair.DEFAULT_WHEEL_CUTOFF,
                OneEuroFilterPair.DEFAULT_WHEEL_BETA);
            Mapping.wheelFilters[ind] = tempFilter;

            // Carry over initial profile wheel smoothing values to filter instances.
            // Set up event hooks to keep values in sync
            SteeringWheelSmoothingInfo wheelSmoothInfo = WheelSmoothInfo[ind];
            wheelSmoothInfo.SetFilterAttrs(tempFilter);
            wheelSmoothInfo.SetRefreshEvents(tempFilter);

            FlickStickSettings flickStickSettings = Global.LSOutputSettings[ind].outputSettings.flickSettings;
            flickStickSettings.RemoveRefreshEvents();
            flickStickSettings.SetRefreshEvents(Mapping.flickMappingData[ind].flickFilter);

            flickStickSettings = Global.RSOutputSettings[ind].outputSettings.flickSettings;
            flickStickSettings.RemoveRefreshEvents();
            flickStickSettings.SetRefreshEvents(Mapping.flickMappingData[ind].flickFilter);

            int tempIdx = ind;
            Global.L2OutputSettings[ind].ResetEvents();
            Global.L2ModInfo[ind].ResetEvents();
            Global.L2OutputSettings[ind].TriggerEffectChanged += (sender, e) =>
            {
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].LeftActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.LeftTrigger, Global.L2OutputSettings[tempIdx].TriggerEffect,
                    Global.L2OutputSettings[tempIdx].TrigEffectSettings);
            };
            Global.L2ModInfo[ind].MaxOutputChanged += (sender, e) =>
            {
                TriggerDeadZoneZInfo tempInfo = sender as TriggerDeadZoneZInfo;
                L2OutputSettings[tempIdx].TrigEffectSettings.maxValue = (byte)(Math.Max(tempInfo.maxOutput, tempInfo.maxZone) / 100.0 * 255.0);

                // Refresh trigger effect
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].LeftActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.LeftTrigger, Global.L2OutputSettings[tempIdx].TriggerEffect,
                    Global.L2OutputSettings[tempIdx].TrigEffectSettings);
            };
            Global.L2ModInfo[ind].MaxZoneChanged += (sender, e) =>
            {
                TriggerDeadZoneZInfo tempInfo = sender as TriggerDeadZoneZInfo;
                L2OutputSettings[tempIdx].TrigEffectSettings.maxValue = (byte)(Math.Max(tempInfo.maxOutput, tempInfo.maxZone) / 100.0 * 255.0);

                // Refresh trigger effect
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].LeftActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.LeftTrigger, Global.L2OutputSettings[tempIdx].TriggerEffect,
                    Global.L2OutputSettings[tempIdx].TrigEffectSettings);
            };

            Global.R2OutputSettings[ind].ResetEvents();
            Global.R2OutputSettings[ind].TriggerEffectChanged += (sender, e) =>
            {
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].RightActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.RightTrigger, Global.R2OutputSettings[tempIdx].TriggerEffect,
                    Global.R2OutputSettings[tempIdx].TrigEffectSettings);
            };
            Global.R2ModInfo[ind].MaxOutputChanged += (sender, e) =>
            {
                TriggerDeadZoneZInfo tempInfo = sender as TriggerDeadZoneZInfo;
                R2OutputSettings[tempIdx].TrigEffectSettings.maxValue = (byte)(tempInfo.maxOutput / 100.0 * 255.0);

                // Refresh trigger effect
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].RightActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.RightTrigger, Global.R2OutputSettings[tempIdx].TriggerEffect,
                    Global.R2OutputSettings[tempIdx].TrigEffectSettings);
            };
            Global.R2ModInfo[ind].MaxZoneChanged += (sender, e) =>
            {
                TriggerDeadZoneZInfo tempInfo = sender as TriggerDeadZoneZInfo;
                R2OutputSettings[tempIdx].TrigEffectSettings.maxValue = (byte)(tempInfo.maxOutput / 100.0 * 255.0);

                // Refresh trigger effect
                if (Global.store.triggerLabSettings[tempIdx].HasActiveOverride &&
                    Global.store.triggerLabSettings[tempIdx].RightActive) return;
                device.PrepareTriggerEffect(InputDevices.TriggerId.RightTrigger, Global.R2OutputSettings[tempIdx].TriggerEffect,
                    Global.R2OutputSettings[tempIdx].TrigEffectSettings);
            };
        }

        /// <summary>
        /// Perform Mapping property resetting as needed before loading profile settings
        /// </summary>
        /// <param name="device">Input device instance</param>
        public void PreLoadReset(int ind)
        {
            //DS4Device inputDevice = DS4Controllers[ind];
            //if (inputDevice == null)
            //{
            //    return;
            //}
            // Skip running for test profile with no mapping data
            if (ind >= Global.TEST_PROFILE_INDEX)
            {
                return;
            }

            // Reset current flick stick progress from previous profile
            Mapping.flickMappingData[ind].Reset();

            // Reset delta accel processors for sticks
            Mapping.deltaAccelProcessors[ind].LSProcessor.Reset();
            Mapping.deltaAccelProcessors[ind].RSProcessor.Reset();

            // Reset absolute mouse state data
            Mapping.absMouseOutputState[ind].Reset();

            // Reset some elements of current Mouse instance
            touchPad[ind]?.Reset();

            // Keys and buttons the old profile was holding (toggles included)
            // must not outlive it.
            Mapping.ReleaseSyntheticState(ind);
        }

        public void TouchPadOn(int ind, DS4Device device)
        {
            Mouse tPad = touchPad[ind];
            //ITouchpadBehaviour tPad = touchPad[ind];
            device.Touchpad.TouchButtonDown += tPad.touchButtonDown;
            device.Touchpad.TouchButtonUp += tPad.touchButtonUp;
            device.Touchpad.TouchesBegan += tPad.touchesBegan;
            device.Touchpad.TouchesBegan += tPad.TouchStartedOrEnded;
            device.Touchpad.TouchesMoved += tPad.touchesMoved;
            device.Touchpad.TouchesEnded += tPad.touchesEnded;
            device.Touchpad.TouchesEnded += tPad.TouchStartedOrEnded;
            device.Touchpad.TouchUnchanged += tPad.touchUnchanged;
            //device.Touchpad.PreTouchProcess += delegate { touchPad[ind].populatePriorButtonStates(); };
            device.Touchpad.PreTouchProcess += (sender, args) => { touchPad[ind].populatePriorButtonStates(); };
            device.SixAxis.SixAccelMoved += tPad.sixaxisMoved;
            //LogDebug("Touchpad mode for " + device.MacAddress + " is now " + tmode.ToString());
            //Log.LogToTray("Touchpad mode for " + device.MacAddress + " is now " + tmode.ToString());
        }

        public string GetDS4Battery(int index)
        {
            DS4Device d = DS4Controllers[index];
            if (d != null)
            {
                string battery;
                if (!d.IsAlive())
                    battery = "...";

                if (d.isCharging())
                {
                    if (d.getBattery() >= 100)
                        battery = DS4WinWPF.Properties.Resources.Full;
                    else
                        battery = d.getBattery() + "%+";
                }
                else
                {
                    battery = d.getBattery() + "%";
                }

                return battery;
            }
            else
                return DS4WinWPF.Properties.Resources.NA;
        }

        protected void On_SerialChange(object sender, EventArgs e)
        {
            DS4Device device = (DS4Device)sender;
            int ind = -1;
            for (int i = 0, arlength = MAX_DS4_CONTROLLER_COUNT; ind == -1 && i < arlength; i++)
            {
                DS4Device tempDev = DS4Controllers[i];
                if (tempDev != null && device == tempDev)
                    ind = i;
            }

            if (ind >= 0)
            {
                OnDeviceSerialChange(this, ind, device.getMacAddress());
            }
        }

        protected void On_SyncChange(object sender, EventArgs e)
        {
            DS4Device device = (DS4Device)sender;
            int ind = -1;
            for (int i = 0, arlength = CURRENT_DS4_CONTROLLER_LIMIT; ind == -1 && i < arlength; i++)
            {
                DS4Device tempDev = DS4Controllers[i];
                if (tempDev != null && device == tempDev)
                    ind = i;
            }

            if (ind >= 0)
            {
                bool synced = device.isSynced();

                if (!synced)
                {
                    if (!useDInputOnly[ind])
                    {
                        Global.activeOutDevType[ind] = OutContType.None;
                        UnplugOutDev(ind, device);
                    }
                }
                else
                {
                    if (!getDInputOnly(ind))
                    {
                        touchPad[ind].ReplaceOneEuroFilterPair();
                        //touchPad[ind].ReplaceOneEuroFilterPair();

                        touchPad[ind].Cursor.ReplaceOneEuroFilterPair();
                        touchPad[ind].Cursor.SetupLateOneEuroFilters();
                        PluginOutDev(ind, device);
                    }
                }
            }
        }

        // Called when DS4 is disconnected or timed out
        protected void On_DS4Removal(object sender, EventArgs e)
        {
            DS4Device device = (DS4Device)sender;
            int ind = -1;
            for (int i = 0, arlength = DS4Controllers.Length; ind == -1 && i < arlength; i++)
            {
                if (DS4Controllers[i] != null && device.getMacAddress() == DS4Controllers[i].getMacAddress())
                    ind = i;
            }

            if (ind != -1)
            {
                bool removingStatus = false;
                lock (device.removeLocker)
                {
                    if (!device.IsRemoving)
                    {
                        removingStatus = true;
                        device.IsRemoving = true;
                    }
                }

                if (removingStatus)
                {
                    DeactivateGameBarCompatibilityOutput(ind);
                    CurrentState[ind].Battery = PreviousState[ind].Battery = 0; // Reset for the next connection's initial status change.
                    if (!useDInputOnly[ind])
                    {
                        UnplugOutDev(ind, device);
                    }
                    else if (!device.PrimaryDevice)
                    {
                        OutputDevice outDev = outputDevices[ind];
                        if (outDev != null)
                        {
                            outDev.RemoveFeedback(ind);
                            outputDevices[ind] = null;
                        }
                    }

                    // Use Task to reset device synth state and commit it
                    Task.Run(() =>
                    {
                        Mapping.Commit(ind);
                        // Commit releases ordinary holds; toggled keys stayed on.
                        Mapping.ReleaseSyntheticState(ind);
                    }).Wait();

                    string removed = DS4WinWPF.Properties.Resources.ControllerWasRemoved.Replace("*Mac address*", (ind + 1).ToString());
                    if (device.getBattery() <= 20 &&
                        device.getConnectionType() == ConnectionType.BT && !device.isCharging())
                    {
                        removed += ". " + DS4WinWPF.Properties.Resources.ChargeController;
                    }

                    LogDebug(removed);
                    AppLogger.LogToTray(removed);
                    dualSenseAudioPassthrough.Stop(ind);
                    dualShock4AudioPassthrough.Stop(ind);
                    dualSenseMicrophonePassthrough.Stop();
                    audioHapticsService.Stop(ind);
                    DisconnectPlayStationFeatureOutput(ind);
                    /*Stopwatch sw = new Stopwatch();
                    sw.Start();
                    while (sw.ElapsedMilliseconds < XINPUT_UNPLUG_SETTLE_TIME)
                    {
                        // Use SpinWait to keep control of current thread. Using Sleep could potentially
                        // cause other events to get run out of order
                        System.Threading.Thread.SpinWait(500);
                    }
                    sw.Stop();
                    */

                    device.IsRemoved = true;
                    device.Synced = false;
                    DS4Controllers[ind] = null;
                    oscState[ind] = new DS4State();
                    //eventDispatcher.Invoke(() =>
                    //{
                    slotManager.RemoveController(device, ind);
                    if (isUsingOSCSender() && oscSender != null)
                    {
                        SendOsc(new SharpOSC.OscMessage("/ds4windows/monitor/" + ind + "/plug", 0));
                    }
                    //});

                    touchPad[ind] = null;
                    lag[ind] = false;
                    inWarnMonitor[ind] = false;
                    useDInputOnly[ind] = true;
                    Global.activeOutDevType[ind] = OutContType.None;
                    /* Leave up to Auto Profile system to change the following flags? */
                    //Global.useTempProfile[ind] = false;
                    //Global.tempprofilename[ind] = string.Empty;
                    //Global.tempprofileDistance[ind] = false;

                    //Thread.Sleep(XINPUT_UNPLUG_SETTLE_TIME);
                }
            }
        }

        public bool[] lag = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        public bool[] inWarnMonitor = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private byte[] currentBattery = new byte[MAX_DS4_CONTROLLER_COUNT] { 0, 0, 0, 0, 0, 0, 0, 0 };
        private bool[] charging = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private string[] tempStrings = new string[MAX_DS4_CONTROLLER_COUNT] { string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty };
        private DateTime[] gameBarHomeButtonIgnoreUntilUtc = new DateTime[MAX_DS4_CONTROLLER_COUNT];
        private readonly OutputDevice[] gameBarCompatibilityOutputDevices = new OutputDevice[MAX_DS4_CONTROLLER_COUNT];
        private readonly int[] gameBarCompatibilityRoutingActive = new int[MAX_DS4_CONTROLLER_COUNT];
        private readonly DateTime[] gameBarCompatibilityNextRetryUtc = new DateTime[MAX_DS4_CONTROLLER_COUNT];
        private readonly object gameBarCompatibilityOutputLock = new object();

        private DateTime gameBarLastVisibleUtc = DateTime.MinValue;
        private DateTime gameBarLastVisibilityCheckUtc = DateTime.MinValue;
        private bool gameBarVerboseDetectionLogInitialized = false;
        private bool gameBarVerboseLastVisible = false;
        private DateTime gameBarVerboseLastDetectionLogUtc = DateTime.MinValue;
        private bool[] dualSenseMuteButtonWasDown = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private bool[] dualSenseMuteLedOn = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private bool[] dualSenseMuteLedOverrideActive = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private bool[] dualSenseMuteProfilePending = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };
        private string[] dualSenseMuteRequestedProfileName = new string[MAX_DS4_CONTROLLER_COUNT] { string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty };
        private string[] dualSenseMuteRememberedOffProfileName = new string[MAX_DS4_CONTROLLER_COUNT] { string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty };

        public ControllerRuntimeSignals GetControllerRuntimeSignals(int index)
        {
            if (index < 0 || index >= CURRENT_DS4_CONTROLLER_LIMIT)
            {
                return new ControllerRuntimeSignals(false, false, false,
                    false, false, false,
                    ControllerRuntimeLaneState.NotRequired,
                    ControllerRuntimeLaneState.NotRequired,
                    ControllerRuntimeLaneState.NotRequired,
                    ControllerRuntimeLaneState.NotRequired,
                    "virtual controller");
            }

            DS4Device device = DS4Controllers[index];
            bool physicalPresent = device != null && !device.IsRemoving;
            bool physicalSynced = physicalPresent && device.isSynced();
            bool physicalAlive = physicalSynced && device.IsAlive();
            bool virtualRequired = !Global.getDInputOnly(index);
            OutContType desiredType = Global.OutContType[index].Normalize();
            ViiperOutDevice viiperOutput = outputDevices[index] as ViiperOutDevice;
            ViiperOutDevice playStationFeatureOutput =
                GetPlayStationFeatureOutput(index);
            OutContType playStationFeatureOutputType =
                playStationFeatureOutput?.OutputType ?? OutContType.None;
            bool virtualConnected = !virtualRequired ||
                viiperOutput?.IsRuntimeConnected == true;
            bool virtualTypeMatches = !virtualRequired ||
                Global.activeOutDevType[index].Normalize() == desiredType;

            bool personaCarriesAdvancedHaptics =
                desiredType == OutContType.ViiperDualSense ||
                desiredType == OutContType.ViiperDualSenseEdge;
            bool laneLive = viiperOutput?.SupportsAtomicAudioHaptics == true;

            // Ask the same gate the persona ladder asked, rather than
            // re-deriving "is this lane wanted" from the output type. Without
            // audio-class consent the ladder picks a HID-only variant, so the
            // carrier is absent by policy and reporting it as a failed lane is
            // wrong. alreadyAttached is the live carrier itself: a lane that is
            // genuinely up stays required, so a real failure still surfaces.
            bool audioClassPermitted = ViiperVirtualDeviceGuard.Decide(
                ViiperFeatureClass.Audio, alreadyAttached: laneLive).Allowed;

            ControllerRuntimeLaneState advancedHaptics =
                ControllerRuntimeStatusPolicy.EvaluateAdvancedHapticsLane(
                    virtualRequired, personaCarriesAdvancedHaptics,
                    audioClassPermitted, laneLive, virtualConnected);

            bool nativeHapticsPath = virtualRequired &&
                ControllerRuntimeStatusPolicy.NativeHapticsPathOwnsAudioHaptics(
                    desiredType, audioClassPermitted);
            // The Native PS5 relay runs for a DualSense with the toggle off
            // too (CheckProfileOptions), so its lane is reported as well.
            bool speakerRequired = physicalPresent &&
                (IsControllerSpeakerEnabled(index) ||
                    (nativeHapticsPath &&
                        device is InputDevices.DualSenseDevice));
            ControllerRuntimeLaneState speaker =
                ControllerRuntimeLaneState.NotRequired;
            if (speakerRequired)
            {
                speaker = device is InputDevices.DualSenseDevice
                    ? dualSenseAudioPassthrough.GetStatus(index)
                    : dualShock4AudioPassthrough.GetStatus(index);
            }

            bool microphoneRequired = physicalPresent &&
                Global.DualSenseEnableMicrophonePassthrough[index];
            ControllerRuntimeLaneState microphone =
                ControllerRuntimeLaneState.NotRequired;
            if (microphoneRequired)
            {
                bool directMicrophone =
                    ControllerMicrophoneRoutePolicy.CanRouteDirectViiperMicrophone(
                        true, device, playStationFeatureOutputType,
                        playStationFeatureOutput);
                if (directMicrophone)
                {
                    microphone = playStationFeatureOutput?
                        .SupportsActiveVirtualMicrophone == true
                        ? ControllerRuntimeLaneState.Ready
                        : playStationFeatureOutput?.IsRuntimeConnected == true
                            ? ControllerRuntimeLaneState.Unavailable
                            : ControllerRuntimeLaneState.Starting;
                }
                else if (device is InputDevices.DualSenseDevice)
                {
                    microphone = dualSenseMicrophonePassthrough.GetStatus(
                        Global.DualSenseMicrophoneCaptureEndpointId[index],
                        Global.DualSenseMicrophoneOutputEndpointId[index]);
                }
                else
                {
                    microphone = ControllerRuntimeLaneState.Unavailable;
                }
            }

            bool audioHapticsEnabled = physicalPresent &&
                Global.store.audioHapticsSettings[index]?.Enabled == true;
            AudioHapticsRuntimeStatus audioHapticsStatus =
                audioHapticsService.GetStatus(index);
            ControllerRuntimeLaneState audioHaptics =
                ControllerRuntimeStatusPolicy.EvaluateAudioHapticsLane(
                    audioHapticsEnabled,
                    ControllerRuntimeStatusPolicy.ShouldSuspendAudioHaptics(
                        nativeHapticsPath, IsWiredDualSense(device),
                        audioHapticsService.IsSuspendedForNativeHaptics(index)),
                    audioHapticsStatus.Active, audioHapticsStatus.Message);

            return new ControllerRuntimeSignals(physicalPresent,
                physicalSynced, physicalAlive, virtualRequired,
                virtualConnected, virtualTypeMatches, advancedHaptics,
                speaker, microphone, audioHaptics,
                desiredType.ToDisplayName(), audioHapticsStatus.Message);
        }

        internal static bool ShouldUseGameBarControllerCompatibility(bool enabled,
            OutContType outputType, bool dInputOnly)
        {
            return enabled && !dInputOnly &&
                (outputType == OutContType.ViiperDualSense ||
                outputType == OutContType.ViiperDualSenseEdge);
        }

        private bool HasAnyConfiguredGameBarCompatibility()
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                if (DS4Controllers[i] != null &&
                    ShouldUseGameBarControllerCompatibility(
                        Global.GameBarControllerCompatibility[i],
                        Global.OutContType[i], getDInputOnly(i)))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsAnyGameBarCompatibilityActive()
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                if (Volatile.Read(ref gameBarCompatibilityRoutingActive[i]) == 1)
                {
                    return true;
                }
            }

            return false;
        }

        private OutputDevice GetReportOutputDevice(int index)
        {
            // The companion pointer is published before routing becomes active
            // and routing is disabled before the pointer is withdrawn. This
            // keeps the report path valid throughout VIIPER's comparatively
            // slow USB/IP plug and unplug operations.
            if (Volatile.Read(ref gameBarCompatibilityRoutingActive[index]) == 1)
            {
                OutputDevice compatibilityOutput = Volatile.Read(
                    ref gameBarCompatibilityOutputDevices[index]);
                if (compatibilityOutput != null)
                {
                    return compatibilityOutput;
                }
            }

            return outputDevices[index];
        }

        private void CheckGameBarHomeButton(int ind, DS4State cState, DS4State tempControlState, DS4State pState)
        {
            if (!cState.PS)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (now < gameBarHomeButtonIgnoreUntilUtc[ind])
            {
                cState.PS = false;
                tempControlState.PS = false;
                return;
            }

            if (pState.PS)
            {
                return;
            }

            if (ShouldUseGameBarControllerCompatibility(
                Global.GameBarControllerCompatibility[ind],
                Global.OutContType[ind], getDInputOnly(ind)))
            {
                cState.PS = false;
                tempControlState.PS = false;
                gameBarHomeButtonIgnoreUntilUtc[ind] = now + TimeSpan.FromSeconds(1);
                string openResult = gameBarIntegration.OpenGameBar();
                StartupDiag($"GameBar compatibility home button controller={ind + 1} {openResult}");
                return;
            }

            // Profiles that do not request the modern compatibility route use
            // their normal Home mapping. There is deliberately no legacy
            // profile-switch fallback here.
        }

        private void UpdateGameBarCompatibilityOutputs(bool gameBarVisible)
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                bool shouldRoute = gameBarVisible && DS4Controllers[i] != null &&
                    ShouldUseGameBarControllerCompatibility(
                        Global.GameBarControllerCompatibility[i],
                        Global.OutContType[i], getDInputOnly(i));
                if (shouldRoute)
                {
                    ActivateGameBarCompatibilityOutput(i);
                }
                else
                {
                    DeactivateGameBarCompatibilityOutput(i);
                }
            }
        }

        private void ActivateGameBarCompatibilityOutput(int index)
        {
            lock (gameBarCompatibilityOutputLock)
            {
                ActivateGameBarCompatibilityOutputCore(index);
            }
        }

        private void ActivateGameBarCompatibilityOutputCore(int index)
        {
            if (!running ||
                Volatile.Read(ref gameBarCompatibilityRoutingActive[index]) == 1 ||
                DateTime.UtcNow < gameBarCompatibilityNextRetryUtc[index])
            {
                return;
            }

            DS4Device source = DS4Controllers[index];
            OutputDevice nativeOutput = outputDevices[index];
            if (source == null || nativeOutput == null)
            {
                return;
            }

            if (outputslotMan.FindOpenSlot() == null)
            {
                gameBarCompatibilityNextRetryUtc[index] =
                    DateTime.UtcNow + TimeSpan.FromSeconds(2);
                StartupDiag($"GameBar compatibility activation delayed controller={index + 1} reason=no-output-slot");
                return;
            }

            OutputDevice compatibilityOutput = null;
            try
            {
                compatibilityOutput = EstablishOutDevice(index, OutContType.ViiperX360);
                if (compatibilityOutput == null)
                {
                    throw new InvalidOperationException(
                        "Could not create the temporary XInput output.");
                }

                outputslotMan.DeferredPlugin(compatibilityOutput, -1,
                    $"Game Bar compatibility for controller {index + 1}",
                    outputDevices, OutContType.ViiperX360);
                if (outputslotMan.GetOutSlotDevice(compatibilityOutput) == null)
                {
                    throw new InvalidOperationException(
                        "The temporary XInput output was not assigned to a slot.");
                }

                Interlocked.Exchange(
                    ref gameBarCompatibilityOutputDevices[index], compatibilityOutput);
                // Commit routing only after the companion is fully connected
                // and published. The native output continues receiving reports
                // during the whole USB/IP creation interval.
                Interlocked.Exchange(ref gameBarCompatibilityRoutingActive[index], 1);
                try
                {
                    nativeOutput.ResetState();
                }
                catch (Exception resetEx)
                {
                    // The companion is already live. A native neutral-report
                    // failure must not roll back or tear down the valid route.
                    StartupDiag($"GameBar compatibility native reset failed controller={index + 1} {resetEx.GetType().Name}: {resetEx.Message}");
                }
                gameBarCompatibilityNextRetryUtc[index] = DateTime.MinValue;
                StartupDiag($"GameBar compatibility activated controller={index + 1} native={Global.OutContType[index]} companion=X360");
            }
            catch (Exception ex)
            {
                if (compatibilityOutput != null &&
                    outputslotMan.GetOutSlotDevice(compatibilityOutput) != null)
                {
                    outputslotMan.DeferredRemoval(compatibilityOutput, -1,
                        outputDevices, true);
                }

                Interlocked.Exchange(
                    ref gameBarCompatibilityOutputDevices[index], null);
                Interlocked.Exchange(ref gameBarCompatibilityRoutingActive[index], 0);
                gameBarCompatibilityNextRetryUtc[index] =
                    DateTime.UtcNow + TimeSpan.FromSeconds(2);
                StartupDiag($"GameBar compatibility activation failed controller={index + 1} {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void DeactivateGameBarCompatibilityOutput(int index)
        {
            lock (gameBarCompatibilityOutputLock)
            {
                DeactivateGameBarCompatibilityOutputCore(index);
            }
        }

        private void DeactivateGameBarCompatibilityOutputCore(int index)
        {
            gameBarCompatibilityNextRetryUtc[index] = DateTime.MinValue;
            // Return the report path to the native output before withdrawing or
            // disconnecting the companion. Reports never observe a null route.
            Interlocked.Exchange(ref gameBarCompatibilityRoutingActive[index], 0);
            OutputDevice compatibilityOutput = Interlocked.Exchange(
                ref gameBarCompatibilityOutputDevices[index], null);
            if (compatibilityOutput == null)
            {
                return;
            }

            try
            {
                compatibilityOutput?.ResetState();
                if (compatibilityOutput != null &&
                    outputslotMan.GetOutSlotDevice(compatibilityOutput) != null)
                {
                    outputslotMan.DeferredRemoval(compatibilityOutput, -1,
                        outputDevices, true);
                }
            }
            catch (Exception ex)
            {
                StartupDiag($"GameBar compatibility removal failed controller={index + 1} {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref gameBarCompatibilityRoutingActive[index], 0);
            }

            StartupDiag($"GameBar compatibility deactivated controller={index + 1} native={Global.OutContType[index]}");
        }

        private void StopAllGameBarCompatibilityOutputs()
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                DeactivateGameBarCompatibilityOutput(i);
            }
        }

        public void UpdateGameBarState()
        {
            if (!running)
            {
                return;
            }

            if (Interlocked.Exchange(ref gameBarStateUpdateGate, 1) == 1)
            {
                return;
            }

            try
            {
                bool anyMutePending = HasAnyPendingDualSenseMuteProfile();
                bool anyCompatibilityConfigured = HasAnyConfiguredGameBarCompatibility();
                bool anyCompatibilityActive = IsAnyGameBarCompatibilityActive();

                if (!anyMutePending && !anyCompatibilityConfigured &&
                    !anyCompatibilityActive)
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;
                if (now - gameBarLastVisibilityCheckUtc < TimeSpan.FromMilliseconds(100))
                {
                    return;
                }

                gameBarLastVisibilityCheckUtc = now;
                bool gameBarVisible = gameBarIntegration.IsGameBarVisible();
                LogGameBarDetectionIfVerbose(now, gameBarVisible,
                    anyCompatibilityConfigured, anyCompatibilityActive);
                if (gameBarVisible)
                {
                    gameBarLastVisibleUtc = now;
                    UpdateGameBarCompatibilityOutputs(true);
                    return;
                }

                ProcessPendingDualSenseMuteProfiles();
                // Publish the native route before removing the companion so
                // the report path never observes a missing output device.
                UpdateGameBarCompatibilityOutputs(false);
            }
            catch (Exception ex)
            {
                StartupDiag($"UpdateGameBarState exception {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref gameBarStateUpdateGate, 0);
            }
        }

        private void LogGameBarDetectionIfVerbose(DateTime now, bool gameBarVisible,
            bool anyCompatibilityConfigured, bool anyCompatibilityActive)
        {
            if (!Global.VerboseStartupLogging)
            {
                return;
            }

            bool shouldLog = !gameBarVerboseDetectionLogInitialized ||
                gameBarVisible != gameBarVerboseLastVisible ||
                now - gameBarVerboseLastDetectionLogUtc > TimeSpan.FromSeconds(30);

            if (!shouldLog)
            {
                return;
            }

            gameBarVerboseDetectionLogInitialized = true;
            gameBarVerboseLastVisible = gameBarVisible;
            gameBarVerboseLastDetectionLogUtc = now;
            StartupDiag($"GameBar detection visible={gameBarVisible} compatibilityConfigured={anyCompatibilityConfigured} compatibilityActive={anyCompatibilityActive} " +
                $"{gameBarIntegration.CaptureLastDetectionSummary()} controllers={BuildGameBarPriorityStateSummary()}");
        }

        private string BuildGameBarPriorityStateSummary()
        {
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                if (DS4Controllers[i] == null &&
                    Volatile.Read(ref gameBarCompatibilityRoutingActive[i]) == 0)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append(" ");
                }

                builder.Append("C");
                builder.Append(i + 1);
                builder.Append("[connected=");
                builder.Append(DS4Controllers[i] != null);
                builder.Append(",compatibility=");
                builder.Append(Global.GameBarControllerCompatibility[i]);
                builder.Append(",compatibilityActive=");
                builder.Append(Volatile.Read(ref gameBarCompatibilityRoutingActive[i]) == 1);
                builder.Append("]");
            }

            return builder.Length == 0 ? "none" : builder.ToString();
        }

        private bool RunProfileActionWithReportingPaused(int ind, Action action)
        {
            DS4Device device = ind >= 0 && ind < DS4Controllers.Length ? DS4Controllers[ind] : null;
            if (device == null)
            {
                action?.Invoke();
                return true;
            }

            bool actionRan = false;
            device.HaltReportingRunAction(() =>
            {
                actionRan = true;
                action?.Invoke();
            });

            return actionRan;
        }

        private bool HasAnyPendingDualSenseMuteProfile()
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                if (dualSenseMuteProfilePending[i])
                {
                    return true;
                }
            }

            return false;
        }

        private void QueueDualSenseMuteProfile(int ind, string profileName)
        {
            if (string.IsNullOrEmpty(profileName))
            {
                return;
            }

            string profilePath = Path.Combine(appdatapath, "Profiles", $"{profileName}.xml");
            if (!File.Exists(profilePath))
            {
                LogDebug($"DualSense mute profile action skipped. Profile '{profileName}' was not found.", true);
                return;
            }

            dualSenseMuteRequestedProfileName[ind] = profileName;
            dualSenseMuteProfilePending[ind] = true;
        }

        private void ProcessPendingDualSenseMuteProfiles()
        {
            for (int i = 0; i < MAX_DS4_CONTROLLER_COUNT; i++)
            {
                if (!dualSenseMuteProfilePending[i])
                {
                    continue;
                }

                string profileName = dualSenseMuteRequestedProfileName[i];
                bool profileLoaded = false;
                bool actionRan = RunProfileActionWithReportingPaused(i,
                    () => profileLoaded = Global.LoadTempProfile(i, profileName, false, this));

                if (!actionRan)
                {
                    continue;
                }

                dualSenseMuteProfilePending[i] = false;
                dualSenseMuteRequestedProfileName[i] = string.Empty;

                if (!profileLoaded)
                {
                    LogDebug($"DualSense mute profile action failed to load '{profileName}'.", true);
                }
            }
        }

        private void CheckDualSenseMuteButtonProfileActions(int ind, DS4State cState)
        {
            if (!(DS4Controllers[ind] is InputDevices.DualSenseDevice dualSenseDevice))
            {
                dualSenseMuteButtonWasDown[ind] = false;
                dualSenseMuteLedOverrideActive[ind] = false;
                dualSenseMuteRememberedOffProfileName[ind] = string.Empty;
                return;
            }

            bool muteMicrophoneEnabled = Global.DualSenseMuteButtonMutesMicrophone[ind];
            bool muteLightEnabled = Global.DualSenseMuteButtonLightEnabled[ind] ||
                muteMicrophoneEnabled;
            if (!muteLightEnabled)
            {
                if (dualSenseMuteLedOverrideActive[ind])
                {
                    dualSenseDevice.SetProfileMuteLedState(false, false);
                    dualSenseMuteLedOverrideActive[ind] = false;
                }

                dualSenseDevice.SetProfileMicrophoneMuteState(false, false);
                dualSenseMuteButtonWasDown[ind] = cState.Mute;
                return;
            }

            bool muteDown = cState.Mute;
            if (muteDown && !dualSenseMuteButtonWasDown[ind])
            {
                dualSenseMuteLedOn[ind] = !dualSenseMuteLedOn[ind];
                dualSenseDevice.SetProfileMuteLedState(true, dualSenseMuteLedOn[ind]);
                dualSenseMuteLedOverrideActive[ind] = true;

                if (!muteMicrophoneEnabled)
                {
                    string requestedProfileName;
                    if (dualSenseMuteLedOn[ind])
                    {
                        requestedProfileName = Global.DualSenseMuteOnProfileName[ind];
                        dualSenseMuteRememberedOffProfileName[ind] = Global.DualSenseMuteOffProfileName[ind];
                    }
                    else
                    {
                        requestedProfileName = Global.DualSenseMuteOffProfileName[ind];
                        if (string.IsNullOrEmpty(requestedProfileName))
                        {
                            requestedProfileName = dualSenseMuteRememberedOffProfileName[ind];
                        }
                    }

                    QueueDualSenseMuteProfile(ind, requestedProfileName);
                }
            }
            else if (!dualSenseMuteLedOverrideActive[ind])
            {
                dualSenseDevice.SetProfileMuteLedState(true, dualSenseMuteLedOn[ind]);
                dualSenseMuteLedOverrideActive[ind] = true;
            }

            dualSenseDevice.SetProfileMicrophoneMuteState(muteMicrophoneEnabled,
                dualSenseMuteLedOn[ind]);
            if (muteMicrophoneEnabled)
            {
                dualSenseMuteRememberedOffProfileName[ind] = string.Empty;
                dualSenseMuteButtonWasDown[ind] = muteDown;
                return;
            }

            dualSenseMuteButtonWasDown[ind] = muteDown;
        }

        private void StartGameBarStateTimer()
        {
            if (gameBarStateTimer != null)
            {
                return;
            }

            gameBarStateTimer = new System.Threading.Timer(_ => UpdateGameBarState(),
                null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        }

        private void StopGameBarStateTimer()
        {
            System.Threading.Timer timer = Interlocked.Exchange(ref gameBarStateTimer, null);
            timer?.Dispose();
        }

        // Called every time a new input report has arrived
        protected void On_Report(DS4Device device, EventArgs e, int ind)
        {
            if (ind != -1)
            {
                int startupReportCount = 0;
                bool startupReportDiag = false;
                if (Global.VerboseStartupLogging)
                {
                    startupReportCount = ++startupReportDiagCounts[ind];
                    startupReportDiag = startupReportCount <= 5 || startupReportCount == 50;
                    if (startupReportDiag)
                    {
                        StartupDiag($"On_Report enter index={ind} count={startupReportCount} synced={device.isSynced()} latency={device.Latency} useDInputOnly={useDInputOnly[ind]} activeOut={activeOutDevType[ind]} outDev={outputDevices[ind]?.GetDeviceType() ?? "null"}");
                    }
                }

                string devError = tempStrings[ind] = device.error;
                if (!string.IsNullOrEmpty(devError))
                {
                    LogDebug(devError);
                }

                if (inWarnMonitor[ind])
                {
                    int flashWhenLateAt = getFlashWhenLateAt();
                    if (!lag[ind] && device.Latency >= flashWhenLateAt)
                    {
                        lag[ind] = true;
                        LagFlashWarning(device, ind, true);
                    }
                    else if (lag[ind] && device.Latency < flashWhenLateAt)
                    {
                        lag[ind] = false;
                        LagFlashWarning(device, ind, false);
                    }
                }
                else
                {
                    if (DateTime.UtcNow - device.firstActive > TimeSpan.FromSeconds(5))
                    {
                        inWarnMonitor[ind] = true;
                    }
                }

                DS4State cState, tempControlState;
                if (!device.PerformStateMerge)
                {
                    cState = CurrentState[ind];
                    device.getRawCurrentState(cState);
                    tempControlState = CurrentState[ind];
                }
                else
                {
                    cState = device.JointState;
                    device.MergeStateData(cState);
                    // Need to copy state object info for use in UDP server
                    cState.CopyTo(CurrentState[ind]);
                    tempControlState = CurrentState[ind];
                }

                DS4State pState = device.getPreviousStateRef();
                //device.getPreviousState(PreviousState[ind]);
                //DS4State pState = PreviousState[ind];

                if (device.firstReport && device.isSynced())
                {
                    // Only send Log message when device is considered a primary device
                    if (device.PrimaryDevice)
                    {
                        if (File.Exists(Path.Combine(appdatapath, "Profiles", $"{ProfilePath[ind]}.xml")))
                        {
                            string prolog = string.Format(DS4WinWPF.Properties.Resources.UsingProfile, (ind + 1).ToString(), ProfilePath[ind], $"{device.Battery}");
                            LogDebug(prolog);
                            AppLogger.LogToTray(prolog);
                        }
                        else
                        {
                            string prolog = string.Format(DS4WinWPF.Properties.Resources.NotUsingProfile, (ind + 1).ToString(), $"{device.Battery}");
                            LogDebug(prolog);
                            AppLogger.LogToTray(prolog);
                        }
                    }

                    device.firstReport = false;
                }

                if (device.PrimaryDevice && Global.UseIconChoice == TrayIconChoice.Battery)
                {
                    InvokeBatteryChanged(cState.Battery);
                }

                if (!device.PrimaryDevice)
                {
                    // Make sure a joined device is still linked
                    int jointInd = device.JointDeviceSlotNumber;
                    if (device.OutputMapGyro &&
                        jointInd != DS4Device.DEFAULT_JOINT_SLOT_NUMBER)
                    {
                        // Output changes from Gyro data early. Seems better to ME... REE
                        GyroOutMode imuOutMode = Global.GetGyroOutMode(device.JointDeviceSlotNumber);
                        if (imuOutMode != GyroOutMode.None)
                        {
                            if (imuOutMode == GyroOutMode.Mouse)
                            {
                                outputKBMHandler.Sync();
                            }
                            else if (imuOutMode == GyroOutMode.MouseJoystick)
                            {
                                // Add new Mapping method and add data to
                                // parent device state
                                DS4State tempMapState = MappedState[jointInd];
                                Mapping.TempMouseJoystick(jointInd, tempMapState);
                                if (!useDInputOnly[jointInd])
                                {
                                    GetReportOutputDevice(jointInd)?.ConvertandSendReport(tempMapState, jointInd);
                                }
                            }
                        }
                    }
                    else if (!device.OutputMapGyro)
                    {
                        // Copy for use in UDP
                        tempControlState.Motion = device.GetRawCurrentStateRef().Motion;
                    }

                    // Skip mapping routine if part of a joined device
                    return;
                }

                CheckGameBarHomeButton(ind, cState, tempControlState, pState);
                CheckDualSenseMuteButtonProfileActions(ind, cState);

                if (getEnableTouchToggle(ind))
                {
                    CheckForTouchToggle(ind, cState, pState);
                }

                cState = device.Debouncer.ProcessInput(cState);

                if (startupReportDiag)
                {
                    StartupDiag($"On_Report pre-map index={ind} count={startupReportCount} buttons Cross={cState.Cross} Circle={cState.Circle} PS={cState.PS} LX={cState.LX} LY={cState.LY} RX={cState.RX} RY={cState.RY} L2={cState.L2} R2={cState.R2}");
                }

                cState = Mapping.SetCurveAndDeadzone(ind, cState, TempState[ind]);

                if (!recordingMacro && (useTempProfile[ind] ||
                    containsCustomAction(ind) || containsCustomExtras(ind) ||
                    getProfileActionCount(ind) > 0))
                {
                    DS4State tempMapState = MappedState[ind];
                    DS4State oscMapState = oscState[ind];

                    if (isUsingOSCSender() && oscSender != null)
                    {
                        OSCPreMappingStep(ind, cState, tempMapState, oscMapState);
                    }

                    if (startupReportDiag)
                    {
                        StartupDiag($"On_Report MapCustom begin index={ind} count={startupReportCount}");
                    }
                    Mapping.MapCustom(ind, cState, tempMapState, ExposedState[ind], touchPad[ind], this);
                    if (startupReportDiag)
                    {
                        StartupDiag($"On_Report MapCustom end index={ind} count={startupReportCount}");
                    }

                    // Copy current Touchpad and Gyro data
                    // Might change to use new DS4State.CopyExtrasTo method
                    tempMapState.Motion = cState.Motion;
                    tempMapState.ds4Timestamp = cState.ds4Timestamp;
                    tempMapState.FrameCounter = cState.FrameCounter;
                    tempMapState.TouchPacketCounter = cState.TouchPacketCounter;
                    tempMapState.TrackPadTouch0 = cState.TrackPadTouch0;
                    tempMapState.TrackPadTouch1 = cState.TrackPadTouch1;

                    if (isUsingOSCServer())
                    {
                        OSCPostMappingStep(tempMapState, oscMapState);
                    }

                    cState = tempMapState;

                }

                if (!useDInputOnly[ind])
                {
                    // Perform this virtual trigger button check in post
                    if (activeOutDevType[ind].Normalize() == OutContType.ViiperDS4)
                    {
                        DS4TriggerOutputMode trigMode = Global.GetOutputDS4TriggerMode(ind);
                        if (trigMode == DS4TriggerOutputMode.Default)
                        {
                            cState.L2Btn = cState.L2 > 0;
                            cState.R2Btn = cState.R2 > 0;
                        }
                        else if (trigMode == DS4TriggerOutputMode.Buttons)
                        {
                            cState.L2Btn = cState.L2 > 0;
                            cState.R2Btn = cState.R2 > 0;
                            // Disable analog output
                            cState.L2 = 0;
                            cState.R2 = 0;
                        }
                    }

                    OutputDevice reportOutput = GetReportOutputDevice(ind);
                    if (startupReportDiag)
                    {
                        StartupDiag($"On_Report ConvertandSendReport begin index={ind} count={startupReportCount} outDev={reportOutput?.GetDeviceType() ?? "null"}");
                    }
                    reportOutput?.ConvertandSendReport(cState, ind);
                    if (startupReportDiag)
                    {
                        StartupDiag($"On_Report ConvertandSendReport end index={ind} count={startupReportCount}");
                    }
                    //testNewReport(ref x360reports[ind], cState, ind);
                    //x360controls[ind]?.SendReport(x360reports[ind]);

                    //x360Bus.Parse(cState, processingData[ind].Report, ind);
                    // We push the translated Xinput state, and simultaneously we
                    // pull back any possible rumble data coming from Xinput consumers.
                    /*if (x360Bus.Report(processingData[ind].Report, processingData[ind].Rumble))
                    {
                        byte Big = processingData[ind].Rumble[3];
                        byte Small = processingData[ind].Rumble[4];

                        if (processingData[ind].Rumble[1] == 0x08)
                        {
                            SetDevRumble(device, Big, Small, ind);
                        }
                    }
                    */
                }
                else
                {
                    // UseDInputOnly profile may re-map sixaxis gyro sensor values as a VJoy joystick axis (steering wheel emulation mode using VJoy output device). Handle this option because VJoy output works even in USeDInputOnly mode.
                    // If steering wheel emulation uses LS/RS/R2/L2 output axies then the profile should NOT use UseDInputOnly option at all because those require a virtual output device.
                    SASteeringWheelEmulationAxisType steeringWheelMappedAxis = Global.GetSASteeringWheelEmulationAxis(ind);
                    switch (steeringWheelMappedAxis)
                    {
                        case SASteeringWheelEmulationAxisType.None: break;

                        case SASteeringWheelEmulationAxisType.VJoy1X:
                        case SASteeringWheelEmulationAxisType.VJoy2X:
                            VJoyFeeder.vJoyFeeder.FeedAxisValue(cState.SASteeringWheelEmulationUnit, ((((uint)steeringWheelMappedAxis) - ((uint)SASteeringWheelEmulationAxisType.VJoy1X)) / 3) + 1, VJoyFeeder.HID_USAGES.HID_USAGE_X);
                            break;

                        case SASteeringWheelEmulationAxisType.VJoy1Y:
                        case SASteeringWheelEmulationAxisType.VJoy2Y:
                            VJoyFeeder.vJoyFeeder.FeedAxisValue(cState.SASteeringWheelEmulationUnit, ((((uint)steeringWheelMappedAxis) - ((uint)SASteeringWheelEmulationAxisType.VJoy1X)) / 3) + 1, VJoyFeeder.HID_USAGES.HID_USAGE_Y);
                            break;

                        case SASteeringWheelEmulationAxisType.VJoy1Z:
                        case SASteeringWheelEmulationAxisType.VJoy2Z:
                            VJoyFeeder.vJoyFeeder.FeedAxisValue(cState.SASteeringWheelEmulationUnit, ((((uint)steeringWheelMappedAxis) - ((uint)SASteeringWheelEmulationAxisType.VJoy1X)) / 3) + 1, VJoyFeeder.HID_USAGES.HID_USAGE_Z);
                            break;

                        default: break;
                    }
                }

                // Output any synthetic events.
                if (startupReportDiag)
                {
                    StartupDiag($"On_Report Mapping.Commit begin index={ind} count={startupReportCount}");
                }
                Mapping.Commit(ind);
                if (startupReportDiag)
                {
                    StartupDiag($"On_Report Mapping.Commit end index={ind} count={startupReportCount}");
                }

                // Update the Lightbar color
                if (startupReportDiag)
                {
                    StartupDiag($"On_Report updateLightBar begin index={ind} count={startupReportCount}");
                }
                DS4LightBar.updateLightBar(device, ind);
                if (startupReportDiag)
                {
                    StartupDiag($"On_Report updateLightBar end index={ind} count={startupReportCount}");
                }

                if (device.PerformStateMerge)
                {
                    device.PreserveMergedStateData();
                }

                if (device.PerformStateMerge && !device.OutputMapGyro)
                {
                    // Copy for use in UDP
                    tempControlState.Motion = device.GetRawCurrentStateRef().Motion;
                }

                if (startupReportDiag)
                {
                    StartupDiag($"On_Report exit index={ind} count={startupReportCount}");
                }
            }
        }

        private static void OSCPostMappingStep(DS4State tempMapState, DS4State oscMapState)
        {
            tempMapState.Cross |= oscMapState.Cross;
            tempMapState.Square |= oscMapState.Square;
            tempMapState.Circle |= oscMapState.Circle;
            tempMapState.Triangle |= oscMapState.Triangle;
            tempMapState.R1 |= oscMapState.R1;
            tempMapState.R3 |= oscMapState.R3;
            tempMapState.L1 |= oscMapState.L1;
            tempMapState.L3 |= oscMapState.L3;
            tempMapState.DpadUp |= oscMapState.DpadUp;
            tempMapState.DpadLeft |= oscMapState.DpadLeft;
            tempMapState.DpadRight |= oscMapState.DpadRight;
            tempMapState.DpadDown |= oscMapState.DpadDown;
            tempMapState.Options |= oscMapState.Options;
            tempMapState.Share |= oscMapState.Share;

            tempMapState.LX = oscMapState.LX != 128 ? oscMapState.LX : tempMapState.LX;
            tempMapState.LY = oscMapState.LY != 128 ? oscMapState.LY : tempMapState.LY;
            tempMapState.L2 = oscMapState.L2 != 0 ? oscMapState.L2 : tempMapState.L2;
            tempMapState.RX = oscMapState.RX != 128 ? oscMapState.RX : tempMapState.RX;
            tempMapState.RY = oscMapState.RY != 128 ? oscMapState.RY : tempMapState.RY;
            tempMapState.R2 = oscMapState.R2 != 0 ? oscMapState.R2 : tempMapState.R2;
        }

        private void OSCPreMappingStep(int ind, DS4State cState, DS4State tempMapState,
            DS4State oscMapState)
        {
            if (cState.Battery != oscMapState.Battery)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + ind + "/battery", Convert.ToInt32(cState.Battery)));
                oscMapState.Battery = cState.Battery;
            }
            cState.Cross |= oscMapState.Cross;
            cState.Square |= oscMapState.Square;
            cState.Circle |= oscMapState.Circle;
            cState.Triangle |= oscMapState.Triangle;
            cState.R1 |= oscMapState.R1;
            cState.R3 |= oscMapState.R3;
            cState.L1 |= oscMapState.L1;
            cState.L3 |= oscMapState.L3;
            cState.DpadUp |= oscMapState.DpadUp;
            cState.DpadLeft |= oscMapState.DpadLeft;
            cState.DpadRight |= oscMapState.DpadRight;
            cState.DpadDown |= oscMapState.DpadDown;
            cState.Options |= oscMapState.Options;
            cState.Share |= oscMapState.Share;

            cState.LX = oscMapState.LX != 128 ? oscMapState.LX : cState.LX;
            cState.LY = oscMapState.LY != 128 ? oscMapState.LY : cState.LY;
            cState.L2 = oscMapState.L2 != 0 ? oscMapState.L2 : cState.L2;
            cState.RX = oscMapState.RX != 128 ? oscMapState.RX : cState.RX;
            cState.RY = oscMapState.RY != 128 ? oscMapState.RY : cState.RY;
            cState.R2 = oscMapState.R2 != 0 ? oscMapState.R2 : cState.R2;

            CompareAndSendChangesToOSC(ind, tempMapState, cState);
        }

        private void CompareAndSendChangesToOSC(int index, DS4State oldState, DS4State newState)
        {
            // Buttons 
            if (oldState.Square != newState.Square)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/square", newState.Square == true ? 1 : 0));
            }

            if (oldState.Triangle != newState.Triangle)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/triangle", newState.Triangle == true ? 1 : 0));
            }

            if (oldState.Circle != newState.Circle)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/circle", newState.Circle == true ? 1 : 0));
            }

            if (oldState.Cross != newState.Cross)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/cross", newState.Cross == true ? 1 : 0));
            }

            if (oldState.DpadUp != newState.DpadUp)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/dpadup", newState.DpadUp == true ? 1 : 0));
            }

            if (oldState.DpadDown != newState.DpadDown)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/dpaddown", newState.DpadDown == true ? 1 : 0));
            }

            if (oldState.DpadLeft != newState.DpadLeft)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/dpadleft", newState.DpadLeft == true ? 1 : 0));
            }

            if (oldState.DpadRight != newState.DpadRight)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/dpadright", newState.DpadRight == true ? 1 : 0));
            }

            if (oldState.L1 != newState.L1)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/l1", newState.L1 == true ? 1 : 0));
            }

            if (oldState.L3 != newState.L3)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/l3", newState.L3 == true ? 1 : 0));
            }

            if (oldState.R1 != newState.R1)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/r1", newState.R1 == true ? 1 : 0));
            }

            if (oldState.R3 != newState.R3)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/r3", newState.R3 == true ? 1 : 0));
            }

            if (oldState.Options != newState.Options)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/options", newState.Options == true ? 1 : 0));
            }

            if (oldState.Share != newState.Share)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/share", newState.Share == true ? 1 : 0));
            }

            if (oldState.PS != newState.PS)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/ps", newState.PS == true ? 1 : 0));
            }

            // Sticks
            if (oldState.LX != newState.LX)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/lx", Convert.ToInt32(newState.LX)));
            }

            if (oldState.LY != newState.LY)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/ly", Convert.ToInt32(newState.LY)));
            }

            if (oldState.RX != newState.RX)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/rx", Convert.ToInt32(newState.RX)));
            }

            if (oldState.RY != newState.RY)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/ry", Convert.ToInt32(newState.RY)));
            }

            // Triggers
            if (oldState.L2 != newState.L2)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/l2", Convert.ToInt32(newState.L2)));
            }

            if (oldState.R2 != newState.R2)
            {
                SendOsc(new OscMessage("/ds4windows/monitor/" + index + "/r2", Convert.ToInt32(newState.R2)));
            }

            // if (oldState.Battery != newState.Battery)
            // {
            //     AppLogger.LogToGui("BATTERY " + oldState.Battery + " : " + newState.Battery, false);
            //     SendOsc(new SharpOSC.OscMessage("/ds4windows/monitor/" + index + "/battery", Convert.ToInt32(newState.Battery)));
            // }
        }

        private void LagFlashWarning(DS4Device device, int ind, bool on)
        {
            if (on)
            {
                lag[ind] = true;
                LogDebug(string.Format(DS4WinWPF.Properties.Resources.LatencyOverTen, (ind + 1), device.Latency), true);
                if (getFlashWhenLate())
                {
                    DS4Color color = new DS4Color { red = 50, green = 0, blue = 0 };
                    DS4LightBar.forcedColor[ind] = color;
                    DS4LightBar.forcedFlash[ind] = 2;
                    DS4LightBar.forcelight[ind] = true;
                }
            }
            else
            {
                lag[ind] = false;
                LogDebug(DS4WinWPF.Properties.Resources.LatencyNotOverTen.Replace("*number*", (ind + 1).ToString()));
                DS4LightBar.forcelight[ind] = false;
                DS4LightBar.forcedFlash[ind] = 0;
                device.LightBarColor = getMainColor(ind);
            }
        }

        public DS4Controls GetActiveInputControl(int ind)
        {
            DS4State cState = CurrentState[ind];
            DS4StateExposed eState = ExposedState[ind];
            Mouse tp = touchPad[ind];
            DS4Controls result = DS4Controls.None;

            if (DS4Controllers[ind] != null)
            {
                if (Mapping.getBoolButtonMapping(cState.Cross))
                    result = DS4Controls.Cross;
                else if (Mapping.getBoolButtonMapping(cState.Circle))
                    result = DS4Controls.Circle;
                else if (Mapping.getBoolButtonMapping(cState.Triangle))
                    result = DS4Controls.Triangle;
                else if (Mapping.getBoolButtonMapping(cState.Square))
                    result = DS4Controls.Square;
                else if (Mapping.getBoolButtonMapping(cState.L1))
                    result = DS4Controls.L1;
                else if (Mapping.getBoolTriggerMapping(cState.L2))
                    result = DS4Controls.L2;
                else if (Mapping.getBoolButtonMapping(cState.L3))
                    result = DS4Controls.L3;
                else if (Mapping.getBoolButtonMapping(cState.R1))
                    result = DS4Controls.R1;
                else if (Mapping.getBoolTriggerMapping(cState.R2))
                    result = DS4Controls.R2;
                else if (Mapping.getBoolButtonMapping(cState.R3))
                    result = DS4Controls.R3;
                else if (Mapping.getBoolButtonMapping(cState.DpadUp))
                    result = DS4Controls.DpadUp;
                else if (Mapping.getBoolButtonMapping(cState.DpadDown))
                    result = DS4Controls.DpadDown;
                else if (Mapping.getBoolButtonMapping(cState.DpadLeft))
                    result = DS4Controls.DpadLeft;
                else if (Mapping.getBoolButtonMapping(cState.DpadRight))
                    result = DS4Controls.DpadRight;
                else if (Mapping.getBoolButtonMapping(cState.Share))
                    result = DS4Controls.Share;
                else if (Mapping.getBoolButtonMapping(cState.Options))
                    result = DS4Controls.Options;
                else if (Mapping.getBoolButtonMapping(cState.PS))
                    result = DS4Controls.PS;
                else if (Mapping.getBoolAxisDirMapping(cState.LX, true))
                    result = DS4Controls.LXPos;
                else if (Mapping.getBoolAxisDirMapping(cState.LX, false))
                    result = DS4Controls.LXNeg;
                else if (Mapping.getBoolAxisDirMapping(cState.LY, true))
                    result = DS4Controls.LYPos;
                else if (Mapping.getBoolAxisDirMapping(cState.LY, false))
                    result = DS4Controls.LYNeg;
                else if (Mapping.getBoolAxisDirMapping(cState.RX, true))
                    result = DS4Controls.RXPos;
                else if (Mapping.getBoolAxisDirMapping(cState.RX, false))
                    result = DS4Controls.RXNeg;
                else if (Mapping.getBoolAxisDirMapping(cState.RY, true))
                    result = DS4Controls.RYPos;
                else if (Mapping.getBoolAxisDirMapping(cState.RY, false))
                    result = DS4Controls.RYNeg;
                else if (Mapping.getBoolTouchMapping(tp.leftDown))
                    result = DS4Controls.TouchLeft;
                else if (Mapping.getBoolTouchMapping(tp.rightDown))
                    result = DS4Controls.TouchRight;
                else if (Mapping.getBoolTouchMapping(tp.multiDown))
                    result = DS4Controls.TouchMulti;
                else if (Mapping.getBoolTouchMapping(tp.upperDown))
                    result = DS4Controls.TouchUpper;
            }

            return result;
        }

        public bool[] touchreleased = new bool[MAX_DS4_CONTROLLER_COUNT] { true, true, true, true, true, true, true, true },
            touchslid = new bool[MAX_DS4_CONTROLLER_COUNT] { false, false, false, false, false, false, false, false };

        public Dispatcher EventDispatcher { get => eventDispatcher; }
        public OutputSlotManager OutputslotMan { get => outputslotMan; }

        protected void CheckForTouchToggle(int deviceID, DS4State cState, DS4State pState)
        {
            if (!IsUsingTouchpadForControls(deviceID) && cState.Touch1 && pState.PS)
            {
                if (GetTouchActive(deviceID) && touchreleased[deviceID])
                {
                    TouchActive[deviceID] = false;
                    LogDebug(DS4WinWPF.Properties.Resources.TouchpadMovementOff);
                    AppLogger.LogToTray(DS4WinWPF.Properties.Resources.TouchpadMovementOff);
                    touchreleased[deviceID] = false;
                }
                else if (touchreleased[deviceID])
                {
                    TouchActive[deviceID] = true;
                    LogDebug(DS4WinWPF.Properties.Resources.TouchpadMovementOn);
                    AppLogger.LogToTray(DS4WinWPF.Properties.Resources.TouchpadMovementOn);
                    touchreleased[deviceID] = false;
                }
            }
            else
                touchreleased[deviceID] = true;
        }

        public void StartTPOff(int deviceID)
        {
            if (deviceID < CURRENT_DS4_CONTROLLER_LIMIT)
            {
                TouchActive[deviceID] = false;
            }
        }

        public void SetTouchpadMovementActive(int deviceID, bool active)
        {
            if (deviceID < CURRENT_DS4_CONTROLLER_LIMIT)
            {
                TouchActive[deviceID] = active;
                touchreleased[deviceID] = true;
            }
        }

        public string TouchpadSlide(int ind)
        {
            DS4State cState = CurrentState[ind];
            string slidedir = "none";
            if (DS4Controllers[ind] != null && cState.Touch2 &&
               !(touchPad[ind].dragging || touchPad[ind].dragging2))
            {
                if (touchPad[ind].slideright && !touchslid[ind])
                {
                    slidedir = "right";
                    touchslid[ind] = true;
                }
                else if (touchPad[ind].slideleft && !touchslid[ind])
                {
                    slidedir = "left";
                    touchslid[ind] = true;
                }
                else if (!touchPad[ind].slideleft && !touchPad[ind].slideright)
                {
                    slidedir = "";
                    touchslid[ind] = false;
                }
            }

            return slidedir;
        }

        public void LogDebug(String Data, bool warning = false)
        {
            //Console.WriteLine(System.DateTime.Now.ToString("G") + "> " + Data);
            if (Debug != null)
            {
                DebugEventArgs args = new DebugEventArgs(Data, warning);
                OnDebug(this, args);
            }
        }

        public static void StartupDiag(string data)
        {
            if (!Global.VerboseStartupLogging)
            {
                return;
            }

            startupDiagLogger.Info($"[StartupDiag][T{Thread.CurrentThread.ManagedThreadId}] {data}");
        }

        public void OnDebug(object sender, DebugEventArgs args)
        {
            if (Debug != null)
                Debug(this, args);
        }

        // sets the rumble adjusted with rumble boost. General use method
        public void setRumble(byte heavyMotor, byte lightMotor, int deviceNum)
        {
            if (deviceNum < CURRENT_DS4_CONTROLLER_LIMIT)
            {
                DS4Device device = DS4Controllers[deviceNum];
                if (device != null)
                    SetDevRumble(device, heavyMotor, lightMotor, deviceNum);
                //device.setRumble((byte)lightBoosted, (byte)heavyBoosted);
            }
        }

        // sets the rumble adjusted with rumble boost. Method more used for
        // report handling. Avoid constant checking for a device.
        public void SetDevRumble(DS4Device device,
            byte heavyMotor, byte lightMotor, int deviceNum)
        {
            byte boost = getRumbleBoost(deviceNum);
            uint lightBoosted = ((uint)lightMotor * (uint)boost) / 100;
            if (lightBoosted > 255)
                lightBoosted = 255;
            uint heavyBoosted = ((uint)heavyMotor * (uint)boost) / 100;
            if (heavyBoosted > 255)
                heavyBoosted = 255;

            if (Global.InverseRumbleMotors[deviceNum])
                device.setRumble((byte)heavyBoosted, (byte)lightBoosted);
            else
                device.setRumble((byte)lightBoosted, (byte)heavyBoosted);
        }

        public DS4State getDS4State(int ind)
        {
            return CurrentState[ind];
        }

        public DS4State getDS4StateMapped(int ind)
        {
            return MappedState[ind];
        }

        public DS4State getDS4StateTemp(int ind)
        {
            return TempState[ind];
        }
    }
}
