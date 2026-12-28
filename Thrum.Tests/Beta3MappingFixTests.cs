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
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using DS4Windows;
using DS4Windows.DS4Control;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4WindowsTests
{
    /// <summary>
    /// Pins the button, macro and special action fixes from the 0.9.0 beta 3
    /// review by running the real mapping code with a recorded output.
    /// </summary>
    [TestClass]
    public class Beta3MappingFixTests
    {
        private const ushort KeyA = 65;

        [TestMethod]
        public void HeldToggleIsNotSwitchedAgainByAnotherButtonOnTheSameKey()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.BindKey(DS4Controls.Cross, KeyA, DS4KeyType.Toggle);
            pad.BindKey(DS4Controls.Circle, KeyA, DS4KeyType.None);

            pad.Hold(4, state => state.Cross = true);
            pad.Hold(2);
            CollectionAssert.AreEqual(new[] { "down 65" }, output.Kbm.Events);

            pad.Hold(3, state => state.Cross = true);
            pad.Hold(2);
            CollectionAssert.AreEqual(new[] { "down 65", "up 65" }, output.Kbm.Events);
        }

        [TestMethod]
        public void HeldToggleIsNotSwitchedAgainByAnotherController()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            using var other = new MappedPad(6);
            pad.BindKey(DS4Controls.Cross, KeyA, DS4KeyType.Toggle);
            other.BindKey(DS4Controls.Cross, KeyA, DS4KeyType.Toggle);

            for (int i = 0; i < 4; i++)
            {
                pad.Hold(1, state => state.Cross = true);
                other.Hold(1);
            }

            pad.Hold(2);
            pad.Hold(1, state => state.Cross = true);
            CollectionAssert.AreEqual(new[] { "down 65", "up 65" }, output.Kbm.Events);
        }

        [TestMethod]
        public void AButtonsLightbarColourIsShownWithoutALightbarMacro()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            Global.GetDS4CSetting(5, DS4Controls.Cross).extras = "0,0,1,10,20,30,0,0,0";

            pad.Hold(1, state => state.Cross = true);
            Assert.IsTrue(DS4LightBar.forcelight[5]);
            Assert.AreEqual(20, DS4LightBar.forcedColor[5].green);

            pad.Hold(1);
            Assert.IsFalse(DS4LightBar.forcelight[5]);
        }

        [TestMethod]
        public void EachToggledMouseButtonIsSwitchedByItself()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.BindButton(DS4Controls.Cross, X360Controls.LeftMouse, DS4KeyType.Toggle);
            pad.BindButton(DS4Controls.Circle, X360Controls.RightMouse, DS4KeyType.Toggle);

            pad.Hold(2, state => state.Cross = true);
            pad.Hold(2);
            pad.Hold(2, state => state.Circle = true);
            pad.Hold(2);
            CollectionAssert.AreEqual(new[]
            {
                $"mouse {Global.outputKBMMapping.MOUSEEVENTF_LEFTDOWN}",
                $"mouse {Global.outputKBMMapping.MOUSEEVENTF_RIGHTDOWN}",
            }, output.Kbm.Events);
        }

        [TestMethod]
        public void ReleasingAToggledMouseButtonLeavesTheOthersAlone()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.BindButton(DS4Controls.Cross, X360Controls.LeftMouse, DS4KeyType.Toggle);
            pad.Hold(2, state => state.Cross = true);
            pad.Hold(2);

            Mapping.ReleaseSyntheticState(pad.Slot);
            CollectionAssert.AreEqual(new[]
            {
                $"mouse {Global.outputKBMMapping.MOUSEEVENTF_LEFTDOWN}",
                $"mouse {Global.outputKBMMapping.MOUSEEVENTF_LEFTUP}",
            }, output.Kbm.Events);

            pad.Hold(1, state => state.Cross = true);
            Assert.AreEqual($"mouse {Global.outputKBMMapping.MOUSEEVENTF_LEFTDOWN}",
                output.Kbm.Events.Last(), "the next press switches it on again");
        }

        [TestMethod]
        public void PlayOnceMacroIsNotReplayedByAnotherController()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            using var other = new MappedPad(6);
            pad.BindMacro(DS4Controls.Triangle, KeyA, KeyA);
            other.BindMacro(DS4Controls.Triangle, KeyA, KeyA);

            for (int i = 0; i < 20; i++)
            {
                pad.Hold(1, state => state.Triangle = true);
                Thread.Sleep(5);
                other.Hold(1);
            }

            CollectionAssert.AreEqual(new[] { "down 65", "up 65" }, output.Kbm.Events);
        }

        [TestMethod]
        public void MacroGamepadButtonStaysOnItsOwnController()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            using var other = new MappedPad(6);
            const int crossCode = 261, waitOneSecond = 1300;
            pad.BindMacro(DS4Controls.Triangle, crossCode, waitOneSecond, crossCode);

            bool pressed = SpinWait.SpinUntil(() =>
            {
                pad.Hold(1, state => state.Triangle = true);
                return pad.Mapped.Cross;
            }, 5000);
            other.Hold(1);
            bool leaked = other.Mapped.Cross;
            pad.Hold(1);

            Assert.IsTrue(pressed, "the macro presses Cross on its own controller");
            Assert.IsFalse(leaked, "and on no other");
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                pad.Hold(1);
                return !pad.Mapped.Cross;
            }, 5000), "the macro lets go again");
        }

        [TestMethod]
        public void EveryButtonHasItsOwnMacroEntry()
        {
            int[] entries = Enum.GetValues<DS4Controls>().Select(Mapping.DS4ControltoInt).ToArray();
            CollectionAssert.AllItemsAreUnique(entries);
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(4)]
        [DataRow(7)]
        public void DelayedSpecialActionWorksOnEveryController(int slot)
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(slot);
            pad.AddAction(new SpecialAction("delayed", "Cross", "Key", "65", 0.05));

            pad.Hold(1);
            Assert.IsTrue(SpinWait.SpinUntil(() =>
            {
                pad.Hold(1, state => state.Cross = true);
                return output.Kbm.Events.Contains("down 65");
            }, 2000), "the action never fired");
        }

        private static SpecialAction KeyAction(string name, string trigger, string unload,
            string unloadStyle = "Press") =>
            new SpecialAction(name, trigger, "Key", "65", 0, $"{unloadStyle}\n{unload}");

        [TestMethod]
        public void KeyActionHoldsItsKeyUntilTheUnloadTriggerEveryTime()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.AddAction(KeyAction("hold", "Cross", "Circle"));

            for (int round = 1; round <= 2; round++)
            {
                pad.Hold(3, state => state.Cross = true);
                pad.Hold(3);
                Assert.AreEqual("down 65", output.Kbm.Events.Last(), $"round {round}");
                pad.Hold(3, state => state.Circle = true);
                pad.Hold(3);
                Assert.AreEqual("up 65", output.Kbm.Events.Last(), $"round {round}");
                Assert.AreEqual(round * 2, output.Kbm.Events.Length);
            }
        }

        [TestMethod]
        public void KeyActionCanUseOneButtonForBothTriggers()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.AddAction(KeyAction("toggle", "Cross", "Cross"));

            for (int i = 0; i < 3; i++)
            {
                pad.Hold(3, state => state.Cross = true);
                pad.Hold(3);
            }

            CollectionAssert.AreEqual(new[] { "down 65", "up 65", "down 65" },
                output.Kbm.Events);
        }

        [TestMethod]
        public void KeyActionUnloadedOnReleaseWorksMoreThanOnce()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.AddAction(KeyAction("whileHeld", "Cross", "Cross", "Release"));

            for (int i = 0; i < 2; i++)
            {
                pad.Hold(3, state => state.Cross = true);
                pad.Hold(3);
            }

            CollectionAssert.AreEqual(new[] { "down 65", "up 65", "down 65", "up 65" },
                output.Kbm.Events);
        }

        [TestMethod]
        public void KeyActionIsReleasedOnProfileSwitchDisconnectAndStop()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.AddAction(KeyAction("hold", "Cross", "Circle"));

            pad.Hold(2, state => state.Cross = true);
            // All three end in this call.
            Mapping.ReleaseSyntheticState(pad.Slot);
            pad.Hold(2, state => state.Cross = true);
            CollectionAssert.AreEqual(new[] { "down 65", "up 65" }, output.Kbm.Events,
                "released once, and not pressed again by the trigger that is still held");

            pad.Hold(1);
            pad.Hold(1, state => state.Cross = true);
            Assert.AreEqual("down 65", output.Kbm.Events.Last());
        }

        [DataTestMethod]
        [DataRow("Press\nCircle")]
        [DataRow("")]
        public void KeyActionUsesTheKeyCodeOfTheOutputDriver(string unload)
        {
            using var output = new RecordingOutput(new TranslatingMapping());
            using var pad = new MappedPad(5);
            pad.AddAction(new SpecialAction("key", "Cross", "Key", "65", 0, unload));

            pad.Hold(2, state => state.Cross = true);
            pad.Hold(1);
            pad.Hold(1, state => state.Circle = true);
            uint native = 65 | TranslatingMapping.HighBit;
            CollectionAssert.AreEqual(new[] { $"down {native}", $"up {native}" },
                output.Kbm.Events);
        }

        private sealed class TranslatingMapping : SendInputMapping
        {
            // FakerInput media keys sit this high.
            public const uint HighBit = 1u << 31;
            public override uint GetRealEventKey(uint winVkKey) => winVkKey | HighBit;
        }

        [TestMethod]
        public void KeyActionLeavesOtherActionsWithAnUnloadTriggerAlone()
        {
            using var output = new RecordingOutput();
            using var pad = new MappedPad(5);
            pad.AddAction(KeyAction("first", "Cross", "Circle"));
            pad.AddAction(new SpecialAction("second", "Square", "Key", "66", 0, "Press\nTriangle"));
            Mapping.untriggerindex[pad.Slot] = 7;

            pad.Hold(2, state => state.Cross = true);
            pad.Hold(2, state => state.Square = true);
            CollectionAssert.AreEqual(new[] { "down 65", "down 66" }, output.Kbm.Events);
            Assert.AreEqual(7, Mapping.untriggerindex[pad.Slot],
                "a profile that is still waiting for its own unload trigger");
        }

        [TestMethod]
        public void ProfileActionNamingAMissingProfileChangesNothing()
        {
            using var output = new RecordingOutput();
            using var files = new ProfileFolder();
            using var pad = new MappedPad(5) { Service = files.Service(5) };
            pad.BindKey(DS4Controls.Square, KeyA, DS4KeyType.None);
            SpecialAction action = new SpecialAction("load", "Cross", "Profile", "Gone");
            action.uTrigger.Add(DS4Controls.Circle);
            action.ucontrols = "Circle";
            pad.AddAction(action);

            for (int i = 0; i < 3; i++)
            {
                pad.Hold(3, state => state.Cross = true);
                pad.Hold(3);
            }

            Thread.Sleep(200);
            Assert.AreEqual(1, files.Log.Count, string.Join("\n", files.Log));
            StringAssert.Contains(files.Log.Single(), "\"Gone\", which no longer exists");
            Assert.IsNull(Mapping.untriggeraction[pad.Slot]);
            Assert.IsFalse(Global.useTempProfile[pad.Slot]);

            pad.Hold(1, state => state.Square = true);
            CollectionAssert.AreEqual(new[] { "down 65" }, output.Kbm.Events,
                "the bindings of the current profile are still there");
        }

        [TestMethod]
        public void ProfileActionAnnouncesAProfileThatLoaded()
        {
            using var output = new RecordingOutput();
            using var files = new ProfileFolder();
            using var pad = new MappedPad(5) { Service = files.Service(5) };
            Assert.IsTrue(Global.SaveProfile(pad.Slot, "Good"));
            pad.AddAction(new SpecialAction("good", "Cross", "Profile", "Good"));

            pad.Hold(1, state => state.Cross = true);
            Assert.IsTrue(SpinWait.SpinUntil(() => files.Log.Any(
                line => line.Contains("is using Profile \"Good\"")), 5000),
                string.Join("\n", files.Log));
            Assert.IsTrue(Global.useTempProfile[pad.Slot]);
        }

        [TestMethod]
        public void ProfileActionDoesNotAnnounceAProfileThatCannotBeRead()
        {
            using var output = new RecordingOutput();
            using var files = new ProfileFolder();
            using var pad = new MappedPad(5) { Service = files.Service(5) };
            File.WriteAllText(files.PathOf("Broken"), "this is not a profile");
            pad.AddAction(new SpecialAction("broken", "Cross", "Profile", "Broken"));

            pad.Hold(1, state => state.Cross = true);
            Assert.IsTrue(SpinWait.SpinUntil(() => files.Log.Count > 0, 5000));
            Thread.Sleep(200);
            Assert.IsFalse(files.Log.Any(line => line.Contains("is using Profile")),
                string.Join("\n", files.Log));
            Assert.IsFalse(Global.useTempProfile[pad.Slot]);
        }

        [TestMethod]
        public void UnloadingToAMissingProfileKeepsTheCurrentOne()
        {
            using var output = new RecordingOutput();
            using var files = new ProfileFolder();
            using var pad = new MappedPad(5) { Service = files.Service(5) };
            pad.BindKey(DS4Controls.Square, KeyA, DS4KeyType.None);
            SpecialAction action = new SpecialAction("load", "Cross", "Profile", "Current");
            action.uTrigger.Add(DS4Controls.Circle);
            action.ucontrols = "Circle";
            action.prevProfileName = string.Empty;
            pad.AddAction(action);
            Global.ProfilePath[pad.Slot] = "Deleted";
            Global.useTempProfile[pad.Slot] = true;
            Mapping.untriggeraction[pad.Slot] = action;
            Mapping.untriggerindex[pad.Slot] =
                Global.store.profileActionIndexDict[pad.Slot][action.name];

            pad.Hold(1, state => state.Circle = true);
            Assert.IsTrue(SpinWait.SpinUntil(() => files.Log.Count > 0, 5000));
            Thread.Sleep(200);
            StringAssert.Contains(files.Log.Single(), "\"Deleted\" no longer exists");
            Assert.IsTrue(Global.useTempProfile[pad.Slot]);

            pad.Hold(1, state => state.Square = true);
            CollectionAssert.AreEqual(new[] { "down 65" }, output.Kbm.Events);
        }

        /// <summary>
        /// A temporary settings folder, the log lines written meanwhile, and a
        /// service object without any driver or device behind it.
        /// </summary>
        private sealed class ProfileFolder : IDisposable
        {
            private readonly string savedAppData = Global.appdatapath;
            private readonly string root = Path.Combine(Path.GetTempPath(),
                "thrum-mappingfix-" + Guid.NewGuid().ToString("N"));
            private readonly List<string> log = new List<string>();
            private string savedProfile;
            private int slot;

            public IReadOnlyList<string> Log
            {
                get { lock (log) { return log.ToArray(); } }
            }

            public ProfileFolder()
            {
                Directory.CreateDirectory(Path.Combine(root, "Profiles"));
                Global.appdatapath = root;
                AppLogger.GuiLog += OnLog;
            }

            private void OnLog(object sender, DebugEventArgs e)
            {
                lock (log)
                {
                    log.Add(e.Data);
                }
            }

            public string PathOf(string profile) =>
                Path.Combine(root, "Profiles", profile + ".xml");

            public ControlService Service(int padSlot)
            {
                slot = padSlot;
                savedProfile = Global.ProfilePath[slot];

                var device = (DS4Device)RuntimeHelpers.GetUninitializedObject(typeof(DS4Device));
                GC.SuppressFinalize(device);
                typeof(DS4Device).GetField("readWaitEv",
                    BindingFlags.NonPublic | BindingFlags.Instance)
                    .SetValue(device, new ManualResetEventSlim(true));

                var service = (ControlService)RuntimeHelpers.GetUninitializedObject(
                    typeof(ControlService));
                GC.SuppressFinalize(service);
                service.DS4Controllers = new DS4Device[Global.MAX_DS4_CONTROLLER_COUNT];
                service.DS4Controllers[slot] = device;
                service.touchPad = new Mouse[Global.MAX_DS4_CONTROLLER_COUNT];
                service.outputDevices = new OutputDevice[Global.MAX_DS4_CONTROLLER_COUNT];
                service.touchreleased = new bool[Global.MAX_DS4_CONTROLLER_COUNT];
                return service;
            }

            public void Dispose()
            {
                AppLogger.GuiLog -= OnLog;
                Global.appdatapath = savedAppData;
                Global.ProfilePath[slot] = savedProfile;
                Global.useTempProfile[slot] = false;
                Global.tempprofilename[slot] = string.Empty;
                Global.store.ResetProfile(slot);
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }
    }

    /// <summary>
    /// One controller slot with an empty profile, driven through the same calls
    /// the input thread makes for each report.
    /// </summary>
    internal sealed class MappedPad : IDisposable
    {
        private readonly Mouse mouse;
        private readonly List<SpecialAction> actions = new List<SpecialAction>();

        public int Slot { get; }
        public DS4State Mapped { get; private set; } = new DS4State();
        public ControlService Service { get; set; }

        public MappedPad(int slot)
        {
            Slot = slot;
            Clear();
            mouse = Beta3EngineFixTests.NewMouse(slot);
        }

        public void BindKey(DS4Controls control, ushort key, DS4KeyType keyType)
        {
            DS4ControlSettings setting = Global.GetDS4CSetting(Slot, control);
            setting.actionType = DS4ControlSettings.ActionType.Key;
            setting.action.actionKey = key;
            setting.action.actionAlias = Global.outputKBMMapping.GetRealEventKey(key);
            setting.keyType = keyType;
        }

        public void BindButton(DS4Controls control, X360Controls button, DS4KeyType keyType)
        {
            DS4ControlSettings setting = Global.GetDS4CSetting(Slot, control);
            setting.actionType = DS4ControlSettings.ActionType.Button;
            setting.action.actionBtn = button;
            setting.keyType = keyType;
        }

        public void BindMacro(DS4Controls control, params int[] steps)
        {
            DS4ControlSettings setting = Global.GetDS4CSetting(Slot, control);
            setting.actionType = DS4ControlSettings.ActionType.Macro;
            setting.action.actionMacro = steps;
        }

        public void AddAction(SpecialAction action)
        {
            actions.Add(action);
            Global.GetActions().Add(action);
            BackingStore store = Global.store;
            store.profileActions[Slot].Add(action.name);
            store.profileActionDict[Slot][action.name] = action;
            store.profileActionIndexDict[Slot][action.name] = Global.GetActions().Count - 1;
            store.profileActionCount[Slot] = store.profileActions[Slot].Count;
            while (Mapping.actionDone.Count < Global.GetActions().Count)
            {
                Mapping.actionDone.Add(new Mapping.ActionState());
            }
        }

        /// <summary>
        /// Sends <paramref name="reports"/> reports with the given buttons held.
        /// </summary>
        public void Hold(int reports, Action<DS4State> press = null)
        {
            for (int i = 0; i < reports; i++)
            {
                var state = new DS4State();
                press?.Invoke(state);
                Mapped = new DS4State();
                Mapping.MapCustom(Slot, state, Mapped, new DS4StateExposed(state), mouse, Service);
                Mapping.Commit(Slot);
            }
        }

        private void Clear()
        {
            Mapping.ReleaseSyntheticState(Slot);
            Mapping.deviceState[Slot] = new Mapping.SyntheticState();
            Mapping.untriggeraction[Slot] = null;
            Mapping.untriggerindex[Slot] = -1;
            foreach (DS4ControlSettings setting in Global.getDS4CSettings(Slot))
            {
                setting.Reset();
            }

            BackingStore store = Global.store;
            store.profileActions[Slot].Clear();
            store.profileActionDict[Slot].Clear();
            store.profileActionIndexDict[Slot].Clear();
            store.profileActionCount[Slot] = 0;
        }

        public void Dispose()
        {
            // A report with nothing pressed, so no "still held" flag is left over.
            Hold(1);
            Clear();
            foreach (SpecialAction action in actions)
            {
                Global.GetActions().Remove(action);
            }

            Mapping.actionDone.Clear();
        }
    }
}
