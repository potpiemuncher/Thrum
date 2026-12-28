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
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WindowsTests;

/// <summary>
/// Every way of changing a controller's profile goes through
/// <see cref="CompositeDeviceModel.SwitchProfile"/>. The tray, a touchpad swipe
/// and the command line used to set an index and rely on a ComboBox on the
/// Controllers page for the load, and WPF does not build that box until the page
/// has been opened, so those switches did nothing.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ControllerProfileSwitchTests
{
    private const int Slot = 2;

    private string savedPath;
    private string savedOlderPath;
    private string savedTempName;
    private bool savedUseTemp;
    private bool savedLinked;
    private ProfileList profiles;
    private List<string> loads;

    [TestInitialize]
    public void SetUp()
    {
        savedPath = Global.ProfilePath[Slot];
        savedOlderPath = Global.OlderProfilePath[Slot];
        savedTempName = Global.tempprofilename[Slot];
        savedUseTemp = Global.useTempProfile[Slot];
        savedLinked = Global.linkedProfileCheck[Slot];

        Global.ProfilePath[Slot] = Global.OlderProfilePath[Slot] = "A";
        Global.tempprofilename[Slot] = string.Empty;
        Global.useTempProfile[Slot] = false;
        Global.linkedProfileCheck[Slot] = false;

        profiles = new ProfileList();
        foreach (string name in new[] { "A", "B", "C" })
        {
            profiles.ProfileListCol.Add(new ProfileEntity { Name = name });
        }

        loads = new List<string>();
    }

    [TestCleanup]
    public void TearDown()
    {
        Global.ProfilePath[Slot] = savedPath;
        Global.OlderProfilePath[Slot] = savedOlderPath;
        Global.tempprofilename[Slot] = savedTempName;
        Global.useTempProfile[Slot] = savedUseTemp;
        Global.linkedProfileCheck[Slot] = savedLinked;
    }

    private CompositeDeviceModel CreateController()
    {
        var hidDevice = (HidDevice)RuntimeHelpers.GetUninitializedObject(typeof(HidDevice));
        var controller = new CompositeDeviceModel(
            new DualSenseDevice(hidDevice, "Profile switch test"), Slot, "A", profiles);
        controller.ProfileLoader = () =>
        {
            // As Global.LoadProfile does
            Global.useTempProfile[Slot] = false;
            Global.tempprofilename[Slot] = string.Empty;
            loads.Add(Global.ProfilePath[Slot]);
            return true;
        };
        return controller;
    }

    [TestMethod]
    public void SwitchingLoadsTheProfileOnceWithoutTheControllersPage()
    {
        CompositeDeviceModel controller = CreateController();

        Assert.IsTrue(controller.SwitchProfile("B"));

        CollectionAssert.AreEqual(new[] { "B" }, loads);
        Assert.AreEqual("B", Global.ProfilePath[Slot]);
        Assert.AreEqual("B", controller.SelectedProfile);
        Assert.AreEqual(1, controller.SelectedIndex);
    }

    [TestMethod]
    public void ChoosingTheRunningOrAnUnknownProfileLoadsNothing()
    {
        CompositeDeviceModel controller = CreateController();

        Assert.IsFalse(controller.SwitchProfile("A"));
        Assert.IsFalse(controller.SwitchProfile("Deleted"));
        Assert.IsFalse(controller.SwitchProfile(null));

        Assert.AreEqual(0, loads.Count);
        Assert.AreEqual("A", Global.ProfilePath[Slot]);
    }

    [TestMethod]
    public void ChoosingTheAssignedProfileEndsATemporaryOne()
    {
        CompositeDeviceModel controller = CreateController();
        Global.useTempProfile[Slot] = true;
        Global.tempprofilename[Slot] = "C";

        Assert.IsTrue(controller.SwitchProfile("A"));

        CollectionAssert.AreEqual(new[] { "A" }, loads);
    }

    [TestMethod]
    public void WaitingQuickEditsAreSavedWhileTheirOwnProfileIsStillActive()
    {
        CompositeDeviceModel controller = CreateController();
        var order = new List<string>();
        controller.ProfileSwitching += (_, _) =>
            order.Add("save " + Global.ActiveProfileName(Slot, out _));
        Func<bool> load = controller.ProfileLoader;
        controller.ProfileLoader = () =>
        {
            order.Add("load " + Global.ProfilePath[Slot]);
            return load();
        };
        controller.ProfileSwitched += (_, _) =>
            order.Add("switched to " + controller.SelectedProfile);

        controller.SwitchProfile("B");

        CollectionAssert.AreEqual(
            new[] { "save A", "load B", "switched to B" }, order);
    }

    [TestMethod]
    public void TheControllersPageBoxNeitherRepeatsNorCausesASwitch()
    {
        UiSource.RunOnStaThread(() =>
        {
            CompositeDeviceModel controller = CreateController();
            Global.useTempProfile[Slot] = true;
            Global.tempprofilename[Slot] = "C";

            // The same bindings and handler as selectProfCombo in MainWindow.xaml
            int selectionEvents = 0;
            var box = new ComboBox { DataContext = controller };
            box.SelectionChanged += (_, _) =>
            {
                selectionEvents++;
                controller.SwitchToSelectedIndex();
            };
            box.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("ProfileListCol"));
            box.SetBinding(Selector.SelectedIndexProperty, new Binding("SelectedIndex"));

            Assert.AreEqual(0, box.SelectedIndex);
            Assert.IsTrue(selectionEvents > 0, "Building the box raises its event.");
            Assert.AreEqual(0, loads.Count, "Opening the page is not a profile switch.");
            Assert.IsTrue(Global.useTempProfile[Slot], "Opening the page ended an auto profile.");

            controller.SwitchProfile("B");
            Assert.AreEqual(1, box.SelectedIndex, "The box follows a switch made elsewhere.");
            CollectionAssert.AreEqual(new[] { "B" }, loads);

            box.SelectedIndex = 2;
            CollectionAssert.AreEqual(new[] { "B", "C" }, loads);
            Assert.AreEqual("C", Global.ProfilePath[Slot]);
        });
    }

    [TestMethod]
    public void DeletingTheRunningProfileMovesToOneThatStillExists()
    {
        CompositeDeviceModel controller = CreateController();
        ProfileEntity deleted = profiles.ProfileListCol[0];

        // DeleteFile raises this before the list drops the profile. "A" is first
        // in the list, which is what the handler used to pick.
        RaiseDeleted(deleted);
        profiles.ProfileListCol.Remove(deleted);

        CollectionAssert.AreEqual(new[] { "B" }, loads);
        Assert.AreEqual("B", Global.ProfilePath[Slot]);
    }

    [TestMethod]
    public void TheIndexFollowsWhenAProfileIsAddedAhead()
    {
        CompositeDeviceModel controller = CreateController();

        profiles.ProfileListCol.Insert(0, new ProfileEntity { Name = "0 first" });
        controller.SynchronizeRuntimeProfile();

        Assert.AreEqual(1, controller.SelectedIndex);
        Assert.AreEqual(0, loads.Count);
    }

    [TestMethod]
    public void MainWindowFindsControllersBySlotAndSwitchesThroughOneMethod()
    {
        string[] code = System.IO.File.ReadAllLines(UiSource.PathOf("Thrum",
                "DS4Forms", "MainWindow.xaml.cs"))
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))
            .ToArray();

        Assert.IsFalse(code.Any(line => line.Contains("ControllerCol[")),
            "A slot number is not a position in the controller list.");
        Assert.IsFalse(code.Any(line =>
                line.Contains("item.SelectedIndex = ") ||
                line.Contains("controller.SelectedIndex = ")),
            "Setting the index does not load the profile. Call SwitchProfile.");
    }

    private static void RaiseDeleted(ProfileEntity entity)
    {
        string savedAppData = Global.appdatapath;
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "thrum-switch-" + Guid.NewGuid().ToString("N"));
        string folder = System.IO.Path.Combine(root, "Profiles");
        System.IO.Directory.CreateDirectory(folder);
        try
        {
            Global.appdatapath = root;
            System.IO.File.WriteAllText(
                System.IO.Path.Combine(folder, entity.Name + ".xml"), "<Profile />");
            entity.DeleteFile();
        }
        finally
        {
            Global.appdatapath = savedAppData;
            System.IO.Directory.Delete(root, true);
        }
    }

}
