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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DS4Windows;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;
using DS4WinWPF.DS4Forms.ViewModels.SpecialActions;
using DS4WinWPF.DS4Forms.ViewModels.Util;
using System.Windows.Media;

namespace DS4WindowsTests;

[TestClass]
[DoNotParallelize]
public class SpecialActionEditingTests
{
    private const int Slot = 3;
    private string folder;
    private List<string> savedNames;

    [TestInitialize]
    public void SetUp()
    {
        folder = Path.Combine(Path.GetTempPath(), "thrum-actions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        savedNames = Global.ProfileActions[Slot];
    }

    [TestCleanup]
    public void TearDown()
    {
        Global.ProfileActions[Slot] = savedNames;
        Global.CacheExtraProfileInfo(Slot);
        Directory.Delete(folder, recursive: true);
    }

    private static SpecialAction Draft(string unloadTriggers = null) =>
        new SpecialAction("Draft", "Cross", "null", "null") { ucontrols = unloadTriggers };

    private static LoadProfileViewModel LoadProfile(int index)
    {
        var profiles = new ProfileList();
        profiles.ProfileListCol.Add(new ProfileEntity { Name = "Racing" });
        return new LoadProfileViewModel(profiles) { ProfileIndex = index };
    }

    private static MultiActButtonViewModel MultiAction(bool tap, bool hold, bool doubleTap)
    {
        var action = new MultiActButtonViewModel();
        if (tap) action.TapMacro.Add(65);
        if (hold) action.HoldMacro.Add(65);
        if (doubleTap) action.DoubleTapMacro.Add(65);
        return action;
    }

    [TestMethod]
    public void AnActionThatCannotWorkIsNotSavedAndSaysWhy()
    {
        var incomplete = new Dictionary<string, NotifyDataErrorBase>
        {
            ["no program"] = new LaunchProgramViewModel(),
            ["program is gone"] = new LaunchProgramViewModel
            {
                Filepath = Path.Combine(folder, "missing.exe"),
            },
            ["no profile"] = LoadProfile(0),
            // What the list reports after the chosen profile was deleted.
            ["profile is gone"] = LoadProfile(-1),
            ["no key"] = new PressKeyViewModel(),
            ["toggle without release"] = new PressKeyViewModel
            {
                Value = 65, KeyType = DS4KeyType.Toggle,
            },
            ["battery shown nowhere"] = new CheckBatteryViewModel { Lightbar = false },
            ["one battery colour"] = new CheckBatteryViewModel { EmptyColor = Colors.Red, FullColor = Colors.Red },
            ["no macro"] = new MacroViewModel(),
            ["no multi-action macro"] = MultiAction(false, false, false),
            ["hold too long"] = new SpecialActionViewModel(5) { HoldInterval = 61 },
        };

        foreach ((string name, NotifyDataErrorBase settings) in incomplete)
        {
            Assert.IsFalse(settings.IsValid(Draft()), name);
            Assert.IsFalse(string.IsNullOrWhiteSpace(settings.FirstError), name);
        }
    }

    [TestMethod]
    public void ACompleteActionIsSaved()
    {
        string program = Path.Combine(folder, "game.exe");
        File.WriteAllText(program, string.Empty);
        var macro = new MacroViewModel();
        macro.Macro.Add(65);

        foreach (NotifyDataErrorBase settings in new NotifyDataErrorBase[]
        {
            new LaunchProgramViewModel { Filepath = program },
            LoadProfile(1),
            new PressKeyViewModel { Value = 65 },
            new CheckBatteryViewModel(),
            macro,
            // Tap and hold without a double tap is a normal setup.
            MultiAction(true, true, false),
            MultiAction(false, true, false),
            new SpecialActionViewModel(5) { HoldInterval = 60 },
        })
        {
            Assert.IsTrue(settings.IsValid(Draft()), settings.GetType().Name);
            Assert.IsNull(settings.FirstError);
        }

        Assert.IsTrue(new PressKeyViewModel { Value = 65, KeyType = DS4KeyType.Toggle }
            .IsValid(Draft("Circle")));
    }

    [TestMethod]
    public void CancellingKeepsTheRecordedMacroOfTheSavedAction()
    {
        var saved = new SpecialAction("Jump", "Cross", "Macro", "65/65");
        var editing = new MacroViewModel();
        editing.LoadAction(saved);

        // What the recorder does when its own Save is chosen.
        editing.Macro.Clear();
        editing.Macro.AddRange(new[] { 70, 70 });

        CollectionAssert.AreEqual(new[] { 65, 65 }, saved.macro);
    }

    [TestMethod]
    public void EveryTabIsBoundToSettingsThatExist()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XDocument editor = XDocument.Load(UiSource.PathOf("Thrum", "DS4Forms", "SpecialActionEditor.xaml"));
        foreach ((string tab, Type settings) in new[]
        {
            ("macroActTab", typeof(MacroViewModel)),
            ("launchProgActTab", typeof(LaunchProgramViewModel)),
            ("loadProfileTab", typeof(LoadProfileViewModel)),
            ("pressKetActTab", typeof(PressKeyViewModel)),
            ("disconnectBTTab", typeof(SpecialActionViewModel)),
            ("checkBatteryTab", typeof(CheckBatteryViewModel)),
            ("multiActTab", typeof(MultiActButtonViewModel)),
            ("sixaxisWheelCalibrateTab", typeof(SpecialActionViewModel)),
            ("gyroCalibrateTab", typeof(SpecialActionViewModel)),
        })
        {
            XElement page = editor.Descendants().Single(e => (string)e.Attribute(x + "Name") == tab);
            string[] names = page.Descendants()
                // Templates show a list entry, not the settings.
                .Where(e => !e.Ancestors().Any(a => a.Name.LocalName == "DataTemplate"))
                .Attributes()
                .Select(a => Regex.Match(a.Value, @"^\{Binding (?:Path=)?(\w+)(?=[,.}])"))
                .Where(m => m.Success).Select(m => m.Groups[1].Value).Distinct().ToArray();
            Assert.AreNotEqual(0, names.Length, tab);
            foreach (string name in names)
            {
                Assert.IsNotNull(settings.GetProperty(name), $"{tab} is bound to {name}");
            }
        }
    }

