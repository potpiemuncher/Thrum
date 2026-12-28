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
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using DS4Windows;
using DS4Windows.InputDevices;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;

namespace DS4WindowsTests;

/// <summary>
/// A file that another program holds, or that is damaged, cannot be loaded,
/// deleted or written. The engine then leaves things as they were and says so,
/// and the app must not show or store anything else.
/// </summary>
[TestClass]
[DoNotParallelize]
public class UnreadableFileTests
{
    private const int Slot = 2;
    private const string Serial = "001122334455";

    private readonly List<Action> restore = new List<Action>();
    private readonly List<string> log = new List<string>();
    private string dir;
    private ProfileList profiles;

    [TestInitialize]
    public void UseATempFolder()
    {
        dir = Path.Combine(Path.GetTempPath(), "thrum-unreadable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Profiles"));

        BackingStore store = Global.store;
        string appData = Global.appdatapath;
        string actionsFile = store.m_Actions;
        string linksFile = store.m_linkedProfiles;
        List<SpecialAction> actions = store.actions.ToList();
        Dictionary<string, string> links = store.linkedProfiles.ToDictionary(x => x.Key, x => x.Value);
        List<string> slotActions = Global.ProfileActions[Slot];
        bool useTemp = Global.useTempProfile[Slot];
        bool linked = Global.linkedProfileCheck[Slot];
        string[][] names = { store.profilePath, store.olderProfilePath, Global.tempprofilename,
            store.loadedProfile, store.unreadProfile };
        string[] before = names.Select(list => list[Slot]).ToArray();
        EventHandler<DebugEventArgs> record = (_, e) => log.Add(e.Data);
        AppLogger.GuiLog += record;
        restore.Add(() =>
        {
            AppLogger.GuiLog -= record;
            Global.appdatapath = appData;
            store.m_Actions = actionsFile;
            store.m_linkedProfiles = linksFile;
            store.actions.Clear();
            store.actions.AddRange(actions);
            store.linkedProfiles.Clear();
            foreach (KeyValuePair<string, string> link in links)
            {
                store.linkedProfiles.Add(link.Key, link.Value);
            }

            Global.ProfileActions[Slot] = slotActions;
            Global.CacheExtraProfileInfo(Slot);
            Global.useTempProfile[Slot] = useTemp;
            Global.linkedProfileCheck[Slot] = linked;
            for (int i = 0; i < names.Length; i++)
            {
                names[i][Slot] = before[i];
            }

            SettingsFileRecovery.TakePendingNotice();
            Directory.Delete(dir, true);
        });

        Global.appdatapath = dir;
        store.m_Actions = Path.Combine(dir, "Actions.xml");
        store.m_linkedProfiles = Path.Combine(dir, "LinkedProfiles.xml");
        store.actions.Clear();
        store.linkedProfiles.Clear();
        store.linkedProfiles[Serial] = "A";
        Global.ProfilePath[Slot] = Global.OlderProfilePath[Slot] = store.loadedProfile[Slot] = "A";
        store.unreadProfile[Slot] = null;
        Global.tempprofilename[Slot] = string.Empty;
        Global.useTempProfile[Slot] = false;
        Global.linkedProfileCheck[Slot] = false;

