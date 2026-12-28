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

using DS4Windows;
using DS4WinWPF;
using DS4WinWPF.DS4Control;
using DS4WinWPF.DS4Control.DTOXml;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace DS4WindowsTests;

/// <summary>
/// Settings files that are locked, damaged or missing. A locked file is healthy:
/// it must not be replaced by its backup, renamed, or saved over with defaults.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SettingsFileAccessTests
{
    private const string Good = "<DS4Windows config_version=\"5\"><idleDisconnectTimeout>{0}</idleDisconnectTimeout></DS4Windows>";

    private string previousAppData;
    private int previousDelay;
    private string dir;

    [TestInitialize]
    public void UseATempFolder()
    {
        previousAppData = Global.appdatapath;
        previousDelay = SettingsFileReader.RetryDelayMs;
        SettingsFileReader.RetryDelayMs = 5;
        dir = Path.Combine(Path.GetTempPath(), "thrum-access-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Profiles"));
        Global.appdatapath = dir;
        SettingsFileRecovery.TakePendingNotice();
        for (int i = 0; i < Global.TEST_PROFILE_ITEM_COUNT; i++)
        {
            Global.ProfilePath[i] = string.Empty;
        }
    }

    [TestCleanup]
    public void RestoreTheFolder()
    {
        Global.appdatapath = previousAppData;
        SettingsFileReader.RetryDelayMs = previousDelay;
        SettingsFileRecovery.TakePendingNotice();
        for (int i = 0; i < Global.TEST_PROFILE_ITEM_COUNT; i++)
        {
            Global.ProfilePath[i] = string.Empty;
        }

        Directory.Delete(dir, true);
    }

    private string ProfilePathOf(string name) => Path.Combine(dir, "Profiles", name + ".xml");

    private void WriteProfile(string name, int timeout) =>
        File.WriteAllText(ProfilePathOf(name), string.Format(Good, timeout));

    private static FileStream Lock(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private string[] SetAside(string name) => Directory.GetFiles(dir, name + ".damaged-*",
        SearchOption.AllDirectories);

    /// <summary>The few arrays a profile load touches. The real constructor
    /// starts threads and looks for hardware.</summary>
    private static ControlService Service()
    {
        ControlService service = (ControlService)
            RuntimeHelpers.GetUninitializedObject(typeof(ControlService));
        foreach (string name in new[] { "touchPad", "DS4Controllers", "outputDevices",
            "TouchActive", "touchreleased" })
        {
            FieldInfo field = typeof(ControlService).GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
            {
                field.SetValue(service, Array.CreateInstance(
                    field.FieldType.GetElementType(), Global.MAX_DS4_CONTROLLER_COUNT));
            }
        }

        return service;
    }

    private static bool LoadProfile(BackingStore store, int slot, string name)
    {
        store.profilePath[slot] = name;
        return store.LoadProfileNew(slot, false, Service(), "", false, false);
    }

    [TestMethod]
    public void ALockedProfileIsNotReplacedByItsBackup()
    {
        WriteProfile("Game", 700);
        File.WriteAllText(ProfilePathOf("Game") + ".bak", string.Format(Good, 300));
        string healthy = File.ReadAllText(ProfilePathOf("Game"));
        BackingStore store = new BackingStore();
        store.idleDisconnectTimeout[0] = 42;

        using (Lock(ProfilePathOf("Game")))
        {
            Assert.IsFalse(LoadProfile(store, 0, "Game"));
        }

        Assert.AreEqual(42, store.idleDisconnectTimeout[0], "The slot keeps its settings");
        Assert.AreEqual(healthy, File.ReadAllText(ProfilePathOf("Game")));
        Assert.AreEqual(0, SetAside("Game.xml").Length, "A healthy file was renamed");

        Assert.IsTrue(LoadProfile(store, 0, "Game"), "It loads once the lock is gone");
        Assert.AreEqual(700, store.idleDisconnectTimeout[0]);
    }

    [TestMethod]
    public void AProfileThatIsLockedForAMomentLoads()
    {
        WriteProfile("Game", 700);
        SettingsFileReader.RetryDelayMs = 100;
        BackingStore store = new BackingStore();
        FileStream held = Lock(ProfilePathOf("Game"));
        Task release = Task.Run(() => { Thread.Sleep(120); held.Dispose(); });

        Assert.IsTrue(LoadProfile(store, 0, "Game"));
        release.Wait();
        Assert.AreEqual(700, store.idleDisconnectTimeout[0]);
    }

    [TestMethod]
    [DataRow("<DS4Windows config_version=\"5\"><idleDisc")]
    [DataRow("")]
    [DataRow("<DS4Windows config_version=\"5\"><Color>bad,0,0</Color></DS4Windows>")]
    [DataRow("<DS4Windows config_version=\"5\"><Color>256,0,0</Color></DS4Windows>")]
    public void ADamagedProfileIsReplacedByAGoodBackup(string damaged)
    {
        File.WriteAllText(ProfilePathOf("Game"), damaged);
        File.WriteAllText(ProfilePathOf("Game") + ".bak", string.Format(Good, 300));
        BackingStore store = new BackingStore();

        Assert.IsTrue(LoadProfile(store, 0, "Game"));

        Assert.AreEqual(300, store.idleDisconnectTimeout[0]);
        Assert.AreEqual(string.Format(Good, 300), File.ReadAllText(ProfilePathOf("Game")));
        Assert.AreEqual(1, SetAside("Game.xml").Length);
    }

    [TestMethod]
    [DataRow("<DS4Windows config_version=\"5\"><idleDisc")]
    [DataRow("<DS4Windows config_version=\"5\"><Color>bad,0,0</Color></DS4Windows>")]
    public void ADamagedProfileWithoutABackupLeavesTheSlotAlone(string damaged)
    {
        File.WriteAllText(ProfilePathOf("Broken"), damaged);
        WriteProfile("Game", 700);
        BackingStore store = new BackingStore();
        Assert.IsTrue(LoadProfile(store, 0, "Game"));
        store.profileActions[0].Add("Mine");

        Assert.IsFalse(LoadProfile(store, 0, "Broken"));

        Assert.AreEqual(700, store.idleDisconnectTimeout[0]);
        CollectionAssert.Contains(store.profileActions[0], "Mine");
        Assert.AreEqual(damaged, File.ReadAllText(ProfilePathOf("Broken")));
    }

    [TestMethod]
    [DataRow("locked")]
    [DataRow("<DS4Windows config_version=\"5\"><idleDisc")]
    [DataRow("<DS4Windows config_version=\"5\"><Color>bad,0,0</Color></DS4Windows>")]
    [DataRow("<DS4Windows config_version=\"3\"><GyroSmo")]
    public void AFailedLoadLeavesTheWholeSlotAsItWas(string content)
    {
        File.WriteAllText(ProfilePathOf("Broken"), content);
        WriteProfile("Game", 700);
        BackingStore store = new BackingStore();
        Assert.IsTrue(LoadProfile(store, 0, "Game"));
        store.rumble[0] = 77;
        store.gyroMouseInfo[0].minCutoff = 3.5;
        store.profileActions[0].Add("Mine");
        store.profileActionCount[0] = 1;
        store.ds4settings[0][3].UpdateSettings(false, 65, "20,0,0,0,0,0,0,0,0", DS4KeyType.ScanCode);
        string bindings = ProfilePersistenceTests.Save(store, 0);
        Dictionary<string, object> before = ProfilePersistenceTests.Snapshot(store, 0);

        // No service: touching the controller would throw.
        store.profilePath[0] = "Broken";
        using (content == "locked" ? Lock(ProfilePathOf("Broken")) : null)
        {
            Assert.IsFalse(store.LoadProfileNew(0, false, null, "", true, true));
        }

        Dictionary<string, object> after = ProfilePersistenceTests.Snapshot(store, 0);
        CollectionAssert.AreEqual(new[] { "profilePath", "unreadProfile" },
            before.Keys.Where(key => !Equals(before[key], after[key])).OrderBy(key => key).ToArray(),
            "Only the requested name and the failure may be recorded");
        Assert.AreEqual(bindings, ProfilePersistenceTests.Save(store, 0));
        StringAssert.Contains(bindings, ">65<");
        CollectionAssert.AreEqual(new[] { "Mine" }, store.profileActions[0]);
    }

    [TestMethod]
    public void AnOldFormatBackupDoesNotCreateAnExtraProfile()
    {
        File.WriteAllText(ProfilePathOf("Game"), "");
        File.WriteAllText(ProfilePathOf("Game") + ".bak",
            string.Format(Good, 300).Replace("\"5\"", "\"4\""));
        BackingStore store = new BackingStore();

        Assert.IsTrue(LoadProfile(store, 0, "Game"));

        Assert.AreEqual(300, store.idleDisconnectTimeout[0]);
        CollectionAssert.AreEqual(new[] { ProfilePathOf("Game") },
            Directory.GetFiles(Path.Combine(dir, "Profiles"), "*.xml"));
        StringAssert.Contains(File.ReadAllText(ProfilePathOf("Game")), "config_version=\"5\"");
    }

    [TestMethod]
    public void AProfileNamedLikeAFileDoesNotOverwriteAnother()
    {
        WriteProfile("foo", 700);
        string before = File.ReadAllText(ProfilePathOf("foo"));

        Assert.IsTrue(new BackingStore().SaveProfileNew(0, "foo.xml"));

        Assert.AreEqual(before, File.ReadAllText(ProfilePathOf("foo")));
        Assert.IsTrue(File.Exists(ProfilePathOf("foo.xml")));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SettingsOfAProfileThatWasNotReadAreNotSavedOverIt(bool locked)
    {
        WriteProfile("Game", 700);
        if (!locked)
        {
            File.WriteAllText(ProfilePathOf("Game"), "<DS4Windows");
        }

        string before = File.ReadAllText(ProfilePathOf("Game"));
        foreach (int slot in new[] { 0, Global.TEST_PROFILE_INDEX })
        {
            BackingStore store = new BackingStore();
            using (locked ? Lock(ProfilePathOf("Game")) : null)
            {
                Assert.IsFalse(LoadProfile(store, slot, "Game"));
            }

            Assert.IsFalse(store.SaveProfileNew(slot, "Game"), $"slot {slot}");
            Assert.AreEqual(before, File.ReadAllText(ProfilePathOf("Game")));
            Assert.IsTrue(store.SaveProfileNew(slot, "Other"));
        }
    }

    [TestMethod]
    public void ASlotCanStillSaveTheProfileItRunsAfterAFailedReload()
    {
        // A sync tool often holds a file just after it was saved, which is when
        // the app reloads it.
        WriteProfile("Game", 700);
        BackingStore store = new BackingStore();
        Assert.IsTrue(LoadProfile(store, 0, "Game"));
        using (Lock(ProfilePathOf("Game")))
        {
            Assert.IsFalse(LoadProfile(store, 0, "Game"));
        }

        store.idleDisconnectTimeout[0] = 900;
        Assert.IsTrue(store.SaveProfileNew(0, "Game"));
        Assert.IsTrue(LoadProfile(store, 0, "Game"));
        Assert.AreEqual(900, store.idleDisconnectTimeout[0]);
    }

    [TestMethod]
    public void TheEditorSlotShowsDefaultsNotThePreviousProfile()
    {
        WriteProfile("Game", 700);
        File.WriteAllText(ProfilePathOf("Broken"), "<DS4Windows");
        BackingStore store = new BackingStore();
        Assert.IsTrue(LoadProfile(store, Global.TEST_PROFILE_INDEX, "Game"));
        Assert.IsFalse(LoadProfile(store, Global.TEST_PROFILE_INDEX, "Broken"));

        Assert.AreEqual(0, store.idleDisconnectTimeout[Global.TEST_PROFILE_INDEX]);
    }

    [TestMethod]
    public void AFailedSwitchGoesBackToTheNameOfTheRunningProfile()
    {
        WriteProfile("Game", 700);
        WriteProfile("Other", 300);
        const int slot = 5;
        Global.ProfilePath[slot] = "Game";
        Assert.IsTrue(Global.LoadProfile(slot, false, Service(), false, false));

        Global.ProfilePath[slot] = "Other";
        using (Lock(ProfilePathOf("Other")))
        {
            Assert.IsFalse(Global.LoadProfile(slot, false, Service(), false));
        }

        // Quick edits are saved under this name.
        Assert.AreEqual("Game", Global.ActiveProfileName(slot, out bool temporary));
        Assert.IsFalse(temporary);

        // A controller that is only connecting keeps its assignment.
        Global.ProfilePath[slot] = "Other";
        using (Lock(ProfilePathOf("Other")))
        {
            Assert.IsFalse(Global.LoadProfile(slot, false, Service(), false, false));
        }

        Assert.AreEqual("Other", Global.ProfilePath[slot]);
    }

    [TestMethod]
    public void ATemporaryProfileStaysActiveWhenTheAssignedOneCannotBeRead()
    {
        WriteProfile("Game", 700);
        WriteProfile("Auto", 300);
        const int slot = 6;
        Global.ProfilePath[slot] = "Game";
        ControlService service = Service();
        Assert.IsTrue(Global.LoadProfile(slot, false, service, false, false));
        Global.useTempProfile[slot] = true;
        Global.tempprofilename[slot] = "Auto";
        try
        {
            using (Lock(ProfilePathOf("Game")))
            {
                Assert.IsFalse(Global.LoadProfile(slot, false, service, false));
            }

            Assert.AreEqual("Auto", Global.ActiveProfileName(slot, out bool temporary));
            Assert.IsTrue(temporary, "The next check loads the assigned profile again");
            Assert.AreEqual("Game", Global.ProfilePath[slot]);
        }
        finally
        {
            Global.useTempProfile[slot] = false;
            Global.tempprofilename[slot] = string.Empty;
        }
    }

    [TestMethod]
    public void LockedAutoProfileRulesAreNotReplacedOrSavedOver()
    {
        string path = Path.Combine(dir, "Auto Profiles.xml");
        AutoProfileHolder first = new AutoProfileHolder();
        first.AutoProfileColl.Add(new AutoProfileEntity("c:\\old.exe", ""));
        Assert.IsTrue(first.Save(path));
        first.AutoProfileColl.Add(new AutoProfileEntity("c:\\new.exe", ""));
        Assert.IsTrue(first.Save(path));
        string healthy = File.ReadAllText(path);

        AutoProfileHolder second;
        using (Lock(path))
        {
            second = new AutoProfileHolder();
        }

        Assert.AreEqual(0, second.AutoProfileColl.Count);
        StringAssert.Contains(SettingsFileRecovery.TakePendingNotice(), "Auto Profiles.xml");
        Assert.IsFalse(second.Save(path), "The empty list replaced the rules");
        Assert.AreEqual(healthy, File.ReadAllText(path));
        Assert.AreEqual(0, SetAside("Auto Profiles.xml").Length);
        Assert.AreEqual(2, new AutoProfileHolder().AutoProfileColl.Count);
    }

    [TestMethod]
    public void DamagedAutoProfileRulesComeBackFromTheBackup()
    {
        string path = Path.Combine(dir, "Auto Profiles.xml");
        AutoProfileHolder first = new AutoProfileHolder();
        first.AutoProfileColl.Add(new AutoProfileEntity("c:\\game.exe", ""));
        Assert.IsTrue(first.Save(path));
        File.Copy(path, path + ".bak");
        File.WriteAllText(path, "<Programs><Prog");

        Assert.AreEqual(1, new AutoProfileHolder().AutoProfileColl.Count);
        Assert.AreEqual(1, SetAside("Auto Profiles.xml").Length);
    }

    private BackingStore StoreInFolder() => new BackingStore
    {
        m_Profile = Path.Combine(dir, "Profiles.xml"),
        m_Actions = Path.Combine(dir, "Actions.xml"),
        m_linkedProfiles = Path.Combine(dir, "LinkedProfiles.xml"),
    };

    [TestMethod]
    public void LockedAppSettingsDoNotStopTheStartAndAreNotSavedOver()
    {
        BackingStore store = StoreInFolder();
        store.olderProfilePath[0] = store.profilePath[0] = "Game";
        Assert.IsTrue(store.Save());
        string healthy = File.ReadAllText(store.m_Profile);

        BackingStore next = StoreInFolder();
        using (Lock(store.m_Profile))
        {
            Assert.IsFalse(next.Load());
        }

        StringAssert.Contains(SettingsFileRecovery.TakePendingNotice(), "Profiles.xml");
        Assert.IsFalse(next.Save(), "Default settings replaced the real ones");
        Assert.AreEqual(healthy, File.ReadAllText(store.m_Profile));

        Assert.IsTrue(next.Load());
        Assert.AreEqual("Game", next.profilePath[0]);
        Assert.IsTrue(next.Save(), "Saving works again after a good load");
    }

    [TestMethod]
    public void LockedSpecialActionsDoNotStopTheStartAndAreNotSavedOver()
    {
        BackingStore store = StoreInFolder();
        Assert.IsTrue(store.LoadActions(), "A missing file starts a new list");
        store.actions.Add(new SpecialAction("Mine", "Cross", "DisconnectBT", "0"));
        Assert.IsTrue(store.SaveActions());
        string healthy = File.ReadAllText(store.m_Actions);

        BackingStore next = StoreInFolder();
        using (Lock(store.m_Actions))
        {
            Assert.IsFalse(next.LoadActions());
        }

        Assert.IsFalse(next.SaveActions());
        Assert.AreEqual(healthy, File.ReadAllText(store.m_Actions));
        Assert.IsTrue(next.LoadActions());
        CollectionAssert.AreEqual(new[] { "Disconnect Controller", "Mine" },
            next.actions.Select(action => action.name).ToArray());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("<Actions><Action Name=\"Mine\"><Trig")]
    public void DamagedSpecialActionsAreRepairedOnceAndProfilesAreLeftAlone(string damaged)
    {
        WriteProfile("Game", 700);
        string profile = File.ReadAllText(ProfilePathOf("Game"));
        BackingStore store = StoreInFolder();
        File.WriteAllText(store.m_Actions, damaged);

        Assert.IsTrue(store.LoadActions());
        CollectionAssert.AreEqual(new[] { "Disconnect Controller" },
            store.actions.Select(action => action.name).ToArray());
        Assert.AreEqual(1, SetAside("Actions.xml").Length, "The damaged list is kept");

        BackingStore nextLaunch = StoreInFolder();
        Assert.IsTrue(nextLaunch.LoadActions());
        Assert.AreEqual(1, nextLaunch.actions.Count);
        Assert.AreEqual(1, SetAside("Actions.xml").Length, "Only the first launch repairs");
        Assert.AreEqual(profile, File.ReadAllText(ProfilePathOf("Game")));
    }

    [TestMethod]
    public void DamagedSpecialActionsComeBackFromTheBackup()
    {
        BackingStore store = StoreInFolder();
        store.actions.Add(new SpecialAction("Mine", "Cross", "DisconnectBT", "0"));
        Assert.IsTrue(store.SaveActions());
        Assert.IsTrue(store.SaveActions(), "The second save keeps the first as .bak");
        File.WriteAllText(store.m_Actions, "<Actions><Act");

        BackingStore next = StoreInFolder();
        Assert.IsTrue(next.LoadActions());
        Assert.AreEqual("Mine", next.actions.Single().name);
    }

    [TestMethod]
    public void ALockedFileMakesASaveFailInsteadOfClosingTheApp()
    {
        BackingStore store = StoreInFolder();
        store.linkedProfiles["001122334455"] = "Game";
        Assert.IsTrue(store.SaveLinkedProfiles());
        Assert.IsTrue(store.SaveActions());

        using (Lock(store.m_linkedProfiles))
        using (Lock(store.m_Actions))
        {
            Assert.IsFalse(store.SaveLinkedProfiles());
            Assert.IsFalse(store.SaveActions());
            Assert.IsFalse(store.RemoveAction("None"));
        }

        Assert.AreEqual(0, Directory.GetFiles(dir, "*.tmp").Length);
        Assert.IsTrue(store.SaveLinkedProfiles());
    }

    [TestMethod]
    public void LinkedProfilesKeepABackupAndUseIt()
    {
        BackingStore store = StoreInFolder();
        store.linkedProfiles["001122334455"] = "Game";
        Assert.IsTrue(store.SaveLinkedProfiles());
        Assert.IsTrue(store.SaveLinkedProfiles());
        File.WriteAllText(store.m_linkedProfiles, "");

        BackingStore next = StoreInFolder();
        Assert.IsTrue(next.LoadLinkedProfiles());
        Assert.AreEqual("Game", next.linkedProfiles["001122334455"]);
    }

    [TestMethod]
    public void LockedLinkedProfilesAreNotSavedOver()
    {
        BackingStore store = StoreInFolder();
        store.linkedProfiles["001122334455"] = "Game";
        Assert.IsTrue(store.SaveLinkedProfiles());

        BackingStore next = StoreInFolder();
        using (Lock(store.m_linkedProfiles))
        {
            Assert.IsFalse(next.LoadLinkedProfiles());
        }

        next.linkedProfiles["AABBCCDDEEFF"] = "Other";
        Assert.IsFalse(next.SaveLinkedProfiles(), "The other links were lost");
        Assert.IsTrue(next.LoadLinkedProfiles());
        Assert.AreEqual("Game", next.linkedProfiles["001122334455"]);
    }

    [TestMethod]
    public void LockedOutputSlotSettingsAreNotSavedOver()
    {
        string path = Path.Combine(dir, "OutputSlots.xml");
        OutputSlotManager slots = new OutputSlotManager();
        slots.OutputSlots[2].CurrentReserveStatus = OutSlotDevice.ReserveStatus.Permanent;
        slots.OutputSlots[2].PermanentType = OutContType.ViiperX360;
        Assert.IsTrue(OutputSlotPersist.WriteConfig(slots));
        string healthy = File.ReadAllText(path);

        OutputSlotManager next = new OutputSlotManager();
        using (Lock(path))
        {
            Assert.IsFalse(OutputSlotPersist.ReadConfig(next));
        }

        Assert.IsFalse(OutputSlotPersist.WriteConfig(next));
        Assert.AreEqual(healthy, File.ReadAllText(path));
        Assert.IsTrue(OutputSlotPersist.ReadConfig(next));
        Assert.AreEqual(OutSlotDevice.ReserveStatus.Permanent,
            next.OutputSlots[2].CurrentReserveStatus);
    }
}
