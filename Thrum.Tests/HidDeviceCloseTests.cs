using DS4Windows;
using Microsoft.Win32.SafeHandles;
using System;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DS4WindowsTests;

/// <summary>
/// Reading from a controller while another thread closes it. A private pipe
/// stands in for the controller, so the real Windows calls run.
/// </summary>
[TestClass]
public class HidDeviceCloseTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [TestMethod]
    [Timeout(15000)]
    public void ClosingEndsAReadThatIsWaiting()
    {
        using var pipe = new PrivatePipe();
        var hid = new HidDevice(pipe.Client, pipe.Name);
        Task<HidDevice.ReadStatus> read = Task.Factory.StartNew(
            () => hid.ReadFile(new byte[8]), TaskCreationOptions.LongRunning);
        Assert.IsFalse(read.Wait(200), "Nothing was sent, so the read waits.");

        hid.CloseDevice();

        Assert.IsTrue(read.Wait(Watchdog));
        Assert.AreEqual(HidDevice.ReadStatus.ReadError, read.Result);
        pipe.AssertClientClosed();
    }

    [TestMethod]
    [Timeout(15000)]
    public void AReadThatStartsWhileTheDeviceClosesDoesNotWaitForever()
    {
        using var pipe = new PrivatePipe();
        var hid = new HidDevice(pipe.Client, pipe.Name);
        // The close runs between taking the handle and asking Windows for data:
        // too early for its cancel to find anything.
        hid.BeforeSubmit = hid.CloseDevice;

        Task<HidDevice.ReadStatus> read = Task.Factory.StartNew(
            () => hid.ReadFile(new byte[8]), TaskCreationOptions.LongRunning);

        Assert.IsTrue(read.Wait(Watchdog),
            "The controller sends nothing any more, so nothing else ends this read.");
        Assert.AreEqual(HidDevice.ReadStatus.ReadError, read.Result);
        pipe.AssertClientClosed();
    }

    [TestMethod]
    [Timeout(15000)]
    public void AReadThatTimedOutTakesNothingFromTheNextOne()
    {
        using var pipe = new PrivatePipe();
        var hid = new HidDevice(pipe.Client, pipe.Name);
        byte[] polled = Enumerable.Repeat((byte)0xEE, 8).ToArray();
        Assert.AreEqual(HidDevice.ReadStatus.WaitTimedOut, hid.ReadFile(polled, 50));

        byte[] report = { 1, 2, 3, 4, 5, 6, 7, 8 };
        pipe.Server.Write(report, 0, report.Length);
        byte[] next = new byte[8];

        Assert.AreEqual(HidDevice.ReadStatus.Success, hid.ReadFile(next, 2000));
        CollectionAssert.AreEqual(report, next);
        CollectionAssert.AreEqual(Enumerable.Repeat((byte)0xEE, 8).ToArray(), polled);
        hid.CloseDevice();
    }

    [TestMethod]
    [Timeout(15000)]
    public void AnInterruptedWriteIsTakenBackFirst()
    {
        // The output thread is interrupted when its controller goes away. It
        // used to leave a write pending, and Windows finished it in memory that
        // was in use for something else by then.
        string name = "thrum-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 16, 16);
        var hid = new HidDevice(null, @"\\.\pipe\" + name);
        bool takenBack = false;
        bool takenBackInTime = false;
        hid.Cancelled = () => takenBack = true;
        var writer = new Thread(() =>
        {
            try
            {
                // Nobody reads, so this one waits.
                hid.WriteOutputReportViaSharedOverlapped(new byte[64 * 1024], 4000);
            }
            catch (ThreadInterruptedException)
            {
                takenBackInTime = takenBack;
            }
        })
        { IsBackground = true };

        writer.Start();
        server.WaitForConnection();
        Assert.IsFalse(writer.Join(200), "The write waits.");
        writer.Interrupt();

        Assert.IsTrue(writer.Join(1000), "The interrupt still ends the wait.");
        Assert.IsTrue(takenBackInTime);
    }

    private sealed class PrivatePipe : IDisposable
    {
        private const uint GenericReadWrite = 0xC0000000;
        private const uint OpenExisting = 3;
        private const uint FileFlagOverlapped = 0x40000000;

        public PrivatePipe()
        {
            Name = "thrum-test-" + Guid.NewGuid().ToString("N");
            Server = new NamedPipeServerStream(Name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
            // As a controller is opened. File.OpenHandle would tie the handle to
            // the thread pool.
            Client = CreateFileW(@"\\.\pipe\" + Name, GenericReadWrite, 0,
                IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
            Assert.IsFalse(Client.IsInvalid);
            Server.WaitForConnection();
        }

        public string Name { get; }
        public NamedPipeServerStream Server { get; }
        public SafeFileHandle Client { get; }

        public void AssertClientClosed()
        {
            Task<int> end = Server.ReadAsync(new byte[1], 0, 1);
            Assert.IsTrue(end.Wait(Watchdog) && end.Result == 0,
                "The device is still open in Windows.");
        }

        public void Dispose()
        {
            Server.Dispose();
            Client.Dispose();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName,
            uint access, uint share, IntPtr security, uint disposition,
            uint flags, IntPtr template);
    }
}
