using System;
using System.Text;
using DS4Windows;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Thrum.Tests
{
    /// <summary>
    /// Three checks that must not take "could not read it" for "there is
    /// nothing": what the backend hosts, what Windows shows, and whether a
    /// virtual device was attached since Windows started.
    /// </summary>
    [TestClass]
    public class FailClosedChecksTests
    {
        [DataTestMethod]
        [DataRow("{}")]
        [DataRow("null")]
        [DataRow("{\"buses\":null}")]
        public void AnAnswerWithoutBusesIsNotAnIdleBackend(string answer)
        {
            Assert.IsFalse(Census(answer, null).Succeeded);
        }

        [DataTestMethod]
        [DataRow("{}")]
        [DataRow("null")]
        [DataRow("{\"devices\":null}")]
        public void ABusWithoutADeviceListIsNotAnEmptyBus(string answer)
        {
            Assert.IsFalse(Census("{\"buses\":[1]}", answer).Succeeded);
        }

        [TestMethod]
        public void EmptyListsStillMeanIdle()
        {
            Assert.IsTrue(Census("{\"buses\":[]}", null).Succeeded);
            Assert.IsTrue(Census("{\"buses\":[1]}", "{\"devices\":[]}").Succeeded);
        }

        private static ViiperBackendCensus Census(string buses, string devices) =>
            new ViiperApiBackendCensusSource(path =>
                path == "bus/list" ? buses : devices).TakeCensus();

        // ---- Hardware IDs --------------------------------------------------

        [TestMethod]
        public void OnlyReadableHardwareIdsCanRuleTheControllerOut()
        {
            Assert.AreEqual(true, Match(122, 0,
                "Something\\Else", ViiperDriverManifest.UdeHostControllerHardwareId));
            Assert.AreEqual(false, Match(122, 0, "USB\\ROOT_HUB30"));

            // 1168: the device has no hardware IDs.
            Assert.AreEqual(false, Match(1168, 0));

            // Access denied, or the device went away in between.
            Assert.IsNull(Match(5, 0));
            Assert.IsNull(Match(122, 5, "USB\\ROOT_HUB30"));
            Assert.IsNull(Match(122, unchecked((int)0xE000020B), "USB\\ROOT_HUB30"));
        }

        private static bool? Match(int sizeError, int readError, params string[] ids)
        {
            byte[] data = Encoding.Unicode.GetBytes(string.Join("\0", ids) + "\0\0");
            return CmTreePnpAbsenceProbe.MatchControllerHardwareId(
                (byte[] buffer, ref int size) =>
                {
                    size = data.Length;
                    if (buffer == null)
                    {
                        return sizeError;
                    }

                    data.CopyTo(buffer, 0);
                    return readError;
                }, out _);
        }

        // ---- Setup: attached since Windows started? ------------------------

        [TestMethod]
        public void SetupSaysUnknownWhenADevicePropertyCannotBeRead()
        {
            string answers = SetupScriptRunner.Run(
                new[] { "Test-UsbipAttachedSinceBoot" }, @"
$boot = Get-Date '2026-01-01 08:00'
$before = $boot.AddHours(-1); $after = $boot.AddHours(1)
function Get-CimInstance { [CmdletBinding()] param([Parameter(Position=0)]$c) @{ LastBootUpTime = $boot } }
function Get-WinEvent { [CmdletBinding()] param($FilterHashtable, $MaxEvents) }
function Get-PnpDevice { [CmdletBinding()] param()
    [pscustomobject]@{ InstanceId = 'ROOT\USB\0000'; HardwareID = @('ROOT\USBIP_WIN2\UDE'); Status = 'OK' }
    [pscustomobject]@{ InstanceId = 'USB\VID_1\A'; HardwareID = @('USB\VID_1'); Status = 'OK' } }
function Get-PnpDeviceProperty { [CmdletBinding()] param($InstanceId, [string[]]$KeyName)
    foreach ($key in $KeyName) {
        $value = $case[$key -replace 'DEVPKEY_Device_', '']
        if ($value -eq 'fails') { Write-Error ""cannot read $key"" }
        else { [pscustomobject]@{ KeyName = $key; Data = $value } } } }
$hub = 'USB\ROOT_HUB30\1'
foreach ($case in @(
    @{ Children = $hub; LastArrivalDate = $before; Parent = 'PCI\1' },
    @{ Children = $hub; LastArrivalDate = $after; Parent = 'PCI\1' },
    @{ Children = $hub; LastArrivalDate = $after; Parent = $hub },
    @{ Children = $hub; LastArrivalDate = $after; LastKnownParent = $hub },
    @{ Children = $hub; Parent = 'PCI\1' },
    @{ Children = 'fails'; LastArrivalDate = $before; Parent = 'PCI\1' },
    @{ Children = $hub; LastArrivalDate = 'fails'; Parent = 'PCI\1' },
    @{ Children = $hub; LastArrivalDate = $after; Parent = 'fails' },
    @{ Children = $hub; LastArrivalDate = $after }
)) { Test-UsbipAttachedSinceBoot }");

            CollectionAssert.AreEqual(new[]
            {
                "no", "no", "yes", "yes", "no",
                "unknown", "unknown", "unknown", "unknown",
            }, answers.Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries), answers);
        }
    }
}
