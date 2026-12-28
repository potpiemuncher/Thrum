using DS4Windows;
using DS4Windows.InputDevices;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace DS4WindowsTests
{
    /// <summary>
    /// Haptics Thrum makes from audio share one Bluetooth report with the
    /// controller state, so they must bring the haptics mode and nothing else.
    /// </summary>
    [TestClass]
    public class BluetoothStandaloneHapticsTests
    {
        private const int StateOffset = 13;
        private const int HapticsOffset = 78;
        private const int HapticsLength = 64;
        private const int StateLength = 47;

        private static readonly byte[] Confirmed = (byte[])typeof(
            DualSenseDevice).GetField("DefaultBluetoothCombinedState",
                BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        [TestMethod]
        public void RumbleModeIsReplacedByTheConfirmedHapticsMode()
        {
            byte[] state = new byte[StateLength];
            state[0] = 0x5F; // rumble mode, triggers, volumes
            state[2] = 200;
            state[3] = 100;
            state[38] = 0x06; // with improved rumble

            BluetoothStandaloneHapticsState.Apply(state, Confirmed);

            Assert.AreEqual(Confirmed[0] & 0x03, state[0] & 0x03);
            Assert.AreEqual(0, state[0] & 0x02, "Still in rumble mode.");
            Assert.AreEqual(0, state[2]);
            Assert.AreEqual(0, state[3]);
            Assert.AreEqual(Confirmed[38] & 0x04, state[38] & 0x04);
        }

        [TestMethod]
        public void WhatTheProfileSetsIsKept()
        {
            byte[] state = ProfileState();
            byte[] before = (byte[])state.Clone();
            BluetoothStandaloneHapticsState.Apply(state, Confirmed);

            foreach (int index in new[] { 4, 6, 8, 9, 10, 11, 12, 21, 22, 36,
                41, 42, 43, 44, 45, 46 })
            {
                Assert.AreEqual(before[index], state[index],
                    $"State byte {index} was replaced.");
            }
        }

        [TestMethod]
        public void SettingsTheProfileLeavesAloneMatchTheConfirmedFrame()
        {
            byte[] state = new byte[StateLength];
            BluetoothStandaloneHapticsState.Apply(state, Confirmed);
            foreach (int index in new[] { 4, 5, 7, 9, 37, 39 })
            {
                Assert.AreEqual(Confirmed[index], state[index],
                    $"State byte {index}.");
            }

            Assert.AreEqual(0, state[0] & 0x40,
                "The confirmed microphone volume overdrives the microphone.");

            byte[] again = (byte[])state.Clone();
            BluetoothStandaloneHapticsState.Apply(again, Confirmed);
            CollectionAssert.AreEqual(state, again);
        }

        [TestMethod]
        public void StreamerFrameBringsOnlyItsVibration()
        {
            DualSenseDevice device = CreateDevice();
            byte[] profile = ProfileState();
            SeedProfileState(device, profile);

            byte[] frame = StreamerFrame();
            device.WriteBluetoothHapticsStreamerOutputReport(frame, out _);

            byte[] cached = Cached(device);
            CollectionAssert.AreEqual(
                frame.Skip(HapticsOffset).Take(HapticsLength).ToArray(),
                cached.Skip(HapticsOffset).Take(HapticsLength).ToArray());
            byte[] state = cached.Skip(StateOffset).Take(StateLength).ToArray();
            foreach (int index in new[] { 9, 10, 11, 12, 43, 44, 45, 46 })
            {
                Assert.AreEqual(profile[index], state[index],
                    $"The stream replaced state byte {index} of the profile.");
            }

            Assert.AreEqual(0x01, state[0] & 0x03);
            Assert.AreEqual(0L, Get<long>(device,
                "latestBluetoothCombinedNativeStateTimestamp"),
                "The stream passed for a game's own state, which locks the profile out.");
        }

        [TestMethod]
        public void HapticsFromAnAppPutTheControllerInHapticsMode()
        {
            DualSenseDevice device = CreateDevice();
            SeedProfileState(device, ProfileState());
            byte[] samples = Vibration();

            device.WriteStandaloneBluetoothHapticsSamples(samples, 0,
                samples.Length);
            Assert.AreEqual(0x01, Cached(device)[StateOffset] & 0x03);

            // The next profile update must not bring rumble mode back.
            Invoke(device, "PrepareOutReport");
            byte[] report = Get<byte[]>(device, "outputReport");
            Assert.AreEqual(0, report[2] & 0x03);
            Assert.AreEqual(0, report[40] & 0x04);
            Assert.AreEqual(0x40, report[2] & 0x40,
                "The microphone volume is no longer sent.");
            Assert.IsTrue(Get<bool>(device, "outputDirty"));

            // Rumble returns with the end of Audio Haptics.
            device.EndStandaloneBluetoothHaptics();
            Invoke(device, "PrepareOutReport");
            Assert.AreEqual(0x03, report[2] & 0x03);
        }

        [TestMethod]
        public void SilentFramesLeaveRumbleAlone()
        {
            DualSenseDevice device = CreateDevice();
            SeedProfileState(device, ProfileState());
            byte[] silence = new byte[HapticsLength];
            device.WriteStandaloneBluetoothHapticsSamples(silence, 0,
                silence.Length);
            Assert.AreEqual(0x03, Cached(device)[StateOffset] & 0x03);
        }

        [TestMethod]
        public void GameHapticsKeepTheGamesOwnMode()
        {
            // The virtual controller's older haptics report comes through the
            // same method; its state belongs to the game.
            DualSenseDevice device = CreateDevice();
            Assert.IsTrue(device.EnsureBluetoothCombinedOutputTransport());
            byte[] cached = Cached(device);
            cached[StateOffset] = 0x0C;
            byte[] samples = Vibration();
            device.WriteBluetoothHapticsSamples(samples, 0, samples.Length);
            Assert.AreEqual((byte)0x0C, cached[StateOffset]);
            Assert.IsFalse(Lane(device).OwnsActuators(Environment.TickCount64));
        }

        [TestMethod]
        public void StateChangeRidesOnTheStreamAndIsNotLost()
        {
            DualSenseDevice device = CreateDevice();
            SeedProfileState(device, ProfileState());
            byte[] samples = Vibration();
            device.WriteStandaloneBluetoothHapticsSamples(samples, 0,
                samples.Length);
            BluetoothStandaloneHapticsLane lane = Lane(device);
            // There is no controller here, so say the frame arrived.
            lane.FrameSent(Environment.TickCount64, Version(device));

            byte[] report = Get<byte[]>(device, "outputReport");
            Invoke(device, "PrepareOutReport");
            report[2 + 44] = 0x7B; // a new lightbar colour
            Set(device, "outputDirty", true);
            long haptics = Get<long>(device, "bluetoothCombinedHapticsStateWrites");
            Invoke(device, "FlushPreparedOutputReport");

            Assert.AreEqual((byte)0x7B, Cached(device)[StateOffset + 44]);
            StringAssert.Contains(device.LastBluetoothHapticsWriteStatus,
                "next Audio Haptics frame",
                "The colour went out as a report of its own, with silent haptics.");
            Assert.AreEqual(haptics, Get<long>(device,
                "bluetoothCombinedHapticsStateWrites"));
            CollectionAssert.AreEqual(samples, Cached(device)
                .Skip(HapticsOffset).Take(HapticsLength).ToArray());
            Assert.IsTrue(Get<bool>(device, "outputDirty"),
                "No frame carried the colour yet, but it counted as sent.");

            lane.FrameSent(Environment.TickCount64, Version(device));
            Invoke(device, "FlushPreparedOutputReport");
            Assert.IsFalse(Get<bool>(device, "outputDirty"));
        }

        [TestMethod]
        public void LaneFollowsFramesAndSound()
        {
            BluetoothStandaloneHapticsLane lane =
                new BluetoothStandaloneHapticsLane();
            Assert.IsFalse(lane.OwnsActuators(0));
            Assert.IsFalse(lane.IsSending(0));

            lane.SignalAt(1000);
            lane.FrameSent(1000, 7);
            Assert.IsTrue(lane.IsSending(1000 + 30), "A slow write ended it.");
            Assert.IsFalse(lane.IsSending(1000 + 200));
            Assert.IsTrue(lane.OwnsActuators(3000));
            Assert.IsFalse(lane.OwnsActuators(3001));
            Assert.IsTrue(lane.HasCarried(7));
            Assert.IsFalse(lane.HasCarried(8));

            lane.SignalAt(5000);
            lane.Release();
            Assert.IsFalse(lane.OwnsActuators(5000));
        }

        private static byte[] ProfileState()
        {
            byte[] state = new byte[StateLength];
            state[0] = 0x5F;
            state[1] = 0x57;
            state[4] = 0x33;
            state[6] = 0x20;
            state[8] = 0x01;
            state[9] = 0x10; // microphone muted
            state[10] = 0x02;
            state[11] = 0x55;
            state[12] = 0x66;
            state[21] = 0x01;
            state[22] = 0x44;
            state[36] = 0x03;
            state[38] = 0x06;
            state[41] = 0x02;
            state[42] = 0x02;
            state[43] = 0x15;
            state[44] = 0x11;
            state[45] = 0x22;
            state[46] = 0x33;
            return state;
        }

        private static byte[] Vibration()
        {
            byte[] samples = new byte[HapticsLength];
            for (int index = 0; index < samples.Length; index++)
            {
                samples[index] = (byte)(index % 4 < 2 ? 60 : 196);
            }

            return samples;
        }

        private static byte[] StreamerFrame()
        {
            byte[] report = (byte[])typeof(DualSenseDevice).GetMethod(
                "BuildBluetoothCombinedControlReport",
                BindingFlags.Static | BindingFlags.NonPublic).Invoke(null,
                    new object[] { (byte)0, (byte)0, false });
            Vibration().CopyTo(report, HapticsOffset);
            return report;
        }

        private static DualSenseDevice CreateDevice()
        {
            HidDevice hidDevice = (HidDevice)RuntimeHelpers
                .GetUninitializedObject(typeof(HidDevice));
            DualSenseDevice device = new DualSenseDevice(hidDevice,
                "Bluetooth haptics test");
            typeof(DS4Device).GetField("conType",
                BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(device, ConnectionType.BT);
            Set(device, "outputReport", new byte[78]);
            return device;
        }

        private static void SeedProfileState(DualSenseDevice device,
            byte[] state)
        {
            byte[] report = new byte[78];
            report[0] = 0x31;
            state.CopyTo(report, 2);
            typeof(DualSenseDevice).GetMethod("RememberBluetoothProfileState",
                BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(device, new object[] { report });
        }

        private static byte[] Cached(DualSenseDevice device) =>
            Get<byte[]>(device, "latestBluetoothCombinedSpeakerReport");

        private static long Version(DualSenseDevice device) =>
            Get<long>(device, "bluetoothCombinedStateVersion");

        private static BluetoothStandaloneHapticsLane Lane(
            DualSenseDevice device) =>
            Get<BluetoothStandaloneHapticsLane>(device, "standaloneHaptics");

        private static FieldInfo Field(string name)
        {
            for (Type type = typeof(DualSenseDevice); type != null;
                type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance |
                    BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null)
                {
                    return field;
                }
            }

            throw new MissingFieldException(name);
        }

        private static T Get<T>(DualSenseDevice device, string name) =>
            (T)Field(name).GetValue(device);

        private static void Set(DualSenseDevice device, string name,
            object value) => Field(name).SetValue(device, value);

        private static void Invoke(DualSenseDevice device, string name) =>
            typeof(DualSenseDevice).GetMethod(name, BindingFlags.Instance |
                BindingFlags.NonPublic, Type.EmptyTypes).Invoke(device, null);
    }
}
