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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WindowsTests;

/// <summary>
/// The editor writes every change straight into the controller's live slot, so
/// nothing else may load a profile there until it closes. An Auto Profiles rule
/// used to: the unsaved edits were lost, and Save could write the rule's
/// settings into the profile being edited.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProfileEditSessionTests
{
    private const int Slot = 1;
    private string savedPath;
    private string savedTempName;
    private bool savedUseTemp;

    [TestInitialize]
    public void SetUp()
    {
        savedPath = Global.ProfilePath[Slot];
        savedTempName = Global.tempprofilename[Slot];
        savedUseTemp = Global.useTempProfile[Slot];
        Global.ProfilePath[Slot] = "Edited";
        Global.tempprofilename[Slot] = string.Empty;
        Global.useTempProfile[Slot] = false;
    }

    [TestCleanup]
    public void TearDown()
    {
        ProfileEditSession.End();
        Global.ProfilePath[Slot] = savedPath;
        Global.tempprofilename[Slot] = savedTempName;
        Global.useTempProfile[Slot] = savedUseTemp;
    }

    [TestMethod]
    public void AutoProfilesSkipOnlyTheEditedSlotAndCatchUpWhenItCloses()
    {
        Assert.IsTrue(AutoProfileChecker.RuleNeedsLoad(Slot, "Game", force: false));

        ProfileEditSession.Begin(Slot);
        Assert.IsFalse(AutoProfileChecker.RuleNeedsLoad(Slot, "Game", force: false));
        Assert.IsFalse(AutoProfileChecker.RuleNeedsLoad(Slot, "Game", force: true));
        Assert.IsTrue(AutoProfileChecker.RuleNeedsLoad(Slot + 1, "Game", force: true),
            "Other controllers keep following their rules.");

        ProfileEditSession.End();
        Assert.IsTrue(AutoProfileChecker.RuleNeedsLoad(Slot, "Game", force: false),
            "The rule must apply by itself once the editor closes.");
    }

    [TestMethod]
    public void EditingFromTheProfilesPageHoldsNoController()
    {
        ProfileEditSession.Begin(Global.TEST_PROFILE_INDEX);

        Assert.IsFalse(ProfileEditSession.IsEditingController);
        for (int slot = 0; slot <= Global.TEST_PROFILE_INDEX; slot++)
        {
            Assert.IsFalse(ProfileEditSession.Holds(slot));
        }
    }

    [TestMethod]
    public void TraySwipeAndCommandLineCannotReplaceTheEditedProfile()
    {
        var profiles = new ProfileList();
        profiles.ProfileListCol.Add(new ProfileEntity { Name = "Edited" });
        profiles.ProfileListCol.Add(new ProfileEntity { Name = "Other" });
        var loads = new List<string>();
        var controller = new CompositeDeviceModel(new DualSenseDevice(
            (HidDevice)RuntimeHelpers.GetUninitializedObject(typeof(HidDevice)),
            "Edit session test"), Slot, "Edited", profiles);
        controller.ProfileLoader = () =>
        {
            loads.Add(Global.ProfilePath[Slot]);
            return true;
        };

        ProfileEditSession.Begin(Slot);
        Assert.IsFalse(controller.SwitchProfile("Other"));
        Assert.AreEqual("Edited", Global.ProfilePath[Slot]);
        Assert.AreEqual(0, loads.Count);

        // A profile created in the editor still has to be assigned.
        Assert.IsTrue(controller.SwitchProfile("Other", fromEditor: true));
        CollectionAssert.AreEqual(new[] { "Other" }, loads);
    }

    [TestMethod]
    public void TheEditorWaitsForALoadThatHadAlreadyStarted()
    {
        using var loadStarted = new ManualResetEventSlim();
        using var finishLoad = new ManualResetEventSlim();
        bool loadFinished = false;
        Task running = Task.Run(() => ProfileEditSession.RunUnlessEditing(Slot, () =>
        {
            loadStarted.Set();
            finishLoad.Wait();
            loadFinished = true;
        }));
        Assert.IsTrue(loadStarted.Wait(TimeSpan.FromSeconds(10)));

        // Begin runs on the UI thread and must not wait for it.
        ProfileEditSession.Begin(Slot);
        Assert.IsFalse(loadFinished);

        Task editor = Task.Run(() =>
        {
            ProfileEditSession.WaitForRunningLoad(Slot);
            Assert.IsTrue(loadFinished, "The editor would load before the rule did.");
        });
        Assert.IsFalse(editor.Wait(100));
        finishLoad.Set();
        Assert.IsTrue(editor.Wait(TimeSpan.FromSeconds(10)));
        Assert.IsTrue(running.Wait(TimeSpan.FromSeconds(10)));

        bool ran = false;
        Assert.IsFalse(ProfileEditSession.RunUnlessEditing(Slot, () => ran = true));
        Assert.IsFalse(ran);
    }
}
