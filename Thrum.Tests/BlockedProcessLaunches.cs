using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// Keeps the whole test run from starting viiper.exe, usbip.exe or the
    /// elevated setup: that would act on the drivers and the backend of the PC
    /// the tests run on. Every blocked start is recorded with its call stack,
    /// in blocked-launches.txt next to the test DLL.
    /// </summary>
    [TestClass]
    public class BlockedProcessLaunches
    {
        private static readonly ConcurrentQueue<string> Recorded =
            new ConcurrentQueue<string>();

        private static string ReportPath => Path.Combine(
            AppContext.BaseDirectory, "blocked-launches.txt");

        [AssemblyInitialize]
        public static void Block(TestContext context)
        {
            File.Delete(ReportPath);
            ViiperSetupManager.LaunchProcess = Refuse;
        }

        [AssemblyCleanup]
        public static void Report()
        {
            if (Recorded.IsEmpty)
            {
                return;
            }

            File.WriteAllLines(ReportPath, Recorded);
            throw new InvalidOperationException(
                $"{Recorded.Count} blocked process start(s), see {ReportPath}");
        }

        private static Process Refuse(ProcessStartInfo startInfo)
        {
            Recorded.Enqueue(Path.GetFileName(startInfo.FileName) + " " +
                startInfo.Arguments + string.Join(" ", startInfo.ArgumentList) +
                Environment.NewLine + Environment.StackTrace);
            throw new InvalidOperationException(
                "Tests must not start " + startInfo.FileName);
        }

        [TestMethod]
        public void TheBackendCannotBeStarted()
        {
            Assert.IsFalse(ViiperSetupManager.TryStartServer(
                @"C:\nowhere\viiper.exe"));
            TakeOwn("viiper.exe --update-notify none server", nameof(TheBackendCannotBeStarted));
        }

        [TestMethod]
        public void UsbipCannotBeStarted()
        {
            // Found through PATH, so that this also runs without the driver.
            string folder = Path.Combine(Path.GetTempPath(),
                "thrum-test-" + Guid.NewGuid().ToString("N"));
            string path = Environment.GetEnvironmentVariable("PATH");
            Directory.CreateDirectory(folder);
            try
            {
                File.WriteAllText(Path.Combine(folder, "usbip.exe"), "");
                Environment.SetEnvironmentVariable("PATH",
                    folder + Path.PathSeparator + path);

                Assert.IsFalse(ViiperUsbipPortManager.TryRunUsbip(
                    new[] { "port" }, out _, out string error, out _));
                StringAssert.Contains(error, "Tests must not start");
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", path);
                Directory.Delete(folder, true);
            }

            TakeOwn("usbip.exe port", nameof(UsbipCannotBeStarted));
        }

        /// <summary>
        /// The elevated setup cannot be tried here: it first checks the
        /// signature of the program that asks. This covers it, and any start
        /// that is added later.
        /// </summary>
        [TestMethod]
        public void NothingStartsAProcessPastTheGuard()
        {
            string folder = Path.Combine(Path.GetDirectoryName(ThisFile()),
                "..", "Thrum", "DS4Control", "Viiper");
            var found = new List<string>();
            foreach (string file in Directory.GetFiles(folder, "*.cs"))
            {
                found.AddRange(File.ReadLines(file)
                    .Where(line => !line.TrimStart().StartsWith("//") &&
                        Regex.IsMatch(line, @"\bProcess\.Start\b|new Process\b(?!StartInfo)|\bprocess\.Start\(\)"))
                    .Select(line => Path.GetFileName(file) + ": " + line.Trim()));
            }

            CollectionAssert.AreEqual(
                new[] { "ViiperSetupManager.cs: Process.Start;" }, found,
                string.Join(Environment.NewLine, found));
        }

        private static string ThisFile([CallerFilePath] string path = null) =>
            path;

        private static void TakeOwn(string command, string test)
        {
            Assert.IsTrue(Recorded.TryDequeue(out string entry),
                "the start was not recorded");
            StringAssert.StartsWith(entry, command);
            StringAssert.Contains(entry, test);
        }
    }
}
