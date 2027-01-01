using System;
using System.Diagnostics;
using System.IO;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// The backend must run at high priority however it is started: it times the
    /// controller's audio, and a busy game delays it at normal priority. A
    /// waiting ping.exe stands in for it, so no backend is started here.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class ViiperBackendPriorityTests
    {
        private static readonly string Ping =
            Path.Combine(Environment.SystemDirectory, "PING.EXE");

        [TestMethod]
        public void ThrumStartsTheBackendAtHighPriority()
        {
            Func<ProcessStartInfo, Process> guard = ViiperSetupManager.LaunchProcess;
            Process standIn = null;
            try
            {
                ViiperSetupManager.LaunchProcess = _ => standIn = Process.Start(
                    new ProcessStartInfo(Ping, "-n 60 127.0.0.1")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });

                Assert.IsTrue(ViiperSetupManager.TryStartServer(
                    @"C:\nowhere\viiper.exe"));

                standIn.Refresh();
                Assert.AreEqual(ProcessPriorityClass.High, standIn.PriorityClass);
            }
            finally
            {
                ViiperSetupManager.LaunchProcess = guard;
                Stop(standIn);
            }
        }

        [TestMethod]
        public void ABackendThatEndsAtOnceDoesNotBreakTheStart()
        {
            Func<ProcessStartInfo, Process> guard = ViiperSetupManager.LaunchProcess;
            Process standIn = null;
            try
            {
                ViiperSetupManager.LaunchProcess = _ =>
                {
                    standIn = Process.Start(new ProcessStartInfo(Ping, "-n 1 127.0.0.1")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });
                    standIn.WaitForExit();
                    return standIn;
                };

                Assert.IsTrue(ViiperSetupManager.TryStartServer(
                    @"C:\nowhere\viiper.exe"));
            }
            finally
            {
                ViiperSetupManager.LaunchProcess = guard;
                Stop(standIn);
            }
        }

        [TestMethod]
        public void TheSetupScriptStartsTheBackendAtHighPriority()
        {
            string priority = SetupScriptRunner.Run(
                new[] { "Start-AndVerifyViiper" }, @"
$script:started = $null
function Test-ViiperApi { return $null -ne $script:started }
function Open-VerifiedFile { return New-Object IO.MemoryStream }
function Start-Process {
    $script:started = Microsoft.PowerShell.Management\Start-Process @args
    return $script:started
}
try {
    $ok = Start-AndVerifyViiper ""$env:SystemRoot\System32\PING.EXE"" @{
        'viiper.serverargs' = '-n 60 127.0.0.1' }
    $script:started.Refresh()
    ""$ok $($script:started.PriorityClass)""
}
finally {
    if ($script:started) { $script:started.Kill() }
}
");

            Assert.AreEqual("True High", priority);
        }

        private static void Stop(Process process)
        {
            if (process == null)
            {
                return;
            }

            if (!process.HasExited)
            {
                process.Kill();
                process.WaitForExit();
            }

            process.Dispose();
        }
    }
}
