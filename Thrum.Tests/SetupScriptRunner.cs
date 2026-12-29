using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// Runs single functions of extras/install-viiper-backend.ps1 in Windows
    /// PowerShell. The script itself is never run: the functions are taken out
    /// of its syntax tree, and the caller replaces every command that would
    /// look at or change this PC.
    /// </summary>
    internal static class SetupScriptRunner
    {
        internal static string ScriptPath => Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(ThisFile()), "..", "extras",
            "install-viiper-backend.ps1"));

        /// <param name="functions">Names of the functions to take over.</param>
        /// <param name="body">Stand-ins and the calls, as PowerShell.</param>
        internal static string Run(string[] functions, string body)
        {
            string folder = Path.Combine(Path.GetTempPath(),
                "thrum-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string source = ScriptPath;
                string file = Path.Combine(folder, "run.ps1");
                File.WriteAllText(file, $@"
$ErrorActionPreference = 'Stop'
# As the script does. Tests started from PowerShell 7 hand its module folders
# down, and Windows PowerShell cannot load Get-Acl or Get-FileHash from there.
$env:PSModulePath = ""$PSHOME\Modules""
# No program of this PC may be found through these.
$env:ProgramFiles = '{folder}'
$env:PATH = ""$env:SystemRoot\System32""
$errors = $null
$tree = [Management.Automation.Language.Parser]::ParseFile('{source}', [ref]$null, [ref]$errors)
if ($errors) {{ throw $errors[0].Message }}
foreach ($name in '{string.Join("','", functions)}') {{
    $function = $tree.Find({{ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -eq $name }}, $true)
    if (-not $function) {{ throw ""no function $name"" }}
    . ([scriptblock]::Create($function.Extent.Text))
}}
function Write-SetupLog([string]$message) {{ }}
{body}
", new UTF8Encoding(true));

                using Process process = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory,
                        @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass " +
                        "-File \"" + file + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                var error = process.StandardError.ReadToEndAsync();
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, error.Result + output);
                return output.Trim();
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static string ThisFile([CallerFilePath] string path = null) =>
            path;
    }
}