        profiles = new ProfileList();
        foreach (string name in new[] { "A", "B", "C" })
        {
            WriteProfile(name);
            profiles.ProfileListCol.Add(new ProfileEntity { Name = name });
        }
    }

    [TestCleanup]
    public void Restore() => restore.ForEach(action => action());

    private string PathOf(string name) => Path.Combine(dir, "Profiles", name + ".xml");

    private void WriteProfile(string name, string content = "") =>
        File.WriteAllText(PathOf(name), $"<DS4Windows config_version=\"5\">{content}</DS4Windows>");

    private static FileStream Lock(string path) =>
        new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private CompositeDeviceModel CreateController()
    {
        var device = new DualSenseDevice(
            (HidDevice)RuntimeHelpers.GetUninitializedObject(typeof(HidDevice)),
            "Unreadable profile test");
        typeof(DS4Device).GetField("Mac", BindingFlags.Instance | BindingFlags.NonPublic)
            .SetValue(device, Serial);
        return new CompositeDeviceModel(device, Slot, "A", profiles);
    }

    private void AssertStillRunsA(CompositeDeviceModel controller, string reason)
    {
        Assert.AreEqual("A", Global.ProfilePath[Slot], reason);
        Assert.AreEqual("A", Global.OlderProfilePath[Slot], reason);
        Assert.AreEqual("A", Global.store.linkedProfiles[Serial], reason);
        Assert.AreEqual("A", controller.SelectedProfile, reason);
        Assert.AreEqual(0, controller.SelectedIndex, reason);
        string claim = string.Format(DS4WinWPF.Properties.Resources.UsingProfile,
            Slot + 1, "B", controller.Device.Battery);
        CollectionAssert.DoesNotContain(log, claim, reason);
    }

    [TestMethod]
    public void AProfileThatCannotBeReadChangesNothing()
    {
        foreach (bool linked in new[] { false, true })
        {
            Global.linkedProfileCheck[Slot] = linked;
            CompositeDeviceModel controller = CreateController();
            int switched = 0;
            controller.ProfileSwitched += (_, _) => switched++;

            WriteProfile("B", "<unclosed>");
            Assert.IsFalse(controller.SwitchProfile("B"));
            AssertStillRunsA(controller, "damaged");

            using (Lock(PathOf("B")))
            {
                Assert.IsFalse(controller.SwitchProfile("B"));
                AssertStillRunsA(controller, "locked");
            }

            log.Clear();
            File.Delete(PathOf("B"));
            Assert.IsFalse(controller.SwitchProfile("B"));
            AssertStillRunsA(controller, "missing");
            Assert.AreEqual(1, log.Count(line => line.Contains("\"B\"")), "The log says why.");

            Assert.AreEqual(0, switched);
            Assert.IsFalse(File.Exists(Global.store.m_linkedProfiles));
        }
    }

    [TestMethod]
    public void ARefusedProfileLeavesTheAutoProfileActive()
    {
        CompositeDeviceModel controller = CreateController();
        Global.useTempProfile[Slot] = true;
        Global.tempprofilename[Slot] = "C";
        WriteProfile("B", "<unclosed>");

        Assert.IsFalse(controller.SwitchProfile("B"));

        AssertStillRunsA(controller, "auto profile");
        Assert.IsTrue(Global.useTempProfile[Slot]);
        Assert.AreEqual("C", Global.tempprofilename[Slot]);
    }

    [TestMethod]
    public void TheProfileBoxGoesBackToTheRunningProfile()
    {
        UiSource.RunOnStaThread(() =>
        {
            CompositeDeviceModel controller = CreateController();
            WriteProfile("B", "<unclosed>");

            // The same bindings and handler as selectProfCombo in MainWindow.xaml
            var box = new ComboBox { DataContext = controller };
            box.SelectionChanged += (_, _) => controller.SwitchToSelectedIndex();
            box.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("ProfileListCol"));
            box.SetBinding(Selector.SelectedIndexProperty, new Binding("SelectedIndex"));

            box.SelectedIndex = 1;
            Assert.AreEqual(0, box.SelectedIndex);

            ProfileEditSession.Begin(Slot);
            try
            {
                box.SelectedIndex = 2;
                Assert.AreEqual(0, box.SelectedIndex, "The profile is open in the editor.");
            }
            finally
            {
                ProfileEditSession.End();
            }
        });
    }

    [TestMethod]
    public void DeletingTheRunningProfileSkipsOneThatCannotBeRead()
    {
        CompositeDeviceModel controller = CreateController();
        var tried = new List<string>();
        controller.ProfileLoader = () =>
        {
            tried.Add(Global.ProfilePath[Slot]);
            return Global.ProfilePath[Slot] != "B";
        };

        // Also shows that a refused switch keeps listening to the running profile.
        Assert.IsFalse(controller.SwitchProfile("B"));
        Assert.IsTrue(profiles.DeleteProfile(profiles.ProfileListCol[0]));

        CollectionAssert.AreEqual(new[] { "B", "B", "C" }, tried);
        Assert.AreEqual("C", Global.ProfilePath[Slot]);
        Assert.AreEqual("C", controller.SelectedProfile);
    }

    [TestMethod]
    public void AProfileWhoseFileIsInUseStaysOnTheList()
    {
        ProfileEntity profile = profiles.ProfileListCol[1];

        using (Lock(PathOf("B")))
        {
            Assert.IsFalse(profiles.DeleteProfile(profile));
            CollectionAssert.Contains(profiles.ProfileListCol, profile);
        }

        Assert.IsTrue(profiles.DeleteProfile(profile));
        CollectionAssert.DoesNotContain(profiles.ProfileListCol, profile);
        Assert.IsFalse(File.Exists(PathOf("B")));
    }

    [TestMethod]
    public void OnlyAnotherProfilesNameIsTaken()
    {
        var rename = new RenameProfileViewModel { CurrentName = "A", ProfileName = "a" };
        Assert.IsFalse(rename.ProfileFileExists(), "Only the case changes.");

        rename.ProfileName = "b";
        Assert.IsTrue(rename.ProfileFileExists());

        rename.ProfileName = "New";
        Assert.IsFalse(rename.ProfileFileExists());
    }

    private static SpecialAction[] ThreeActions()
    {
        foreach (string name in new[] { "First", "Second", "Third" })
        {
            Global.store.actions.Add(new SpecialAction(name, "Cross", "Macro", "65/65"));
        }

        return Global.store.actions.ToArray();
    }

    private bool Save(string name, bool edit, string oldName, out List<string> failed) =>
        SpecialActionReferences.SaveEdited(
            () => Global.SaveAction(name, "Circle", 1, "66/66", edit),
            Path.Combine(dir, "Profiles"), oldName, name, out failed);

    [TestMethod]
    public void ASpecialActionThatCannotBeSavedChangesNothing()
    {
        SpecialAction[] before = ThreeActions();
        WriteProfile("A", "<ProfileActions>Second</ProfileActions>");
        string profile = File.ReadAllText(PathOf("A"));

        using (Lock(Global.store.m_Actions))
        {
            Assert.IsFalse(Save("New", false, null, out _));
            CollectionAssert.AreEqual(before, Global.store.actions, "new");

            Assert.IsFalse(Save("Second", true, null, out _));
            CollectionAssert.AreEqual(before, Global.store.actions, "edited");

            Assert.IsFalse(Save("Renamed", false, "Second", out _));
            CollectionAssert.AreEqual(before, Global.store.actions, "renamed");
            Assert.AreEqual(profile, File.ReadAllText(PathOf("A")));
        }

        // The same try works once the file is free.
        Assert.IsTrue(Save("Renamed", false, "Second", out List<string> failed));
        Assert.AreEqual(0, failed.Count);
        CollectionAssert.AreEqual(new[] { "First", "Third", "Renamed" },
            Global.store.actions.Select(action => action.name).ToArray());
        StringAssert.Contains(File.ReadAllText(PathOf("A")), "<ProfileActions>Renamed</ProfileActions>");
        Assert.IsFalse(File.ReadAllText(Global.store.m_Actions).Contains("Second"));
    }

    [TestMethod]
    public void ASpecialActionThatCannotBeRemovedStaysOnTheList()
    {
        SpecialAction[] before = ThreeActions();
        Global.ProfileActions[Slot] = new List<string> { "Second" };
        var list = new SpecialActionsListViewModel(Slot);
        list.LoadActions();
        SpecialActionItem row = list.ActionCol[1];

        using (Lock(Global.store.m_Actions))
        {
            Assert.IsFalse(list.RemoveAction(row));
        }

        CollectionAssert.AreEqual(before, Global.store.actions);
        Assert.AreEqual(3, list.ActionCol.Count);
        CollectionAssert.AreEqual(new[] { "Second" }, Global.ProfileActions[Slot]);

        Assert.IsTrue(list.RemoveAction(row));
        Assert.AreEqual(2, list.ActionCol.Count);
        Assert.AreEqual(0, Global.ProfileActions[Slot].Count);
    }
}
