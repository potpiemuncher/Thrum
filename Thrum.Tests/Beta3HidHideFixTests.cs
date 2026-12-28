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
using DS4Windows;
using DS4WinWPF.DS4Control;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DS4WindowsTests
{
    /// <summary>
    /// HidHide's lists belong to the whole system. These tests pin that Thrum
    /// never writes back something it could not read and never undoes what the
    /// user set up. They use a stand-in, never the driver.
    /// </summary>
    [TestClass]
    public class Beta3HidHideFixTests
    {
        private const string Pad = @"HID\VID_054C&PID_0CE6\1";
        private const string OtherPad = @"HID\VID_054C&PID_09CC\2";

        private string root;
        private string savedAppData;
        private bool savedInstalled;
        private FakeState state;
        private ControlService service;
        private List<string> log;

        [TestInitialize]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "thrum-hidhide-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            savedAppData = Global.appdatapath;
            savedInstalled = Global.hidHideInstalled;
            Global.appdatapath = root;
            Global.hidHideInstalled = true;
            state = new FakeState();
            log = new List<string>();
            service = NewSession();
        }

        [TestCleanup]
        public void TearDown()
        {
            Global.appdatapath = savedAppData;
            Global.hidHideInstalled = savedInstalled;
            Directory.Delete(root, recursive: true);
        }

        /// <summary>The HidHide part of a service that has just started.</summary>
        private ControlService NewSession()
        {
            var fresh = (ControlService)RuntimeHelpers.GetUninitializedObject(typeof(ControlService));
            GC.SuppressFinalize(fresh);
            Set(fresh, "hidHideSessionLock", new object());
            foreach (string name in new[]
            {
                "hidHideSessionManagedInstanceIds", "hidHidePersistentManagedInstanceIds",
                "hidHideForeignEntriesReported", "hidDeviceHidingAffectedDevs",
                "hidDeviceHidingExemptedDevs",
            })
            {
                Set(fresh, name, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }

            fresh.openHidHide = _ => new FakeHidHide(state, root);
            fresh.Debug += (sender, e) => log.Add(e.Data);
            return fresh;
        }

        private static void Set(object target, string field, object value) =>
            target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(target, value);

        private bool Hide(string instanceId)
        {
            var device = (DS4Device)RuntimeHelpers.GetUninitializedObject(typeof(DS4Device));
            GC.SuppressFinalize(device);
            return service.EnsureHidHideSession(instanceId, device);
        }

        [TestMethod]
        public void HidingIsUndoneAtStop()
        {
            state.Hidden.Add(OtherPad);

            Assert.IsTrue(Hide(Pad));
            Assert.IsTrue(state.Active);
            CollectionAssert.AreEquivalent(new[] { OtherPad, Pad }, state.Hidden);

            service.ReleaseHidHideManagedDevices();
            Assert.IsFalse(state.Active);
            CollectionAssert.AreEqual(new[] { OtherPad }, state.Hidden);
        }

        [TestMethod]
        public void AStateThatCouldNotBeReadIsNeverChanged()
        {
            state.Active = true;
            state.ActiveReadable = false;

            Assert.IsFalse(Hide(Pad));
            service.ReleaseHidHideManagedDevices();
            Assert.IsTrue(state.Active, "the user had hiding switched on");
            Assert.AreEqual(0, state.Hidden.Count);
        }

        [TestMethod]
        public void AControllerTheUserHidStaysHiddenAfterStop()
        {
            state.Active = true;
            state.Hidden.Add(Pad);

            Assert.IsTrue(Hide(Pad));
            Assert.IsTrue(Hide(Pad));
            service.ReleaseHidHideManagedDevices();

            CollectionAssert.AreEqual(new[] { Pad }, state.Hidden);
            Assert.AreEqual(1, log.Count(line => line.Contains("was already hidden in HidHide")));
        }

        [TestMethod]
        public void AnEntryLeftByACrashIsReleasedByTheNextSession()
        {
            Assert.IsTrue(Hide(Pad));
            service = NewSession();
            Assert.IsTrue(Hide(Pad));
            service.ReleaseHidHideManagedDevices();

            Assert.AreEqual(0, state.Hidden.Count);
            Assert.IsFalse(state.Active);
        }

        [TestMethod]
        public void AnAllowedListThatCouldNotBeReadIsNotOverwritten()
        {
            state.Allowed.Add(@"\Device\HarddiskVolume3\Steam\steam.exe");
            state.AllowedReadable = false;

            service.CheckHidHidePresence(Path.Combine(root, "game.exe"), "game.exe", true);

            CollectionAssert.AreEqual(new[] { @"\Device\HarddiskVolume3\Steam\steam.exe" },
                state.Allowed);
            Assert.IsTrue(log.Any(line => line.Contains("could not be read")));
        }

        [TestMethod]
        public void AProgramIsAddedToTheAllowedListNextToTheOthers()
        {
            state.Allowed.Add(@"\Device\HarddiskVolume3\Steam\steam.exe");

            service.CheckHidHidePresence(Path.Combine(root, "game.exe"), "game.exe", true);

            Assert.AreEqual(2, state.Allowed.Count);
            StringAssert.EndsWith(state.Allowed[1], @"\game.exe");
        }

        [TestMethod]
        public void AFailedStateReadIsNotReportedAsOff()
        {
            // A plain file refuses HidHide's requests, as a failing driver would.
            using var hidHide = new RefusingHidHide(root);
            Assert.IsTrue(hidHide.IsOpen());
            Assert.IsFalse(hidHide.TryGetActiveState(out bool active));
            Assert.IsFalse(active);
        }

        private sealed class FakeState
        {
            public bool Active;
            public bool ActiveReadable = true;
            public List<string> Hidden = new List<string>();
            public List<string> Allowed = new List<string>();
            public bool AllowedReadable = true;
        }

        private class RefusingHidHide : HidHideAPIDevice
        {
            public RefusingHidHide(string folder)
                : base(File.OpenHandle(Path.Combine(folder, Guid.NewGuid().ToString("N")),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    FileOptions.DeleteOnClose))
            {
            }
        }

        private sealed class FakeHidHide : RefusingHidHide
        {
            private readonly FakeState state;

            public FakeHidHide(FakeState state, string folder) : base(folder)
            {
                this.state = state;
            }

            internal override bool TryGetActiveState(out bool active)
            {
                active = state.ActiveReadable && state.Active;
                return state.ActiveReadable;
            }

            public override bool SetActiveState(bool active)
            {
                state.Active = active;
                return true;
            }

            internal override bool TryGetBlacklist(out List<string> instances)
            {
                instances = state.Hidden.ToList();
                return true;
            }

            public override bool SetBlacklist(List<string> instances)
            {
                state.Hidden = instances.ToList();
                return true;
            }

            // As released HidHide versions do.
            public override bool AddSessionBlacklist(List<string> instances) => false;
            public override bool ClearSessionBlacklist() => false;
            public override bool GetWhiteListInverseState() => false;

            internal override bool TryGetWhitelist(out List<string> instances, out string failure)
            {
                instances = state.AllowedReadable ? state.Allowed.ToList() : new List<string>();
                failure = state.AllowedReadable ? null : "refused";
                return state.AllowedReadable;
            }

            public override bool SetWhitelist(List<string> instances)
            {
                state.Allowed = instances.ToList();
                return true;
            }
        }
    }
}
