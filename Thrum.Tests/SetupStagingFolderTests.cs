using System;
using System.Linq;
using System.Text;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// What elevated setup runs must not be replaceable by a program of the
    /// user between the check and the start. These call the script's own
    /// functions; the elevated run as a whole can only be tried in the VM.
    /// </summary>
    [TestClass]
    public class SetupStagingFolderTests
    {
        private static readonly string[] FolderFunctions =
        {
            "Get-AdminOnlySecurity", "Test-AdminOnlySecurity",
            "New-AdminOnlyFolder", "Test-Administrator",
        };

        [TestMethod]
        public void OnlyAdministratorsAndSystemGetIn()
        {
            string output = SetupScriptRunner.Run(FolderFunctions, @"
Test-AdminOnlySecurity (Get-AdminOnlySecurity)

# An ordinary folder, and ours with one change each.
Test-AdminOnlySecurity (Get-Acl -LiteralPath $PSScriptRoot)
$users = Get-AdminOnlySecurity
$users.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
    (New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-545'), 'Read', 'Allow')))
Test-AdminOnlySecurity $users
$inherits = Get-AdminOnlySecurity
$inherits.SetAccessRuleProtection($false, $false)
Test-AdminOnlySecurity $inherits
$owned = Get-AdminOnlySecurity
$owned.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User)
Test-AdminOnlySecurity $owned");

            Assert.AreEqual("True,False,False,False,False", Lines(output));
        }

        /// <summary>
        /// As administrator (the CI runner) the folder is made and accepted.
        /// Otherwise making it fails, and setup must not go on without it.
        /// </summary>
        [TestMethod]
        public void TheFolderIsProtectedOrSetupStops()
        {
            string output = SetupScriptRunner.Run(FolderFunctions, @"
$path = Join-Path $PSScriptRoot 'staging'
$made = try { New-AdminOnlyFolder $path; $true } catch { $false }
$made -eq (Test-Administrator)
$made -eq (Test-Path -LiteralPath $path)

# A folder somebody else made first is refused.
$taken = Join-Path $PSScriptRoot 'taken'
New-Item -ItemType Directory $taken | Out-Null
try { New-AdminOnlyFolder $taken; 'accepted' } catch { 'refused' }");

            Assert.AreEqual("True,True,refused", Lines(output));
        }

        [TestMethod]
        public void AVerifiedFileCannotBeReplacedWhileItIsOpen()
        {
            string output = SetupScriptRunner.Run(new[] { "Open-VerifiedFile" }, @"
$file = Join-Path $PSScriptRoot 'program.exe'
Copy-Item ""$env:SystemRoot\System32\where.exe"" $file
$digest = (Get-FileHash $file -Algorithm SHA256).Hash

$open = Open-VerifiedFile $file $digest.ToLowerInvariant()
foreach ($attack in { [IO.File]::WriteAllText($file, 'x') },
    { [IO.File]::Delete($file) }, { [IO.File]::Move($file, ""$file.old"") },
    { [IO.Directory]::Move($PSScriptRoot, ""$PSScriptRoot.old"") }) {
    try { & $attack; 'replaced' } catch { 'held' }
}
(Start-Process $file '/?' -Wait -PassThru -WindowStyle Hidden).ExitCode
$open.Dispose()

Add-Content $file 'x'
foreach ($wanted in $digest, '', $null) {
    try { Open-VerifiedFile $file $wanted; 'opened' } catch { 'refused' }
}
# A refused file is not left locked.
[IO.File]::Delete($file)");

            Assert.AreEqual("held,held,held,held,0,refused,refused,refused",
                Lines(output));
        }

        [TestMethod]
        public void SetupUsesWindowsOwnModulesOnly()
        {
            string script = System.IO.File.ReadAllText(SetupScriptRunner.ScriptPath);
            string first = script.Substring(script.IndexOf(
                "$ErrorActionPreference = \"Stop\"", StringComparison.Ordinal));
            int path = first.IndexOf("$env:PSModulePath = \"$PSHOME\\Modules\"",
                StringComparison.Ordinal);
            Assert.IsTrue(path >= 0 && path < first.IndexOf("function ",
                StringComparison.Ordinal));

            string arguments = ViiperSetupScriptPolicy.Arguments(
                new ViiperSetupScriptPolicy.Decision(true, "AllSigned", null,
                    "Example Publisher"), @"C:\setup.ps1");
            string command = Encoding.Unicode.GetString(Convert.FromBase64String(
                arguments.Substring(arguments.LastIndexOf(' ') + 1)));
            StringAssert.StartsWith(command,
                "$env:PSModulePath = \"$PSHOME\\Modules\"\n");
        }

        private static string Lines(string output) => string.Join(",",
            output.Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()));
    }
}
