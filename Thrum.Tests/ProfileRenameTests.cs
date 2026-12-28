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
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DS4WindowsTests;

/// <summary>
/// Renaming a profile renames everything that points at it. A reference left
/// behind loads nothing: the controller loses its settings, or the rule or
/// action stops working.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProfileRenameTests
{
    private readonly List<Action> restore = new List<Action>();
    private string dir;

    [TestInitialize]
    public void UseATempFolder()
    {
        dir = Path.Combine(Path.GetTempPath(), "thrum-rename-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "Profiles"));
        BackingStore store = Global.store;

        string appData = Global.appdatapath;
        string settings = store.m_Profile;
        string actionsFile = store.m_Actions;
        string linksFile = store.m_linkedProfiles;
        List<SpecialAction> actions = store.actions.ToList();
        Dictionary<string, string> links = store.linkedProfiles.ToDictionary(x => x.Key, x => x.Value);
        List<string> swipe = store.swipeProfileList;
        string[][] names = { store.profilePath, store.olderProfilePath, Global.tempprofilename,
            store.dualSenseMuteOnProfileName, store.dualSenseMuteOffProfileName,
            store.loadedProfile, store.unreadProfile };
        string[][] before = names.Select(list => (string[])list.Clone()).ToArray();
        restore.Add(() =>
        {
            Global.appdatapath = appData;
            store.m_Profile = settings;
            store.m_Actions = actionsFile;
            store.m_linkedProfiles = linksFile;
            store.actions.Clear();
            store.actions.AddRange(actions);
            store.linkedProfiles.Clear();
            foreach (KeyValuePair<string, string> link in links)
            {
                store.linkedProfiles.Add(link.Key, link.Value);
            }

            store.swipeProfileList = swipe;
            for (int i = 0; i < names.Length; i++)
            {
                before[i].CopyTo(names[i], 0);
            }

            SettingsFileRecovery.TakePendingNotice();
            Directory.Delete(dir, true);
        });

        Global.appdatapath = dir;
        store.m_Profile = Path.Combine(dir, "Profiles.xml");
        store.m_Actions = Path.Combine(dir, "Actions.xml");
        store.m_linkedProfiles = Path.Combine(dir, "LinkedProfiles.xml");
        store.actions.Clear();
        store.linkedProfiles.Clear();
        foreach (string[] list in names)
        {
            Array.Fill(list, string.Empty);
        }
    }

    [TestCleanup]
    public void Restore() => restore.ForEach(action => action());

    private string PathOf(string name) => Path.Combine(dir, "Profiles", name + ".xml");

    private void WriteProfile(string name, string content = "") =>
        File.WriteAllText(PathOf(name),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<!-- mine -->\r\n<DS4Windows config_version=\"5\">\r\n  {content}\r\n</DS4Windows>");

    private static AutoProfileEntity Rule(params string[] profiles) =>
        new AutoProfileEntity("c:\\game.exe", "") { ProfileNames = profiles };

    [TestMethod]
    public void EveryReferenceGetsTheNewNameInMemoryAndOnDisk()
    {
        WriteProfile("Old");
        File.WriteAllText(PathOf("Old") + ".bak", "backup");
        WriteProfile("Other");
        BackingStore store = Global.store;
        store.profilePath[1] = store.olderProfilePath[1] = "Old";
        store.profilePath[2] = store.olderProfilePath[3] = "OLD";
        store.profilePath[4] = "Older";
        Global.tempprofilename[2] = "Old";
        store.swipeProfileList = new List<string> { "Other", "Old" };
        store.linkedProfiles["001122334455"] = "Old";
        store.linkedProfiles["AABBCCDDEEFF"] = "Other";
        store.actions.Add(new SpecialAction("Load it", "Cross", "Profile", "Old"));
        store.actions.Add(new SpecialAction("Old", "Circle", "Program", "Old"));
        AutoProfileHolder rules = new AutoProfileHolder();
        rules.AutoProfileColl.Add(Rule("Old", "Other", "(none)"));
        ProfileEntity entity = new ProfileEntity { Name = "Old" };

        Assert.IsNull(entity.RenameProfile("New"));

        Assert.AreEqual("New", entity.Name);
        Assert.IsFalse(File.Exists(PathOf("Old")));
        Assert.IsTrue(File.Exists(PathOf("New")));
        Assert.AreEqual("backup", File.ReadAllText(PathOf("New") + ".bak"));
        Assert.IsFalse(File.Exists(PathOf("Old") + ".bak"));
        Assert.AreEqual("New", Global.tempprofilename[2]);

        // What the next launch reads.
        BackingStore next = new BackingStore
        {
            m_Profile = store.m_Profile,
            m_Actions = store.m_Actions,
            m_linkedProfiles = store.m_linkedProfiles,
        };
        Assert.IsTrue(next.Load());
        Assert.IsTrue(next.LoadActions());
        Assert.IsTrue(next.LoadLinkedProfiles());
        foreach (BackingStore seen in new[] { store, next })
        {
            Assert.AreEqual("New", seen.profilePath[1]);
            Assert.AreEqual("New", seen.profilePath[2]);
            Assert.AreEqual("Older", seen.profilePath[4]);
            CollectionAssert.AreEqual(new[] { "Other", "New" }, seen.swipeProfileList);
            Assert.AreEqual("New", seen.linkedProfiles["001122334455"]);
            Assert.AreEqual("Other", seen.linkedProfiles["AABBCCDDEEFF"]);
            Assert.AreEqual("New", seen.actions[0].details);
            Assert.AreEqual("Old", seen.actions[1].details, "Not a profile name");
        }

        Assert.AreEqual("New", store.olderProfilePath[3]);
        foreach (AutoProfileHolder seen in new[] { rules, new AutoProfileHolder() })
        {
            CollectionAssert.AreEqual(new[] { "New", "Other", "(none)" },
                seen.AutoProfileColl[0].ProfileNames.Take(3).ToArray());
        }
    }

    [TestMethod]
    public void MuteButtonProfilesInOtherProfileFilesFollow()
    {
        WriteProfile("Old");
        WriteProfile("Other", "<DualSenseMuteOnProfileName>Old</DualSenseMuteOnProfileName>" +
            "<DualSenseMuteOffProfileName>Third</DualSenseMuteOffProfileName>");
        WriteProfile("Third");
        string before = File.ReadAllText(PathOf("Other"));
        DateTime untouched = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(PathOf("Third"), untouched);
        Global.store.dualSenseMuteOnProfileName[0] = "Old";

        Assert.IsNull(new ProfileEntity { Name = "Old" }.RenameProfile("Tom & Jerry"));

        Assert.AreEqual("Tom & Jerry", Global.store.dualSenseMuteOnProfileName[0]);
        Assert.AreEqual(before.Replace(">Old<", ">Tom &amp; Jerry<"),
            File.ReadAllText(PathOf("Other")), "Nothing else in the file may change");
        Assert.AreEqual(untouched, File.GetLastWriteTimeUtc(PathOf("Third")));
    }

    [TestMethod]
    public void ALockedProfileIsNotRenamedAtAll()
    {
        WriteProfile("Old");
        Global.store.profilePath[0] = "Old";
        ProfileEntity entity = new ProfileEntity { Name = "Old" };

        string problem;
        using (new FileStream(PathOf("Old"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            problem = entity.RenameProfile("New");
        }

        StringAssert.Contains(problem, "could not be renamed");
        Assert.AreEqual("Old", entity.Name);
        Assert.AreEqual("Old", Global.store.profilePath[0]);
        Assert.IsTrue(File.Exists(PathOf("Old")));
        Assert.IsNull(entity.RenameProfile("New"), "It works once the lock is gone");
    }

    [TestMethod]
    [DataRow("Other", "already exists")]
    [DataRow("OTHER", "already exists")]
    [DataRow("a/b", "cannot be used")]
    [DataRow(" ", "cannot be used")]
    public void AnUnusableNameChangesNothing(string name, string message)
    {
        WriteProfile("Old");
        WriteProfile("Other", "keep");
        ProfileEntity entity = new ProfileEntity { Name = "Old" };

        StringAssert.Contains(entity.RenameProfile(name), message);

        Assert.AreEqual("Old", entity.Name);
        Assert.IsTrue(File.Exists(PathOf("Old")));
        StringAssert.Contains(File.ReadAllText(PathOf("Other")), "keep");
    }

    [TestMethod]
    public void OnlyTheCaseOfANameCanChange()
    {
        WriteProfile("game");
        File.WriteAllText(PathOf("game") + ".bak", "backup");
        Global.store.profilePath[0] = "game";
        ProfileEntity entity = new ProfileEntity { Name = "game" };

        Assert.IsNull(entity.RenameProfile("Game"));

        Assert.AreEqual("Game", entity.Name);
        Assert.AreEqual("Game", Global.store.profilePath[0]);
        CollectionAssert.AreEquivalent(new[] { "Game.xml", "Game.xml.bak" },
            Directory.GetFiles(Path.Combine(dir, "Profiles")).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void AReferenceThatCouldNotBeSavedIsNamed()
    {
        WriteProfile("Old");
        BackingStore store = Global.store;
        store.linkedProfiles["001122334455"] = "Old";
        Assert.IsTrue(store.SaveLinkedProfiles());
        ProfileEntity entity = new ProfileEntity { Name = "Old" };

        string problem;
        using (new FileStream(store.m_linkedProfiles, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            problem = entity.RenameProfile("New");
        }

        StringAssert.Contains(problem, "LinkedProfiles.xml");
        Assert.AreEqual("New", entity.Name, "The file has the new name");
        Assert.AreEqual("New", store.linkedProfiles["001122334455"]);
    }

    [TestMethod]
    public void ALockedProfileIsNotDeletedAndDoesNotCloseTheApp()
    {
        WriteProfile("Old");
        ProfileEntity entity = new ProfileEntity { Name = "Old" };
        bool deleted = false;
        entity.ProfileDeleted += (sender, args) => deleted = true;

        using (new FileStream(PathOf("Old"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.IsFalse(entity.DeleteFile());
        }

        Assert.IsFalse(deleted);
        Assert.IsTrue(entity.DeleteFile());
        Assert.IsTrue(deleted);
    }
}
