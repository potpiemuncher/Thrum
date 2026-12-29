using DS4Windows;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4WindowsTests
{
    /// <summary>
    /// Looking for programs on the Auto Profiles page. Whatever goes wrong must
    /// not close the app or leave the page disabled.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class AutoProfilesScanTests
    {
        private string previousAppDataPath;
        private string folder;

        [TestInitialize]
        public void UseAnEmptySettingsFolder()
        {
            folder = Path.Combine(Path.GetTempPath(), "thrum-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            previousAppDataPath = Global.appdatapath;
            Global.appdatapath = folder;
        }

        [TestCleanup]
        public void RestoreTheSettingsFolder()
        {
            Global.appdatapath = previousAppDataPath;
            Directory.Delete(folder, true);
        }

        [TestMethod]
        [Timeout(30000)]
        public void AnyFailureIsReportedAndEndsTheScan()
        {
            // Reading a shortcut can fail with errors of the Windows Script Host.
            foreach (Exception failure in new Exception[]
            {
                new COMException("no script host"),
                new NullReferenceException(),
                new IOException("gone"),
            })
            {
                AutoProfilesViewModel model = CreateModel();
                int problems = 0;
                bool finished = false;
                model.ScanProblem += (_, _) => problems++;
                model.SearchFinished += (_, _) => finished = true;

                var ui = new UiThread();
                ui.Run(() => model.RunScan(() => throw failure), () => finished);

                Assert.IsNull(ui.Unhandled, $"{failure.GetType().Name} would close the app.");
                Assert.AreEqual(1, problems, failure.GetType().Name);
                Assert.IsTrue(finished, failure.GetType().Name);
            }
        }

        [TestMethod]
        public void AShortcutThatCannotBeReadDoesNotStopTheOthers()
        {
            List<string> targets = AutoProfilesViewModel.ReadShortcuts(
                new[] { "first", "broken", "last" },
                link => link == "broken" ? throw new COMException("broken") : link + ".exe",
                out Exception failure);

            CollectionAssert.AreEqual(new[] { "first.exe", "last.exe" }, targets);
            Assert.AreEqual("broken", failure.Message);
        }

        private static AutoProfilesViewModel CreateModel() =>
            new AutoProfilesViewModel(new AutoProfileHolder(), null);

        /// <summary>Runs what a WPF dispatcher would, and keeps what escapes.
        /// </summary>
        private sealed class UiThread : SynchronizationContext
        {
            private readonly BlockingCollection<Action> queue = new();

            public Exception Unhandled { get; private set; }

            public override void Post(SendOrPostCallback callback, object state) =>
                queue.Add(() => callback(state));

            public void Run(Action start, Func<bool> done)
            {
                SynchronizationContext before = Current;
                SetSynchronizationContext(this);
                try
                {
                    start();
                    while (!done() || queue.Count > 0)
                    {
                        Assert.IsTrue(queue.TryTake(out Action next, 5000), "Nothing more happens.");
                        try
                        {
                            next();
                        }
                        catch (Exception exception)
                        {
                            Unhandled = exception;
                        }
                    }
                }
                finally
                {
                    SetSynchronizationContext(before);
                }
            }
        }
    }
}