    private string WriteProfile(string name, string actions)
    {
        string path = Path.Combine(folder, name + ".xml");
        File.WriteAllText(path, "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<!-- kept -->\r\n" +
            $"<DS4Windows>\r\n  <Name>a &amp; b</Name>\r\n  <ProfileActions>{actions}</ProfileActions>\r\n</DS4Windows>");
        return path;
    }

    [TestMethod]
    public void RenamingAnActionUpdatesEveryProfileThatUsesIt()
    {
        string racing = WriteProfile("Racing", "Boost/Quick save/Mute");
        string shooter = WriteProfile("Shooter", "Quick save 2/Boost");
        string empty = WriteProfile("Empty", string.Empty);
        string damaged = Path.Combine(folder, "Damaged.xml");
        File.WriteAllText(damaged, "<DS4Windows>");
        string before = File.ReadAllText(racing);
        string otherBefore = File.ReadAllText(shooter);
        string emptyBefore = File.ReadAllText(empty);

        CollectionAssert.AreEqual(new[] { "Racing" },
            SpecialActionReferences.ProfilesUsing(folder, "Quick save"));
        CollectionAssert.AreEqual(new[] { "Racing", "Shooter" },
            SpecialActionReferences.ProfilesUsing(folder, "Boost"));

        Assert.AreEqual(0, SpecialActionReferences.RenameInProfiles(folder, "Quick save", "Save & go").Count);

        // Nothing else in the file changes, line ends included.
        Assert.AreEqual(before.Replace("Quick save", "Save &amp; go"), File.ReadAllText(racing));
        Assert.AreEqual(otherBefore, File.ReadAllText(shooter), "\"Quick save 2\" is another action.");
        Assert.AreEqual(emptyBefore, File.ReadAllText(empty));
        Assert.AreEqual("<DS4Windows>", File.ReadAllText(damaged));
    }

    [TestMethod]
    public void AProfileThatCannotBeUpdatedIsReported()
    {
        string racing = WriteProfile("Racing", "Boost");
        using (new FileStream(racing, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            CollectionAssert.AreEqual(new[] { "Racing" },
                SpecialActionReferences.RenameInProfiles(folder, "Boost", "Turbo"));
        }

        StringAssert.Contains(File.ReadAllText(racing), "Boost");
    }

    [TestMethod]
    public void RenamingAnActionKeepsItRunningOnConnectedControllers()
    {
        Global.ProfileActions[Slot] = new List<string> { "Mute", "Boost" };

        SpecialActionReferences.RefreshSlots("Boost", "Turbo");

        CollectionAssert.AreEqual(new[] { "Mute", "Turbo" }, Global.ProfileActions[Slot]);
        Assert.IsNotNull(Global.GetProfileAction(Slot, "Turbo"));
    }

    [TestMethod]
    public void AnEditedActionStaysOnAndTheRowsKeepTheirPlaces()
    {
        var list = new SpecialActionsListViewModel(Slot);
        for (int i = 0; i < 3; i++)
        {
            SpecialActionItem row = list.CreateActionItem(
                new SpecialAction("Action " + i, "Cross", "Macro", "65/65"));
            row.Index = i;
            row.Active = i != 2;
            list.ActionCol.Add(row);
        }

        list.ReplaceAction(list.ActionCol[0], new SpecialAction("Renamed", "Cross", "Macro", "65/65"));

        CollectionAssert.AreEqual(new[] { "Renamed", "Action 1", "Action 2" },
            list.ActionCol.Select(row => row.ActionName).ToArray());
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, list.ActionCol.Select(row => row.Index).ToArray(),
            "Remove and Edit use this number to find the row.");
        CollectionAssert.AreEqual(new[] { "Renamed", "Action 1" }, Global.ProfileActions[Slot]);
    }

    [TestMethod]
    public void RemovingAnActionNamesTheOtherProfilesThatUseIt()
    {
        string alone = SpecialActionsListViewModel.RemoveQuestion("Boost", new List<string>());
        StringAssert.Contains(alone, "\"Boost\"");
        StringAssert.Contains(alone, "every profile");
        Assert.IsFalse(alone.Contains("Other profiles"));

        string shared = SpecialActionsListViewModel.RemoveQuestion("Boost",
            Enumerable.Range(1, 10).Select(i => "Profile " + i.ToString(CultureInfo.InvariantCulture)).ToList());
        StringAssert.Contains(shared, "Profile 1\nProfile 2");
        StringAssert.Contains(shared, "and 2 more");
        Assert.IsFalse(shared.Contains("Profile 9"));
    }
}
