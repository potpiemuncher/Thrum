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
using DS4Windows;
using DS4WinWPF.DS4Control.DTOXml;
using DS4WinWPF.DS4Forms;

namespace DS4WindowsTests;

/// <summary>
/// Leaving the profile editor, by any route, must neither lose changes without
/// asking nor leave discarded ones running on the controller.
/// </summary>
[TestClass]
[DoNotParallelize]
public class UnsavedChangesTests
{
    private static T Unexpected<T>() =>
        throw new AssertFailedException("This must not be asked or run.");

    [TestMethod]
    public void LeavingWithoutChangesAsksNothing()
    {
        bool discarded = false;

        Assert.IsTrue(UnsavedChangesFlow.LeaveEditor(false,
            Unexpected<UnsavedChangesChoice>, Unexpected<bool>,
            () => discarded = true));
        Assert.IsTrue(discarded, "The editor still has to close.");
    }

    [DataTestMethod]
    [DataRow(UnsavedChangesChoice.Cancel, true, false, 0, 0)]
    [DataRow(UnsavedChangesChoice.Discard, true, true, 0, 1)]
    [DataRow(UnsavedChangesChoice.Save, true, true, 1, 0)]
    // A failed save must never fall through to closing.
    [DataRow(UnsavedChangesChoice.Save, false, false, 1, 0)]
    public void LeavingWithChangesDoesWhatWasChosen(UnsavedChangesChoice choice,
        bool saveWorks, bool closed, int saves, int discards)
    {
        int saveCount = 0, discardCount = 0;

        Assert.AreEqual(closed, UnsavedChangesFlow.LeaveEditor(true, () => choice,
            () => { saveCount++; return saveWorks; }, () => discardCount++));
        Assert.AreEqual(saves, saveCount);
        Assert.AreEqual(discards, discardCount);
    }

    [TestMethod]
    public void WindowsSignOutIsNeverHeldUp()
    {
        Assert.AreEqual(WindowCloseOutcome.Close, UnsavedChangesFlow.CloseWindow(
            windowsSigningOut: true, Unexpected<bool>, exitRequested: false,
            closeMinimizes: true, Unexpected<bool>));
    }

    [TestMethod]
    public void StayingInTheEditorStopsTheWindowFromClosing()
    {
        foreach (bool exitRequested in new[] { false, true })
        {
            Assert.AreEqual(WindowCloseOutcome.StayOpen, UnsavedChangesFlow.CloseWindow(
                false, () => false, exitRequested, closeMinimizes: true, Unexpected<bool>));
        }
    }

    [TestMethod]
    public void ExitCarriesOnOnceTheEditorHasClosed()
    {
        Assert.AreEqual(WindowCloseOutcome.Close, UnsavedChangesFlow.CloseWindow(
            false, () => true, exitRequested: true, closeMinimizes: true, Unexpected<bool>));
        Assert.AreEqual(WindowCloseOutcome.Minimize, UnsavedChangesFlow.CloseWindow(
            false, () => true, exitRequested: false, closeMinimizes: true, Unexpected<bool>));
        Assert.AreEqual(WindowCloseOutcome.Close, UnsavedChangesFlow.CloseWindow(
            false, () => true, exitRequested: false, closeMinimizes: false, () => true));
        Assert.AreEqual(WindowCloseOutcome.StayOpen, UnsavedChangesFlow.CloseWindow(
            false, () => true, exitRequested: false, closeMinimizes: false, () => false));
    }

    [TestMethod]
    public void OnlyRealDifferencesCountAsChanges()
    {
        const int slot = Global.TEST_PROFILE_INDEX;
        var store = new BackingStore();
        string Capture(OutContType output = OutContType.ViiperX360, int pollRate = 0) =>
            ProfileChangeTracker.Capture(store, slot, output, pollRate);

        var tracker = new ProfileChangeTracker();
        Assert.IsFalse(tracker.HasChanged(Capture()),
            "Nothing has been loaded yet, so nothing can be lost.");

        store.lsModInfo[slot].deadZone = 12;
        string saved = Capture();
        tracker.MarkSaved(saved);
        Assert.IsFalse(tracker.HasChanged(Capture()));

        store.lsModInfo[slot].deadZone = 13;
        Assert.IsTrue(tracker.HasChanged(Capture()));
        store.lsModInfo[slot].deadZone = 12;
        Assert.IsFalse(tracker.HasChanged(Capture()), "Undone by hand.");

        // These two reach the profile only when it is saved.
        Assert.IsTrue(tracker.HasChanged(Capture(output: OutContType.ViiperDS4)));
        Assert.IsTrue(tracker.HasChanged(Capture(pollRate: 3)));

        // After Apply the slot is loaded back from the file. That must not look
        // like a new change.
        using var reader = new StringReader(saved.Split('|', 3)[2]);
        var fromFile = (ProfileDTO)ProfileDTO.SharedSerializer.Deserialize(reader);
        fromFile.DeviceIndex = slot;
        var reloaded = new BackingStore();
        fromFile.MapTo(reloaded);
        Assert.IsFalse(tracker.HasChanged(ProfileChangeTracker.Capture(reloaded, slot,
            OutContType.ViiperX360, 0)));
    }

    [TestMethod]
    public void AFailingQuickSaveIsReportedOncePerController()
    {
        var failures = new QuickSaveFailures();

        Assert.IsTrue(failures.Record(0, wasSaved: false));
        Assert.IsFalse(failures.Record(0, wasSaved: false));
        Assert.IsTrue(failures.Record(1, wasSaved: false));
        Assert.IsFalse(failures.Record(0, wasSaved: true));
        Assert.IsTrue(failures.Record(0, wasSaved: false), "A new problem is news again.");
        failures.Forget(0);
        Assert.IsTrue(failures.Record(0, wasSaved: false));
    }

    [TestMethod]
    public void ClosingTheQuestionKeepsTheEditorOpen() => UiSource.RunOnStaThread(() =>
    {
        var dialog = new UnsavedChangesDialog("Racing");

        Assert.AreEqual(UnsavedChangesChoice.Cancel, dialog.Choice);
        Assert.IsTrue(dialog.CancelButton.IsCancel);
        Assert.IsTrue(dialog.SaveButton.IsDefault);
        StringAssert.Contains(dialog.QuestionText.Text, "\"Racing\"");
    });
}
