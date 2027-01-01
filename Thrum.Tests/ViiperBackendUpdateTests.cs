using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DS4Windows;
using DS4WinWPF;
using DS4WinWPF.DS4Forms.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// A new version used to change only the pin: the backend in the user's
    /// folder stayed as it was, and nothing said so. These cover who is
    /// updated, who is only told, and that a failed update leaves the installed
    /// backend in place.
    /// </summary>
    [TestClass]
    public class ViiperBackendUpdateTests
    {
        private static readonly ViiperPinnedDownload Pin =
            ViiperInstallerPins.ViiperBackend;

        // ---------------------------------------------------------- the pins --

        /// <summary>
        /// Every backend this project has released. A new pin fails here until
        /// it is added, and the one it replaces fails until it is on
        /// <see cref="ViiperInstallerPins.EarlierViiperBackends"/>.
        /// </summary>
        [TestMethod]
        public void AReplacedPinIsStillRecognised()
        {
            string[] released =
            {
                "3AD872D006DF2FC282E381A68B5A5B3C51E4DA3614D250AB3FDA1C272EF745D0",
                "90254E1352BFF7607DBEE0819F0750032F76C52CD9BF54150D21267224BA8F7A",
                "2EB92FF3E82ABE292E531B6D35B10341396BF2A83FFDE6532FAEC8374B48FB6A",
                "877050102C2D415561893ED9393955E4D6FEA50647AFE53FA69387EFFD4EB145",
                "5DC53B10B310E588B5B933094ACC174EEC4D822DAF088791583BA97DFBD10E28",
                "171F944A7D41E18D3D1E1F796B3D858D3639172C697C57F1DB5AF52C91970DF9",
                "C14BB753F92FEBE1A738A1B489D86FB6B7B82AAAE033E2BC1823CAE75F7EEE0F",
            };

            CollectionAssert.AreEquivalent(released,
                ViiperInstallerPins.EarlierViiperBackends
                    .Select(backend => backend.Sha256)
                    .Append(Pin.ExtractedPayload.Sha256).ToArray());
        }

        // ------------------------------------------------------ the decision --

        [TestMethod]
        public void EveryEarlierBackendIsReplaced()
        {
            foreach (ViiperEarlierBackend earlier in
                ViiperInstallerPins.EarlierViiperBackends)
            {
                var decision = Decide(Installed(earlier.Sha256.ToLowerInvariant()));

                Assert.AreEqual(ViiperBackendUpdateAction.Update, decision.Action,
                    earlier.ReleaseLabel);
                StringAssert.Contains(decision.Summary, earlier.ReleaseLabel + " is installed");
                StringAssert.Contains(decision.Summary, Pin.ReleaseLabel);
            }
        }

        [TestMethod]
        public void WhatIsNotAnEarlierBackendIsLeftAlone()
        {
            Assert.AreEqual(ViiperBackendUpdateAction.Current,
                Decide(Installed(Pin.ExtractedPayload.Sha256)).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.LeaveUnrecognised,
                Decide(Installed(new string('A', 64))).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.NotInstalled,
                Decide(new ViiperDownloadObservation()).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.NotInstalled,
                Decide(null).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.CouldNotInspect,
                Decide(Installed(null)).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.CouldNotInspect,
                Decide(new ViiperDownloadObservation
                {
                    Exists = true,
                    Sha256 = Earlier,
                    ObservationError = "locked",
                }).Action);
        }

        [TestMethod]
        public void TheDriverIsReadOnlyForABackendThatWouldBeReplaced()
        {
            int reads = 0;
            Func<ViiperDriverReadiness> read = () => { reads++; return Driver(); };

            Decide(Installed(Pin.ExtractedPayload.Sha256), read);
            Decide(Installed(new string('A', 64)), read);
            Decide(new ViiperDownloadObservation(), read);
            Assert.AreEqual(0, reads);

            Decide(Installed(Earlier), read);
            Assert.AreEqual(1, reads);
        }

        /// <summary>
        /// The pinned backend only speaks the pinned driver's attach ABI. On
        /// another driver, replacing it would end virtual controllers.
        /// </summary>
        [TestMethod]
        public void ABackendOnAnotherDriverIsNotReplaced()
        {
            Assert.AreEqual(ViiperBackendUpdateAction.DriverNeedsSetup,
                Decide(Installed(Earlier), () => Driver("v.0.9.7.7")).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.DriverNeedsSetup,
                Decide(Installed(Earlier), () => Driver(null,
                    ViiperDriverReadinessState.Missing)).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.DriverNeedsSetup,
                Decide(Installed(Earlier), () => null).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.LeaveUnrecognised,
                Decide(Installed(Earlier), () => Driver(null,
                    ViiperDriverReadinessState.DetectedUnvalidated)).Action);
        }

        [TestMethod]
        public void NobodyLosesAControllerWithoutBeingAsked()
        {
            Assert.AreEqual(ViiperBackendUpdateAction.InUse,
                Decide(Installed(Earlier), isInUse: () => true).Action);
            Assert.AreEqual(ViiperBackendUpdateAction.Update,
                Decide(Installed(Earlier), isInUse: () => false).Action);

            ViiperBackendCensus Holding(params ViiperCensusDevice[] devices) =>
                ViiperBackendCensus.Success(new uint[] { 1 }, devices);
            Assert.IsFalse(ViiperBackendUpdate.MayServeControllers(false,
                () => throw new InvalidOperationException("nothing to ask")));
            Assert.IsFalse(ViiperBackendUpdate.MayServeControllers(true,
                () => Holding()));
            Assert.IsTrue(ViiperBackendUpdate.MayServeControllers(true,
                () => Holding(new ViiperCensusDevice(1, "1", "xbox360"))));
            Assert.IsTrue(ViiperBackendUpdate.MayServeControllers(true,
                () => ViiperBackendCensus.Failed("no answer")));
        }

        // ------------------------------------------------- the installer run --

        [TestMethod]
        public void TheInstallerRunsSetupOnlyForAnUpdate()
        {
            foreach (ViiperBackendUpdateAction action in
                Enum.GetValues<ViiperBackendUpdateAction>())
            {
                int runs = 0;
                int exitCode = ViiperBackendUpdate.RunForInstaller(
                    () => Decision(action), () => { runs++; return 42; });

                bool update = action == ViiperBackendUpdateAction.Update;
                Assert.AreEqual(update ? 1 : 0, runs, action.ToString());
                Assert.AreEqual(update ? 42
                    : action is ViiperBackendUpdateAction.Current or
                        ViiperBackendUpdateAction.NotInstalled ? 0 : 5,
                    exitCode, action.ToString());
            }

            Assert.AreEqual(1, ViiperBackendUpdate.RunForInstaller(
                () => throw new IOException(), () => 0));
            Assert.AreEqual(1, ViiperBackendUpdate.RunForInstaller(
                () => Decision(ViiperBackendUpdateAction.Update),
                () => throw new IOException()));
        }

        [TestMethod]
        public void TheSetupScriptIsToldWhatItMayDo()
        {
            var unsigned = new ViiperSetupScriptPolicy.Decision(true, "Bypass", null);
            var signed = new ViiperSetupScriptPolicy.Decision(true, "AllSigned",
                null, "Example Publisher");

            Assert.AreEqual("-NoProfile -ExecutionPolicy Bypass -File " +
                "\"C:\\setup.ps1\" -NoPause -BackendOnly",
                ViiperSetupScriptPolicy.Arguments(unsigned, @"C:\setup.ps1",
                    backendOnly: true));
            Assert.AreEqual("-NoProfile -NonInteractive -ExecutionPolicy Bypass " +
                "-File \"C:\\setup.ps1\" -NoPause -BackendOnly -Unattended",
                ViiperSetupScriptPolicy.Arguments(unsigned, @"C:\setup.ps1",
                    backendOnly: true, unattended: true));

            string arguments = ViiperSetupScriptPolicy.Arguments(signed,
                @"C:\setup.ps1", backendOnly: true, unattended: true);
            StringAssert.StartsWith(arguments,
                "-NoProfile -NonInteractive -ExecutionPolicy AllSigned ");
            StringAssert.Contains(System.Text.Encoding.Unicode.GetString(
                Convert.FromBase64String(arguments.Split(' ').Last())),
                "& 'C:\\setup.ps1' -NoPause -BackendOnly -Unattended\n");
        }

        [TestMethod]
        public void TheSwitchIsRecognisedAndOffOtherwise()
        {
            var parser = new ArgumentParser();
            parser.Parse(new[] { "-m" });
            Assert.IsFalse(parser.ViiperBackendUpdate);
            parser.Parse(new[] { "-viiperbackendupdate" });
            Assert.IsTrue(parser.ViiperBackendUpdate);
        }

        // -------------------------------------------------------- the script --

        [TestMethod]
        public void TheScriptAsksAboutTheFileItWouldReplace()
        {
            string folder = Path.Combine(Path.GetTempPath(),
                "thrum-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string backend = Path.Combine(folder, "viiper.exe");
                StringAssert.Contains(Ask(folder, "--path", backend),
                    "exitcode=0\naction=NotInstalled\n");
                File.WriteAllText(backend, "somebody else's build");
                StringAssert.Contains(Ask(folder, "--path", backend, "--unattended"),
                    "exitcode=0\naction=LeaveUnrecognised\n");
                StringAssert.Contains(Ask(folder), "exitcode=2\nerror=missing path\n");
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        /// <summary>
        /// Runs the script's own functions and its own catch block. Stand-ins
        /// replace the download, the policy and everything that starts or stops
        /// a process.
        /// </summary>
        [TestMethod]
        public void AFailedUpdatePutsTheInstalledBackendBack()
        {
            string output = SetupScriptRunner.Run(new[]
            {
                "Update-InstalledViiper", "Install-PinnedViiper",
                "Install-ViiperAtomically", "Restore-PreviousViiper",
            }, @"
$BackendOnly = $true
$script:TempDir = $PSScriptRoot
$installed = Join-Path $PSScriptRoot 'installed'
New-Item -ItemType Directory $installed | Out-Null
$exe = Join-Path $installed 'viiper.exe'
$licenses = Join-Path $installed 'licenses.txt'

function Write-Host { }
function Write-Step([string]$message) { }
function Invoke-InstallerPolicy([string[]]$policyArgs) {
    if ($policyArgs[0] -eq 'pins') {
        return @{ ExitCode = 0; Data = @{ 'viiper.filename' = 'viiper.zip' } }
    }
    $script:asked = $policyArgs -join ' '
    return @{ ExitCode = 0; Data = @{ action = $script:action; summary = 's' } }
}
function Get-VerifiedPinnedFile([string]$component, [hashtable]$pins,
        [string]$destination, [string]$providedPath) {
    $script:calls += 'fetch '
    $script:provided = $providedPath
    if ($script:case -eq 'offline') { throw 'offline' }
}
function Expand-AndVerifyViiperPayload {
    Set-Content ""$PSScriptRoot\new.exe"" 'new'
    Set-Content ""$PSScriptRoot\new.txt"" 'new'
    return @{ ExecutablePath = ""$PSScriptRoot\new.exe""; LicensesPath = ""$PSScriptRoot\new.txt"" }
}
function Stop-ViiperProcess([string]$operation) {
    $script:calls += 'stop '
    if ($script:case -eq 'held') { return $false }
    return -not ($script:case -eq 'stuck' -and $operation -like 'restoring*')
}
function Start-AndVerifyViiper {
    $script:calls += 'start '
    if ($script:case -eq 'blocked') { throw 'blocked by antivirus' }
    return $script:case -notin @('silent', 'stuck')
}

$main = @($tree.EndBlock.Statements | Where-Object {
    $_ -is [Management.Automation.Language.TryStatementAst] })[-1]
$mainCatch = [scriptblock]::Create((
    $main.CatchClauses[0].Body.Statements | ForEach-Object { $_.Extent.Text }) -join ""`n"")

foreach ($test in 'NotInstalled', 'Current', 'LeaveUnrecognised', 'DriverNeedsSetup',
    'InUse', 'CouldNotInspect', 'Surprise', 'Update', 'Update offline', 'Update held',
    'Update silent', 'Update blocked', 'Update stuck') {
    $script:action, $script:case = $test -split ' '
    $script:calls = ''
    $script:ExitCode = 0
    Set-Content $exe 'old'
    Set-Content $licenses 'old'
    try { Update-InstalledViiper $exe $true 'given.zip' }
    catch { . $mainCatch }
    ""$($test): $script:ExitCode $(Get-Content $exe) $(Get-Content $licenses) $script:calls"".Trim()
}
$script:asked.Replace($exe, 'EXE')
$script:provided
$script:action = 'Current'
Update-InstalledViiper $exe $false ''
$script:asked.Replace($exe, 'EXE')");

            Assert.AreEqual(string.Join("\n",
                "NotInstalled: 0 old old",
                "Current: 0 old old",
                "LeaveUnrecognised: 5 old old",
                "DriverNeedsSetup: 5 old old",
                "InUse: 5 old old",
                "CouldNotInspect: 5 old old",
                "Surprise: 5 old old",
                // The one it started is stopped again: Thrum starts its own.
                "Update: 0 new new fetch stop start stop",
                "Update offline: 5 old old fetch",
                "Update held: 5 old old fetch stop",
                "Update silent: 5 old old fetch stop start stop",
                "Update blocked: 5 old old fetch stop start stop",
                "Update stuck: 1 new new fetch stop start stop",
                "backend-decision --path EXE --unattended",
                "given.zip",
                "backend-decision --path EXE"),
                output.Replace("\r\n", "\n"));
        }

        [TestMethod]
        public void OnlyTheBackendUpdateRunsWithoutAdministratorRights()
        {
            string script = File.ReadAllText(SetupScriptRunner.ScriptPath)
                .Replace("\r\n", "\n");
            StringAssert.Contains(script,
                "    if (-not $elevated -and -not $BackendOnly) {\n" +
                "        throw \"Administrator permission is required.");

            string update = Regex.Match(script,
                @"^function Update-InstalledViiper.*?^}", RegexOptions.Multiline |
                RegexOptions.Singleline).Value;
            Assert.IsTrue(update.Length > 0);
            Assert.IsFalse(update.Contains("usbip", StringComparison.OrdinalIgnoreCase),
                "a backend-only run does not touch the driver");
        }

        // -------------------------------------------------------- the notice --

        [TestMethod]
        public void TheNoticeOffersTheUpdateUntilLater()
        {
            var notice = new ViiperBackendUpdateNoticeViewModel();
            Assert.IsFalse(notice.IsVisible);
            Assert.AreEqual(string.Empty, notice.StatusSuffix);

            Assert.IsTrue(notice.Apply(Decision(ViiperBackendUpdateAction.Update)));
            Assert.IsTrue(notice.IsVisible);
            Assert.IsTrue(notice.BackendOnly);
            Assert.AreEqual("Update now", notice.ActionText);
            StringAssert.Contains(notice.Text, "SUMMARY");
            StringAssert.Contains(notice.Text, "disconnects virtual controllers");

            notice.IsBusy = true;
            Assert.IsFalse(notice.CanAct);
            Assert.AreEqual("Updating...", notice.ActionText);
            notice.IsBusy = false;

            Assert.IsFalse(notice.Apply(Decision(ViiperBackendUpdateAction.Update)),
                "logged once");
            notice.Dismiss();
            notice.Apply(Decision(ViiperBackendUpdateAction.Update));
            Assert.IsFalse(notice.IsVisible);
            Assert.AreEqual(" SUMMARY", notice.StatusSuffix,
                "Settings still says it after Later");
        }

        [TestMethod]
        public void TheNoticeSendsADriverUpdateToTheFullSetup()
        {
            var notice = new ViiperBackendUpdateNoticeViewModel();
            Assert.IsTrue(notice.Apply(
                Decision(ViiperBackendUpdateAction.DriverNeedsSetup)));

            Assert.IsTrue(notice.IsVisible);
            Assert.IsFalse(notice.BackendOnly);
            Assert.AreEqual("Install / Repair", notice.ActionText);
        }

        [TestMethod]
        public void WhatTheUserCannotActOnShowsNoNotice()
        {
            foreach (ViiperBackendUpdateAction action in new[]
            {
                ViiperBackendUpdateAction.Current,
                ViiperBackendUpdateAction.NotInstalled,
                ViiperBackendUpdateAction.LeaveUnrecognised,
                ViiperBackendUpdateAction.CouldNotInspect,
            })
            {
                var notice = new ViiperBackendUpdateNoticeViewModel();
                Assert.IsFalse(notice.Apply(Decision(action)), action.ToString());
                Assert.IsFalse(notice.IsVisible, action.ToString());
                Assert.AreEqual(
                    action == ViiperBackendUpdateAction.LeaveUnrecognised
                        ? " SUMMARY" : string.Empty,
                    notice.StatusSuffix, action.ToString());
            }
        }

        [TestMethod]
        public void AFailedUpdateNamesTheWayOut()
        {
            var notUpdated = ViiperInstallerPolicy.DescribeInstallerExit(5,
                ready: true, logPath: null, backendOnly: true);
            Assert.IsFalse(notUpdated.Succeeded);
            Assert.IsFalse(notUpdated.RestartApplication);
            Assert.IsFalse(notUpdated.IsError);
            StringAssert.Contains(notUpdated.Message, "still in place");
            StringAssert.Contains(notUpdated.Message, "Install / Repair");

            var broken = ViiperInstallerPolicy.DescribeInstallerExit(1,
                ready: false, logPath: null, backendOnly: true);
            Assert.IsTrue(broken.IsError);
            Assert.IsFalse(broken.Message.Contains("still in place"));

            var updated = ViiperInstallerPolicy.DescribeInstallerExit(0,
                ready: true, logPath: null, backendOnly: true);
            Assert.IsTrue(updated.RestartApplication);
            Assert.IsFalse(updated.Message.Contains("usbip"),
                "the driver was not looked at by setup");
        }

        // ------------------------------------------------------- the restart --

        /// <summary>
        /// The notice is above the profile editor too. WPF ignores a Cancel once
        /// the shutdown has begun, so the question comes before it.
        /// </summary>
        [TestMethod]
        public void StayingInTheEditorStopsTheRestartAfterSetup()
        {
            int restarts = 0;
            Func<bool> restart = () => { restarts++; return true; };

            Assert.IsFalse(ViiperSetupManager.RestartAfterSetup(() => false, restart));
            Assert.AreEqual(0, restarts);

            Assert.IsTrue(ViiperSetupManager.RestartAfterSetup(() => true, restart));
            Assert.IsTrue(ViiperSetupManager.RestartAfterSetup(null, restart));
            Assert.AreEqual(2, restarts);
            Assert.IsFalse(ViiperSetupManager.RestartAfterSetup(() => true, () => false),
                "nothing to restart: the caller still reports the setup result");
        }

        [TestMethod]
        public void TheMainWindowAsksBeforeTheRestartAndNotDuringIt()
        {
            string window = File.ReadAllText(DS4WindowsTests.UiSource.PathOf(
                "Thrum", "DS4Forms", "MainWindow.xaml.cs"));

            StringAssert.Contains(window,
                "ViiperSetupManager.ConfirmRestart = CloseEditorBeforeRestart;");
            StringAssert.Contains(window,
                "contextclose || PendingApplicationRestart.Current.IsRequested,");
        }

        private static string Earlier =>
            ViiperInstallerPins.EarlierViiperBackends[0].Sha256;

        private static ViiperDownloadObservation Installed(string sha256) =>
            new ViiperDownloadObservation { Exists = true, Sha256 = sha256 };

        private static ViiperDriverReadiness Driver(string release = null,
            ViiperDriverReadinessState state =
                ViiperDriverReadinessState.ValidatedExperimental) =>
            new ViiperDriverReadiness(state, null, null,
                state == ViiperDriverReadinessState.ValidatedExperimental
                    ? release ?? ViiperInstallerPins.UsbipWin2.ReleaseLabel : null,
                null, DateTimeOffset.UnixEpoch);

        private static ViiperInstallerDecision<ViiperBackendUpdateAction> Decide(
            ViiperDownloadObservation installed,
            Func<ViiperDriverReadiness> readDriver = null,
            Func<bool> isInUse = null) =>
            ViiperInstallerPolicy.DecideBackendUpdate(installed, Pin,
                ViiperInstallerPins.EarlierViiperBackends,
                ViiperInstallerPins.UsbipWin2, readDriver ?? (() => Driver()),
                isInUse);

        private static ViiperInstallerDecision<ViiperBackendUpdateAction> Decision(
            ViiperBackendUpdateAction action) =>
            new ViiperInstallerDecision<ViiperBackendUpdateAction>(action,
                "SUMMARY", null);

        private static string Ask(string folder, params string[] options)
        {
            string file = Path.Combine(folder, "answer.txt");
            var args = new List<string> { "backend-decision" };
            args.AddRange(options);
            args.AddRange(new[] { "--out", file });
            ViiperInstallerPolicyCommand.Run(args.ToArray());
            return File.ReadAllText(file).Replace("\r\n", "\n");
        }
    }
}
