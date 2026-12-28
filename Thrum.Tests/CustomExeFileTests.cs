using System;
using System.IO;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// The custom exe name, tried on copies of two small Windows programs in a
    /// temp folder. Nothing is started.
    /// </summary>
    [TestClass]
    public class CustomExeFileTests
    {
        private string folder;
        private string own;

        [TestInitialize]
        public void Create()
        {
            folder = Path.Combine(Path.GetTempPath(),
                "thrum-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            own = Path.Combine(folder, "Thrum.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), own);
        }

        [TestCleanup]
        public void Delete() => Directory.Delete(folder, true);

        [TestMethod]
        public void TheCopyNeedsNoConfigFiles()
        {
            Assert.IsNull(CustomExeFile.Change(own, "", "game pad", out string left));
            Assert.IsNull(left);

            CollectionAssert.AreEqual(File.ReadAllBytes(own),
                File.ReadAllBytes(FileOf("game pad.exe")));
            Assert.AreEqual(2, Directory.GetFiles(folder).Length);
        }

        [TestMethod]
        public void ANewNameReplacesTheOldCopy()
        {
            CustomExeFile.Change(own, "", "one", out _);
            File.WriteAllText(FileOf("one.runtimeconfig.json"), "");

            Assert.IsNull(CustomExeFile.Change(own, "one", "two", out _));
            CollectionAssert.AreEquivalent(
                new[] { own, FileOf("two.exe") }, Directory.GetFiles(folder));

            Assert.IsNull(CustomExeFile.Change(own, "two", "", out _));
            CollectionAssert.AreEqual(new[] { own }, Directory.GetFiles(folder));
        }

        [TestMethod]
        public void ALeftoverCopyIsNoObstacle()
        {
            CustomExeFile.Change(own, "", "one", out _);
            Assert.IsNull(CustomExeFile.Change(own, "", "one", out _));
        }

        [TestMethod]
        public void SomebodyElsesFileIsNeitherReplacedNorDeleted()
        {
            string other = FileOf("other.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), other);
            byte[] before = File.ReadAllBytes(other);

            StringAssert.Contains(CustomExeFile.Change(own, "", "other", out _),
                "already has another file");
            Assert.IsNull(CustomExeFile.Change(own, "other", "", out _));

            CollectionAssert.AreEqual(before, File.ReadAllBytes(other));
        }

        [TestMethod]
        public void AFailedCopyKeepsTheOldOne()
        {
            CustomExeFile.Change(own, "", "one", out _);
            CustomExeFile.Change(own, "", "two", out _);
            using (File.OpenRead(FileOf("two.exe")))
            {
                Assert.IsNotNull(CustomExeFile.Change(own, "one", "two", out _));
            }

            Assert.IsTrue(File.Exists(FileOf("one.exe")));
        }

        [TestMethod]
        public void AnOldCopyThatIsInUseIsReported()
        {
            CustomExeFile.Change(own, "", "one", out _);
            using (File.OpenRead(FileOf("one.exe")))
            {
                Assert.IsNull(CustomExeFile.Change(own, "one", "two", out string left));
                Assert.IsNotNull(left);
            }

            Assert.IsTrue(File.Exists(FileOf("two.exe")));
        }

        [DataTestMethod]
        [DataRow("a/b")]
        [DataRow("..\\b")]
        [DataRow("a?")]
        [DataRow("name.")]
        [DataRow("con")]
        [DataRow("LPT1")]
        [DataRow("nul.x")]
        [DataRow("svchost")]
        [DataRow("explorer")]
        [DataRow("thrum")]
        public void UnusableNamesAreRefused(string name)
        {
            Assert.IsNotNull(CustomExeFile.Change(own, "", name, out _));
            CollectionAssert.AreEqual(new[] { own }, Directory.GetFiles(folder));
        }

        [TestMethod]
        public void TheRunningCopyIsNotCopiedOntoItself()
        {
            CustomExeFile.Change(own, "", "one", out _);
            StringAssert.Contains(CustomExeFile.Change(FileOf("one.exe"), "",
                "one", out _), "the program itself");
        }

        [TestMethod]
        public void TheExtensionMayBeTyped()
        {
            Assert.AreEqual("game", CustomExeFile.Normalize(" game.EXE "));
            Assert.AreEqual("a.b", CustomExeFile.Normalize("a.b"));
            Assert.AreEqual("", CustomExeFile.Normalize("  "));
            Assert.AreEqual("", CustomExeFile.Normalize(null));
        }

        private string FileOf(string name) => Path.Combine(folder, name);
    }
}
