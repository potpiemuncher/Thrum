using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>What must stay true of the GitHub workflows.</summary>
    [TestClass]
    public class WorkflowTests
    {
        [TestMethod]
        public void EveryActionIsPinnedToACommit()
        {
            string[] uses = Workflows()
                .SelectMany(text => Lines(text))
                .Where(line => Regex.IsMatch(line, @"^\s*(- )?uses:"))
                .ToArray();

            Assert.IsTrue(uses.Length > 0);
            foreach (string line in uses)
            {
                StringAssert.Matches(line,
                    new Regex(@"uses: [\w./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$"));
            }
        }

        [TestMethod]
        public void TestsAreCountedWhereverTheyRun()
        {
            string[] tested = Workflows()
                .Where(text => text.Contains(@".\utils\run-tests.ps1")).ToArray();
            Assert.AreEqual(2, tested.Length);
            Assert.IsFalse(Workflows().Any(text => text.Contains("dotnet test")));
        }

        private static IEnumerable<string> Workflows() =>
            Directory.GetFiles(Folder, "*.yml").Select(File.ReadAllText);

        private static string[] Lines(string text) =>
            text.Replace("\r\n", "\n").Split('\n');

        private static string Folder => Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFile()), "..", ".github", "workflows"));

        private static string ThisFile([CallerFilePath] string path = null) => path;
    }
}
