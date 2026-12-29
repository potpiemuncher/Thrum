/*
Thrum
Copyright (C) 2026  Thrum contributors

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

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using DS4Windows;
using DS4Windows.DS4Control;
using DS4WinWPF.DS4Control;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sensorit.Base;

namespace DS4WindowsTests
{
    /// <summary>
    /// Pins the input engine fixes from the 0.9.0 beta 3 review: debouncing,
    /// filters, gyro mouse, gyro toggles and mouse output.
    /// </summary>
    [TestClass]
    public class Beta3EngineFixTests
    {
        private const int Slot = 6;

        [TestMethod]
        public void DebouncingTurnedOnAfterConnectingTakesEffect()
        {
            var debouncer = new Debouncer(TimeSpan.Zero);
            debouncer.AddDebouncer(nameof(DS4State.Cross));
            debouncer.SetDuration(TimeSpan.FromMilliseconds(50));

            DateTime start = new DateTime(2026, 1, 1);
            Assert.IsTrue(debouncer.ProcessInput(Press(true, start)).Cross);
            Assert.IsTrue(debouncer.ProcessInput(Press(false, start.AddMilliseconds(10))).Cross,
                "a 10 ms bounce must be hidden once a 50 ms debounce is set");
        }

        [TestMethod]
        public void DebouncingTurnedOffAfterConnectingStops()
        {
            var debouncer = new Debouncer(TimeSpan.FromMilliseconds(50));
            debouncer.AddDebouncer(nameof(DS4State.Cross));
            debouncer.SetDuration(TimeSpan.Zero);

            DS4State state = Press(true, new DateTime(2026, 1, 1));
            Assert.AreSame(state, debouncer.ProcessInput(state));
        }

        private static DS4State Press(bool cross, DateTime time) =>
            new DS4State { Cross = cross, ReportTimeStamp = time };

        [TestMethod]
        public void OneEuroFilterResetBehavesLikeANewFilter()
        {
            var used = new OneEuroFilter(1.0, 0.7);
            for (int i = 0; i < 5; i++)
            {
                used.Filter(i * 3.0, 250.0);
            }

            used.Reset();
            var fresh = new OneEuroFilter(1.0, 0.7);
            foreach (double sample in new[] { 20.0, 21.0, 18.0 })
            {
                Assert.AreEqual(fresh.Filter(sample, 250.0), used.Filter(sample, 250.0), 1e-12);
            }
        }

        [TestMethod]
        public void DiagonalScrollPassesTheSizeOfOneInput()
        {
            var handler = new RecordingSendInputHandler();
            handler.PerformMouseWheelEvent(120, -120);

            Assert.AreEqual(2u, handler.Count);
            Assert.AreEqual(Marshal.SizeOf<SendInputHandler.INPUT>(), handler.InputSize);
        }

        private sealed class RecordingSendInputHandler : SendInputHandler
        {
            public uint Count;
            public int InputSize;

            internal override uint SendInputs(uint count, INPUT[] inputs, int inputSize)
            {
                Count = count;
                InputSize = inputSize;
                return count;
            }
        }

        [TestMethod]
        public void AbsoluteTouchClampsEachAxisWithItsOwnValue()
        {
            using var output = new RecordingOutput();
            TouchpadAbsMouseSettings settings = Global.TouchAbsMouse[Slot];
            int savedX = settings.maxZoneX, savedY = settings.maxZoneY;
            bool savedMonitors = Global.absUseAllMonitors;
            try
            {
                Global.absUseAllMonitors = true;
                settings.maxZoneX = 100;
                settings.maxZoneY = 50;

                // Left edge, vertical centre.
                new MouseCursor(Slot, new DS4Device.GyroMouseSens()).TouchesMovedAbsolute(
                    new TouchpadEventArgs(DateTime.UtcNow, false, true,
                        new Touch(10, DS4Touchpad.RES_HALFED_Y, 1)));

                Assert.AreEqual(0.5, output.Kbm.AbsoluteY, 0.01,
                    "a finger at the left edge must not move the pointer to the top");
            }
            finally
            {
                settings.maxZoneX = savedX;
                settings.maxZoneY = savedY;
                Global.absUseAllMonitors = savedMonitors;
            }
        }

        [TestMethod]
        public void StockSmoothingWeightStillMeansNoAveraging()
        {
            Assert.AreEqual(0.5, new GyroMouseInfo().smoothingWeight);
            Assert.AreEqual(0.0, MouseCursor.WeightedAverageFactor(0.5));
            Assert.AreEqual(0.0, MouseCursor.WeightedAverageFactor(0.0));
            Assert.AreEqual(0.5, MouseCursor.WeightedAverageFactor(0.75), 1e-12);
            Assert.AreEqual(1.0, MouseCursor.WeightedAverageFactor(1.0));
        }

        [DataTestMethod]
        [DataRow(0.5, false)]
        [DataRow(0.9, true)]
        public void SmoothingWeightSpreadsAGyroSpikeOverTheNextReports(double weight, bool averaged)
        {
            using var output = new RecordingOutput();
            GyroMouseInfo info = Global.GyroMouseInfo[Slot];
            try
            {
                info.Reset();
                info.enableSmoothing = true;
                info.smoothingMethod = GyroMouseInfo.SmoothingMethod.WeightedAverage;
                info.smoothingWeight = weight;

                var cursor = new MouseCursor(Slot, new DS4Device.GyroMouseSens());
                cursor.sixaxisMoved(Gyro(-4000));
                int afterSpike = output.Kbm.MovedX;
                Assert.AreNotEqual(0, afterSpike, "the test needs a visible movement");
                cursor.sixaxisMoved(Gyro(0));

                Assert.AreEqual(averaged, output.Kbm.MovedX != afterSpike);
            }
            finally
            {
                info.Reset();
            }
        }

        private static SixAxisEventArgs Gyro(int x) => new SixAxisEventArgs(
            DateTime.UtcNow, new SixAxis(x, 0, 0, 0, 0, 0, 0.004));

        [DataTestMethod]
        [DataRow(GyroOutMode.Controls)]
        [DataRow(GyroOutMode.Mouse)]
        [DataRow(GyroOutMode.MouseJoystick)]
        public void GyroToggleFollowsTheSettingOfItsOwnMode(GyroOutMode mode)
        {
            using var gyro = new GyroToggleFixture();
            gyro.SetToggle(mode, true);
            Assert.IsFalse(gyro.Report(mode, false));
            Assert.IsTrue(gyro.Report(mode, true), "first press switches on");
            Assert.IsTrue(gyro.Report(mode, false), "it stays on after letting go");
            Assert.IsFalse(gyro.Report(mode, true), "second press switches off");
            Assert.IsFalse(gyro.Report(mode, false));
        }

        [DataTestMethod]
        [DataRow(GyroOutMode.Mouse)]
        [DataRow(GyroOutMode.MouseJoystick)]
        public void GyroToggleOfAnotherModeChangesNothing(GyroOutMode mode)
        {
            using var gyro = new GyroToggleFixture();
            gyro.SetToggle(GyroOutMode.Controls, true);
            Assert.IsTrue(gyro.Report(mode, true));
            Assert.IsFalse(gyro.Report(mode, false),
                "without its own Toggle the mode only runs while the trigger is held");
        }

        [TestMethod]
        public void GyroToggleSurvivesTheControlsCheckADualShock3MakesFirst()
        {
            using var gyro = new GyroToggleFixture();
            gyro.SetToggle(GyroOutMode.Controls, true);
            gyro.SetToggle(GyroOutMode.Mouse, true);
            // Only the Mouse trigger is pressed; Controls uses another button.
            Global.GetGyroControlsInfo(Slot).triggers = "1";
            var seen = new List<bool>();
            foreach (bool pressed in new[] { false, true, true, false, false })
            {
                Assert.IsFalse(gyro.Report(GyroOutMode.Controls, pressed));
                seen.Add(gyro.Report(GyroOutMode.Mouse, pressed));
            }

            CollectionAssert.AreEqual(new[] { false, true, true, true, true }, seen);
        }

        /// <summary>
        /// A touchpad object for a controller that is not there, with every gyro
        /// mode triggered by Cross.
        /// </summary>
        private sealed class GyroToggleFixture : IDisposable
        {
            private readonly Mouse mouse;
            private readonly DS4State state = new DS4State();

            public GyroToggleFixture()
            {
                Restore();
                Global.GetGyroControlsInfo(Slot).triggers = "0";
                Global.SATriggers[Slot] = "0";
                Global.SAMousestickTriggers[Slot] = "0";
                mouse = NewMouse(Slot);
                typeof(Mouse).GetField("s", BindingFlags.NonPublic | BindingFlags.Instance)
                    .SetValue(mouse, state);
            }

            public void SetToggle(GyroOutMode mode, bool on)
            {
                switch (mode)
                {
                    case GyroOutMode.Controls: mouse.ToggleGyroControls = on; break;
                    case GyroOutMode.Mouse: mouse.ToggleGyroMouse = on; break;
                    default: mouse.ToggleGyroStick = on; break;
                }
            }

            public bool Report(GyroOutMode mode, bool pressed)
            {
                state.Cross = pressed;
                return mouse.IsGyroTriggerActive(mode);
            }

            private static void Restore()
            {
                Global.GetGyroControlsInfo(Slot).Reset();
                Global.SATriggers[Slot] = "-1";
                Global.SAMousestickTriggers[Slot] = "-1";
                Global.GyroMouseToggle[Slot] = false;
                Global.GyroMouseStickToggle[Slot] = false;
            }

            public void Dispose() => Restore();
        }

        internal static Mouse NewMouse(int slot)
        {
            var device = (DS4Device)RuntimeHelpers.GetUninitializedObject(typeof(DS4Device));
            GC.SuppressFinalize(device);
            return new Mouse(slot, device);
        }

        [TestMethod]
        public void FakerInputAddsUpMovementsUntilTheNextSync()
        {
            Assert.AreEqual((short)3, FakerInputHandler.AddMouseMove(5, -2));
            Assert.AreEqual((short)32767, FakerInputHandler.AddMouseMove(32000, 5000));
            Assert.AreEqual((short)-32767, FakerInputHandler.AddMouseMove(-32000, -5000));
            Assert.AreEqual((short)32767, FakerInputHandler.AddMouseMove(10, int.MaxValue));

            Assert.AreEqual(unchecked((byte)-1), FakerInputHandler.AddWheelMove(1, -2));
            Assert.AreEqual(unchecked((byte)-3),
                FakerInputHandler.AddWheelMove(unchecked((byte)-2), -1));
            Assert.AreEqual((byte)127, FakerInputHandler.AddWheelMove(120, 60));
            Assert.AreEqual(unchecked((byte)-127),
                FakerInputHandler.AddWheelMove(unchecked((byte)-120), -60));
        }

        [TestMethod]
        public void FakerInputReportKeepsEveryMovementOfOneControllerReport()
        {
            // The constructor loads the driver library, so fill in only the two
            // fields these methods use.
            Type type = typeof(FakerInputHandler);
            var handler = (FakerInputHandler)RuntimeHelpers.GetUninitializedObject(type);
            FieldInfo reportField = type.GetField("mouseReport",
                BindingFlags.NonPublic | BindingFlags.Instance);
            object report = Activator.CreateInstance(reportField.FieldType);
            reportField.SetValue(handler, report);
            type.GetField("eventLock", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(handler, new ReaderWriterLockSlim());

            handler.MoveRelativeMouse(4, -3);
            handler.MoveRelativeMouse(-1, 5);
            handler.PerformMouseWheelEvent(1, 0);
            handler.PerformMouseWheelEvent(0, -2);

            object Value(string name) => report.GetType().GetProperty(name).GetValue(report);
            Assert.AreEqual((short)3, Value("MouseX"));
            Assert.AreEqual((short)2, Value("MouseY"));
            Assert.AreEqual((byte)1, Value("WheelPosition"));
            Assert.AreEqual(unchecked((byte)-2), Value("HWheelPosition"));
        }

        [DataTestMethod]
        [DataRow("bt_00001124-0000-1000-8000-00805f9b34fb", 0x09CC, false)]
        [DataRow("bt_00001124-0000-1000-8000-00805f9b34fb", 0x05C4, false)]
        [DataRow("usb", 0x09CC, true)]
        [DataRow("bt_00001124-0000-1000-8000-00805f9b34fb", 0x0CE6, true)]
        public void ExclusiveIsOnlyReportedWhenOthersAreReallyShutOut(string name,
            int productId, bool exclusive)
        {
            // OpenDevice only opens a path, so a file stands in for the controller.
            string path = Path.Combine(Path.GetTempPath(),
                $"thrum-{Guid.NewGuid():N}-{name}.tmp");
            File.WriteAllText(path, "x");
            var device = (HidDevice)RuntimeHelpers.GetUninitializedObject(typeof(HidDevice));
            void Set(string field, object value) => typeof(HidDevice).GetField(field,
                BindingFlags.NonPublic | BindingFlags.Instance).SetValue(device, value);
            Set("_devicePath", path);
            Set("handleLock", new object());
            Set("_deviceAttributes", new HidDeviceAttributes(new NativeMethods.HIDD_ATTRIBUTES
            {
                VendorID = 0x054C,
                ProductID = (ushort)productId,
            }));
            try
            {
                device.OpenDevice(true);
                Assert.IsTrue(device.IsOpen);

                bool othersShutOut = false;
                try
                {
                    using FileStream other = new FileStream(path, FileMode.Open,
                        FileAccess.Read, FileShare.ReadWrite);
                }
                catch (IOException)
                {
                    othersShutOut = true;
                }

                Assert.AreEqual(exclusive, othersShutOut);
                Assert.AreEqual(exclusive, device.IsExclusive);
            }
            finally
            {
                device.CloseDevice();
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// Swaps the keyboard and mouse output for one that only writes down what it
    /// was asked to do, and puts the old one back.
    /// </summary>
    internal sealed class RecordingOutput : IDisposable
    {
        private readonly VirtualKBMBase savedHandler = Global.outputKBMHandler;
        private readonly VirtualKBMMapping savedMapping = Global.outputKBMMapping;

        public RecordingKbm Kbm { get; } = new RecordingKbm();

        public RecordingOutput(VirtualKBMMapping mapping = null)
        {
            Global.outputKBMHandler = Kbm;
            Global.outputKBMMapping = mapping ?? new SendInputMapping();
        }

        public void Dispose()
        {
            Global.outputKBMHandler = savedHandler;
            Global.outputKBMMapping = savedMapping;
        }
    }

    internal sealed class RecordingKbm : VirtualKBMBase
    {
        // Macros play on their own thread.
        private readonly List<string> events = new List<string>();
        public string[] Events
        {
            get { lock (events) { return events.ToArray(); } }
        }

        public int MovedX;
        public double AbsoluteY = -1.0;

        private void Add(string entry)
        {
            lock (events)
            {
                events.Add(entry);
            }
        }

        public override bool Connect() => true;
        public override bool Disconnect() => true;
        public override void MoveRelativeMouse(int x, int y) => MovedX += x;
        public override void MoveAbsoluteMouse(double x, double y) => AbsoluteY = y;
        public override void PerformMouseWheelEvent(int vertical, int horizontal) { }
        public override void PerformMouseButtonEvent(uint button) => Add($"mouse {button}");
        public override void PerformMouseButtonPress(uint button) => Add($"mouse {button}");
        public override void PerformMouseButtonRelease(uint button) => Add($"mouse {button}");
        public override void PerformKeyPress(uint key) => Add($"down {key}");
        public override void PerformKeyPressAlt(uint key) => Add($"down {key}");
        public override void PerformKeyRelease(uint key) => Add($"up {key}");
        public override void PerformKeyReleaseAlt(uint key) => Add($"up {key}");
        public override string GetDisplayName() => "test";
        public override string GetIdentifier() => "test";
        public override string GetFullDisplayName() => "test";
    }
}
