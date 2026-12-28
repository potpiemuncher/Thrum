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
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;

namespace DS4WindowsTests;

/// <summary>
/// First-run handling of the program folder and the user data folder, with real
/// files in temporary folders.
/// </summary>
[TestClass]
public class FirstRunStorageTests
{
    private string root;
    private string program;
    private string userData;

    [TestInitialize]
    public void CreateFolders()
    {
        root = Path.Combine(Path.GetTempPath(), "thrum-firstrun-" + Guid.NewGuid().ToString("N"));
        program = Path.Combine(root, "program");
        userData = Path.Combine(root, "data");
        Directory.CreateDirectory(program);
        Directory.CreateDirectory(userData);
    }

    [TestCleanup]
    public void DeleteFolders() => Directory.Delete(root, true);

    private static void Write(string folder, string name, string content = "<x/>")
    {
        string path = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, content);
    }

    private sealed class RealFiles : IFirstRunDataLocationOperations
    {
        public string AppDataPath { get; init; }
        public string ExeDirectoryPath { get; init; }
        public string ChosenPath { get; private set; }
        public int CannotDeleteMessages { get; private set; }

        public bool AdminNeeded() => false;
        public void SaveWhere(string path) => ChosenPath = path;
        public void SaveDefault(string path) => File.WriteAllText(path, "<Profile />");
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public bool FileExists(string path) => File.Exists(path);
        public void DeleteDirectory(string path, bool recursive) => Directory.Delete(path, recursive);
        public void DeleteFile(string path) => File.Delete(path);
        public void ShowCannotDeleteOldSettings() => CannotDeleteMessages++;
    }

    private RealFiles ChooseUserData()
    {
        RealFiles files = new RealFiles { AppDataPath = userData, ExeDirectoryPath = program };
        Assert.IsTrue(new FirstRunDataLocationRouter(files).Apply(
            FirstRunDataLocation.AppData, multipleSaveSpots: true, keepExistingSettings: false));
        return files;
    }

    [TestMethod]
    public void AMissingProfilesFolderDoesNotStopTheWizard()
    {
        Write(program, "Auto Profiles.xml");
        Write(userData, "Auto Profiles.xml");

        RealFiles files = ChooseUserData();

        Assert.AreEqual(userData, files.ChosenPath);
        Assert.IsFalse(File.Exists(Path.Combine(program, "Auto Profiles.xml")),
            "Left behind, it makes the next start ask again");
        Assert.AreEqual(0, files.CannotDeleteMessages);
    }

    [TestMethod]
    public void AFileInUseIsReportedOnceAndTheRestIsDeleted()
    {
        Write(program, "Profiles\\Game.xml");
        Write(program, "Profiles.xml");
        Write(program, "Auto Profiles.xml");
        RealFiles files;
        using (new FileStream(Path.Combine(program, "Profiles.xml"), FileMode.Open,
            FileAccess.Read, FileShare.Read))
        {
            files = ChooseUserData();
        }

        Assert.AreEqual(userData, files.ChosenPath);
        Assert.AreEqual(1, files.CannotDeleteMessages);
        Assert.IsFalse(File.Exists(Path.Combine(program, "Auto Profiles.xml")));
    }

    [TestMethod]
    public void CopyingEverySettingsFileIsReportedAsDone()
    {
        string[] names = { "Profiles.xml", "Auto Profiles.xml", "Actions.xml", "LinkedProfiles.xml",
            "ControllerConfigs.xml", "OutputSlots.xml", "Profiles\\Game.xml" };
        foreach (string name in names)
        {
            Write(program, name, name);
        }

        Assert.IsTrue(UnwritableSettingsCopy.Run(program, userData, out string message));

        StringAssert.Contains(message, "were copied to " + userData);
        foreach (string name in names)
        {
            Assert.AreEqual(name, File.ReadAllText(Path.Combine(userData, name)));
            Assert.IsTrue(File.Exists(Path.Combine(program, name)));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ACopyThatIsNotCompleteSaysSoAndKeepsBothSides(bool locked)
    {
        Write(program, "Profiles.xml", "mine");
        Write(program, "Profiles\\Game.xml", "mine");
        if (!locked)
        {
            Write(userData, "Profiles.xml", "other");
        }

        string message;
        using (locked ? new FileStream(Path.Combine(program, "Profiles.xml"), FileMode.Open,
            FileAccess.ReadWrite, FileShare.None) : null)
        {
            Assert.IsFalse(UnwritableSettingsCopy.Run(program, userData, out message));
        }

        StringAssert.Contains(message, "Not all settings were copied");
        StringAssert.Contains(message, "Do not delete anything");
        StringAssert.Contains(message, "\nProfiles.xml: ");
        Assert.IsFalse(message.Contains("Game.xml"), "Only what failed is listed");
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(program, "Profiles.xml")));
        Assert.AreEqual("mine", File.ReadAllText(Path.Combine(userData, "Profiles\\Game.xml")));
        if (!locked)
        {
            Assert.AreEqual("other", File.ReadAllText(Path.Combine(userData, "Profiles.xml")));
        }
    }

    [TestMethod]
    public void NothingToCopyIsNotCalledASuccess()
    {
        Assert.IsFalse(UnwritableSettingsCopy.Run(program, userData, out string message));
        StringAssert.Contains(message, "no settings to copy");
    }
}
