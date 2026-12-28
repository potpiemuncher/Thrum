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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Interop;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF;
using DS4WinWPF.DS4Control;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WindowsTests;

[TestClass]
[DoNotParallelize]
public class TrayAndWindowTests
{
    private static DS4Device Pad(bool synced)
    {
        var pad = (DS4Device)RuntimeHelpers.GetUninitializedObject(typeof(DualSenseDevice));
        GC.SuppressFinalize(pad);
        typeof(DS4Device).GetField("synced", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(pad, synced);
        return pad;
    }

    [TestMethod]
    public void TheTrayMenuUsesTheSlotOfEachController() => UiSource.RunOnStaThread(() =>
    {
        // Slot 1 is empty, and the controller in slot 4 was connected first.
        var service = (ControlService)RuntimeHelpers.GetUninitializedObject(typeof(ControlService));
        GC.SuppressFinalize(service);
        service.slotManager = new ControllerSlotManager();
        DS4Device fourth = Pad(synced: true);
        DS4Device second = Pad(synced: true);
        service.slotManager.AddController(fourth, 3);
        service.slotManager.AddController(second, 1);
        var profiles = new ProfileList();
        profiles.ProfileListCol.Add(new ProfileEntity { Name = "Racing" });
        profiles.ProfileListCol.Add(new ProfileEntity { Name = "My_Shooter" });
        string[] savedPaths = Global.ProfilePath.ToArray();
        try
        {
            Global.ProfilePath[0] = Global.ProfilePath[3] = "My_Shooter";
            Global.ProfilePath[1] = "Racing";

            var tray = new TrayIconViewModel(service, profiles);

            MenuItem[] items = tray.ContextMenu.Items.OfType<MenuItem>().ToArray();
            CollectionAssert.AreEqual(new[] { "Controller 2", "Controller 4" },
                items.Take(2).Select(item => (string)item.Header).ToArray());
            MenuItem[] ofSecond = items[0].Items.OfType<MenuItem>().ToArray();
            MenuItem[] ofFourth = items[1].Items.OfType<MenuItem>().ToArray();
            CollectionAssert.AreEqual(new[] { true, false }, ofSecond.Select(item => item.IsChecked).ToArray());
            CollectionAssert.AreEqual(new[] { false, true }, ofFourth.Select(item => item.IsChecked).ToArray());
            CollectionAssert.AreEqual(new[] { "Disconnect Controller 2", "Disconnect Controller 4" },
                items[2].Items.OfType<MenuItem>().Select(item => (string)item.Header).ToArray());

            ControllerHolder chosen = null;
            string profile = null;
            tray.ProfileSelected += (_, holder, name) => (chosen, profile) = (holder, name);
            ofFourth[1].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));

            Assert.AreSame(fourth, chosen.Device);
            Assert.AreEqual(3, chosen.Index);
            Assert.AreEqual("My_Shooter", profile);
        }
        finally
        {
            savedPaths.CopyTo(Global.ProfilePath, 0);
        }
    });

    [TestMethod]
    public void AFailedPlacementReadIsReportedInsteadOfAnEmptyWindow() => UiSource.RunOnStaThread(() =>
    {
        // Saving the empty rectangle opened the next session with no size.
        Assert.IsFalse(WindowPlacementHelper.TryGetPlacement(new IntPtr(0x7FFFFFF0), out _));

        using var window = new HwndSource(new HwndSourceParameters("placement", 320, 240)
        {
            WindowStyle = 0,
        });
        Assert.IsTrue(WindowPlacementHelper.TryGetPlacement(window.Handle, out var place));
        Assert.AreEqual(320, place.Right - place.Left);
        Assert.AreEqual(240, place.Bottom - place.Top);
    });

    [TestMethod]
    public void OnlyTheFirstCopyThatStartsKeepsRunning()
    {
        string name = "thrum-test-" + Guid.NewGuid().ToString("N");
        Assert.IsTrue(SingleInstance.TryClaim(name, out EventWaitHandle first));
        using (first)
        {
            Assert.IsFalse(first.WaitOne(0));

            Assert.IsFalse(SingleInstance.TryClaim(name, out EventWaitHandle second));

            Assert.IsNull(second);
            Assert.IsTrue(first.WaitOne(0), "The first copy is asked to come forward.");
        }

        Assert.IsTrue(SingleInstance.TryClaim(name, out EventWaitHandle later));
        later.Dispose();
    }

    [TestMethod]
    public void TheSettingsNoticeDoesNotKeepTheControllersOff()
    {
        string app = File.ReadAllText(UiSource.PathOf("Thrum", "App.xaml.cs"));
        int start = app.IndexOf("window.LateChecks(parser);", StringComparison.Ordinal);
        int notice = app.IndexOf("SettingsFileRecovery.TakePendingNotice()", StringComparison.Ordinal);
        Assert.IsTrue(start > 0 && notice > start,
            "LateChecks starts the controller service; the notice waits for an answer.");
    }

    [TestMethod]
    public void EveryTrayNotificationToleratesAMissingIcon()
    {
        string window = File.ReadAllText(UiSource.PathOf("Thrum", "DS4Forms", "MainWindow.xaml.cs"));
        Assert.AreEqual(1, window.Split("notifyIcon.ShowNotification(").Length - 1);
    }
}
