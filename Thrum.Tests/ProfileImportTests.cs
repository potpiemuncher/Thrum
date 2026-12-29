using DS4WinWPF;
using System;
using System.IO;
using System.Linq;
using System.Xml;

namespace DS4WindowsTests
{
    [TestClass]
    public class ProfileImportTests
    {
        private string directory;
        private string source;
        private string destination;

        [TestInitialize]
        public void CreateFiles()
        {
            directory = Path.Combine(Path.GetTempPath(), "thrum-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(directory, "Profiles"));
            source = Path.Combine(directory, "Shared.xml");
            destination = Path.Combine(directory, "Profiles", "Shared.xml");
            File.WriteAllText(source, "<DS4Windows><LaunchProgram>tool.exe</LaunchProgram></DS4Windows>");
        }

        [TestCleanup]
        public void DeleteFiles() => Directory.Delete(directory, true);

        [TestMethod]
        public void AReplacedProfileIsKeptAsABackup()
        {
            File.WriteAllText(destination, "<mine/>");

            ProfileImport.Write(source, destination, null);

            CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(destination));
            Assert.AreEqual("<mine/>", File.ReadAllText(destination + ".bak"));
        }

        [TestMethod]
        public void AnImportThatFailsLeavesTheProfileAlone()
        {
            File.WriteAllText(destination, "<mine/>");
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.ThrowsException<IOException>(() =>
                    ProfileImport.Write(source, destination, null));
            }

            using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    ProfileImport.Write(source, destination, null);
                    Assert.Fail("The profile was in use.");
                }
                catch (Exception exception) when (exception is IOException ||
                    exception is UnauthorizedAccessException)
                {
                }
            }

            Assert.AreEqual("<mine/>", File.ReadAllText(destination));
            CollectionAssert.AreEqual(new[] { "Shared.xml" },
                Directory.GetFiles(Path.GetDirectoryName(destination), "*.xml")
                    .Select(Path.GetFileName).ToArray());
        }

        [TestMethod]
        public void AChangedProfileIsWrittenInsteadOfTheFile()
        {
            var changed = new XmlDocument();
            changed.Load(source);
            changed.SelectSingleNode("/*/LaunchProgram").InnerText = string.Empty;

            ProfileImport.Write(source, destination, changed);

            var written = new XmlDocument();
            written.Load(destination);
            Assert.AreEqual(string.Empty, written.SelectSingleNode("/*/LaunchProgram").InnerText);
            Assert.IsFalse(File.Exists(destination + ".bak"));
        }
    }
}
