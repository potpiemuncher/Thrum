using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// Runs utils/post-build.py on a made-up publish output in a temp folder.
    /// </summary>
    [TestClass]
    public class PostBuildScriptTests
    {
        private string root;
        private string repo;
        private string release;
        private string output;

        [TestInitialize]
        public void Create()
        {
            root = Path.Combine(Path.GetTempPath(),
                "thrum-test-" + Guid.NewGuid().ToString("N"));
            repo = Path.Combine(root, "repo");
            release = Path.Combine(repo, "bin", "x64", "Release");
            output = Path.Combine(release, "output");
            Write(Path.Combine(repo, "NOTICE.txt"));
            Write(Path.Combine(repo, "COPYING"));
            Directory.CreateDirectory(Path.Combine(repo, "utils"));
            File.Copy(Path.Combine(Utils, "inject_deps_path.py"),
                Path.Combine(repo, "utils", "inject_deps_path.py"));
            Publish(output);
        }

        [TestCleanup]
        public void Delete() => Directory.Delete(root, true);

        [TestMethod]
        public void OnlyThePackageIsArchived()
        {
            Write(Path.Combine(release, "notes.txt"));
            Write(Path.Combine(release, "installer", "old_setup.exe"));

            Assert.AreEqual(0, Run(output, out string text), text);

            using ZipArchive zip = ZipFile.OpenRead(
                Path.Combine(release, "Thrum_1.2.3_x64.zip"));
            string[] entries = zip.Entries.Select(entry => entry.FullName).ToArray();
            CollectionAssert.Contains(entries, "Thrum/Thrum.exe");
            CollectionAssert.Contains(entries, "Thrum/Lang/de/Thrum.resources.dll");
            Assert.AreEqual("", string.Join(", ",
                entries.Where(entry => !entry.StartsWith("Thrum/"))));
        }

        [TestMethod]
        public void AnEarlierPackageIsReplaced()
        {
            Assert.AreEqual(0, Run(output, out string text), text);
            string old = Path.Combine(release, "Thrum", "old.dll");
            Write(old);
            Publish(output);

            Assert.AreEqual(0, Run(output, out text), text);
            Assert.IsFalse(File.Exists(old));
            Assert.IsTrue(File.Exists(Path.Combine(release, "Thrum", "Thrum.exe")));
        }

        [TestMethod]
        public void TheSourceFolderIsNotDeleted()
        {
            // "-o output" in the repository folder: the package would take the
            // place of the project.
            string source = Path.Combine(repo, "Thrum", "Thrum.csproj");
            Write(source);
            string beside = Path.Combine(repo, "output");
            Publish(beside);

            Assert.AreNotEqual(0, Run(beside, out string text));
            StringAssert.Contains(text, "Nothing was changed");
            Assert.IsTrue(File.Exists(source));
            Assert.IsTrue(File.Exists(
                Path.Combine(beside, "de", "Thrum.resources.dll")));
            Assert.IsFalse(File.Exists(Path.Combine(repo, "newest.txt")));
        }

        [TestMethod]
        public void APackageIsNotPackedAgainOverItself()
        {
            Assert.AreEqual(0, Run(output, out string text), text);
            string package = Path.Combine(release, "Thrum");

            Assert.AreNotEqual(0, Run(package, out _));
            Assert.IsTrue(File.Exists(Path.Combine(package, "Thrum.exe")));
        }

        [TestMethod]
        public void AFolderThatIsNoPublishOutputIsLeftAlone()
        {
            string other = Path.Combine(root, "other");
            Write(Path.Combine(other, "de", "letter.txt"));

            Assert.AreNotEqual(0, Run(other, out string text));
            StringAssert.Contains(text, "not a publish output");
            Assert.IsTrue(File.Exists(Path.Combine(other, "de", "letter.txt")));
        }

        private static void Publish(string folder)
        {
            Write(Path.Combine(folder, "Thrum.exe"));
            Write(Path.Combine(folder, "Thrum.dll"));
            Write(Path.Combine(folder, "de", "Thrum.resources.dll"));
            File.WriteAllText(Path.Combine(folder, "Thrum.deps.json"),
                "{\"libraries\":{\"Thrum/1.2.3\":{}}}");
        }

        private static void Write(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, Path.GetFileName(path));
        }

        private int Run(string target, out string text)
        {
            if (Python("--version", out text) != 0)
            {
                string missing = "Python is needed to test post-build.py. " + text;
                if (Environment.GetEnvironmentVariable("CI") != null)
                {
                    Assert.Fail(missing);
                }

                Assert.Inconclusive(missing);
            }

            return Python($"\"{Path.Combine(Utils, "post-build.py")}\" " +
                $"\"{target}\" \"{repo}\" 1.2.3", out text);
        }

        private int Python(string arguments, out string text)
        {
            try
            {
                using Process process = Process.Start(new ProcessStartInfo
                {
                    FileName = "python",
                    Arguments = arguments,
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                var error = process.StandardError.ReadToEndAsync();
                text = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                text += error.Result;
                return process.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                text = ex.Message;
                return -1;
            }
        }

        private static string Utils => Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFile()), "..", "utils"));

        private static string ThisFile([CallerFilePath] string path = null) => path;
    }
}
