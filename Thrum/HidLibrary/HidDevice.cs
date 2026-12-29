using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.IO;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Microsoft.Win32.SafeHandles;
namespace DS4Windows
{
    public class HidDevice : IDisposable
    {
        public enum ReadStatus
        {
            Success = 0,
            WaitTimedOut = 1,
            WaitFail = 2,
            NoDataRead = 3,
            ReadError = 4,
            NotConnected = 5
        }

        private readonly string _description;
        private readonly string _devicePath;
        private readonly string _parentPath;
        private readonly HidDeviceAttributes _deviceAttributes;

        private readonly HidDeviceCapabilities _deviceCapabilities;
        //private bool _monitorDeviceEvents;
        private string serial = null;
        private SafeFileHandle safeReadHandle;
        private readonly object handleLock = new object();
        private bool isOpen;
        private bool isExclusive;
        private const string BLANK_SERIAL = "00:00:00:00:00:00";

        /// <summary>For tests: a device that is open already.</summary>
        internal HidDevice(SafeFileHandle openHandle, string devicePath)
        {
            _devicePath = devicePath;
            safeReadHandle = openHandle;
            isOpen = openHandle != null;
        }

        /// <summary>For tests: runs just before a read is handed to Windows.
        /// </summary>
        internal Action BeforeSubmit { get; set; }

        /// <summary>For tests: runs when Windows has given back a request that
        /// was cancelled.</summary>
        internal Action Cancelled { get; set; }

        internal HidDevice(string devicePath, string description = null, string parentPath = null)
        {
            _devicePath = devicePath;
            _description = description;
            _parentPath = parentPath;

            try
            {
                var hidHandle = OpenHandle(_devicePath, false, enumerate: true);

                _deviceAttributes = GetDeviceAttributes(hidHandle);
                _deviceCapabilities = GetDeviceCapabilities(hidHandle);

                hidHandle.Close();
            }
            catch (Exception exception)
            {
                Console.WriteLine(exception.Message);
                throw new Exception(string.Format("Error querying HID device '{0}'.", devicePath), exception);
            }
        }

        public SafeFileHandle SafeReadHandle { get => safeReadHandle; private set => safeReadHandle = value; }
        public bool IsOpen { get => isOpen; private set => isOpen = value; }
        public bool IsExclusive { get => isExclusive; private set => isExclusive = value; }
        public bool IsConnected { get { return HidDevices.IsConnected(_devicePath); } }
        public string Description { get { return _description; } }
        public HidDeviceCapabilities Capabilities { get { return _deviceCapabilities; } }
        public HidDeviceAttributes Attributes { get { return _deviceAttributes; } }
        public string DevicePath { get { return _devicePath; } }
        public string ParentPath { get => _parentPath; }

        public override string ToString()
        {
            return string.Format("VendorID={0}, ProductID={1}, Version={2}, DevicePath={3}",
                                _deviceAttributes.VendorHexId,
                                _deviceAttributes.ProductHexId,
                                _deviceAttributes.Version,
                                _devicePath);
        }

        public void OpenDevice(bool exclusive)
        {
            lock (handleLock)
            {
                if (IsOpen) return;
                // DS4 Bluetooth audio is a distinct HID file session in
                // every working Windows reference. Keep the primary
                // handle shareable inside this HidHide-protected process
                // so the dedicated audio session can coexist with input.
                bool openExclusive = exclusive && !IsSonyBluetoothDualShock4();
                try
                {
                    if (safeReadHandle == null || safeReadHandle.IsClosed || safeReadHandle.IsInvalid)
                    {
                        safeReadHandle?.Dispose();
                        safeReadHandle = OpenHandle(_devicePath,
                            openExclusive,
                            enumerate: false);
                    }
                }
                catch (Exception exception)
                {
                    IsOpen = false;
                    IsExclusive = false;
                    throw new Exception("Error opening HID device.", exception);
                }

                IsOpen = safeReadHandle != null && !safeReadHandle.IsClosed && !safeReadHandle.IsInvalid;
                // How the handle was opened, not what was asked for. A Bluetooth
                // DS4 counted as exclusive, so the warning that games may see it
                // next to the virtual controller never came.
                IsExclusive = IsOpen && openExclusive;
            }
        }

        internal bool TryOpenDedicatedAudioHandle(out SafeFileHandle handle)
        {
            handle = null;
            if (!IsSonyBluetoothDualShock4())
            {
                return false;
            }

            try
            {
                handle = OpenHandle(_devicePath, isExclusive: false,
                    enumerate: false);
                if (handle == null || handle.IsClosed || handle.IsInvalid)
                {
                    handle?.Dispose();
                    handle = null;
                    return false;
                }
                return true;
            }
            catch
            {
                handle?.Dispose();
                handle = null;
                return false;
            }
        }

        private bool IsSonyBluetoothDualShock4()
        {
            if (_deviceAttributes?.VendorId != 0x054C ||
                (_deviceAttributes.ProductId != 0x05C4 &&
                 _deviceAttributes.ProductId != 0x09CC))
            {
                return false;
            }

            return _devicePath.IndexOf("00001124-0000-1000-8000-00805f9b34fb",
                StringComparison.OrdinalIgnoreCase) >= 0 ||
                _devicePath.IndexOf("_VID&0002054c_",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void CloseDevice()
        {
            SafeFileHandle handle;
            lock (handleLock)
            {
                handle = safeReadHandle;
                safeReadHandle = null;
                IsOpen = false;
                IsExclusive = false;
            }

            if (handle == null)
            {
                return;
            }

            try
            {
                if (!handle.IsClosed && !handle.IsInvalid)
                {
                    NativeMethods.CancelIoEx(handle.DangerousGetHandle(), IntPtr.Zero);
                }
            }
            finally
            {
                handle?.Dispose();
            }
        }

        public void Dispose()
        {
            CloseDevice();
            GC.SuppressFinalize(this);
        }

        public void CancelIO()
        {
            lock (handleLock)
            {
                if (IsOpen && safeReadHandle != null && !safeReadHandle.IsClosed && !safeReadHandle.IsInvalid)
                {
                    NativeMethods.CancelIoEx(safeReadHandle.DangerousGetHandle(), IntPtr.Zero);
                }
            }
        }

        [Obsolete("Unused.")]
        public bool ReadInputReport(byte[] data)
        {
            if (SafeReadHandle == null)
                SafeReadHandle = OpenHandle(_devicePath, true, enumerate: false);
            return NativeMethods.HidD_GetInputReport(SafeReadHandle, data, data.Length);
        }

        public bool WriteFeatureReport(byte[] data)
        {
            bool result = false;
            if (IsOpen && SafeReadHandle != null)
            {
                result = NativeMethods.HidD_SetFeature(SafeReadHandle, data, data.Length);
            }

            return result;
        }

        private static HidDeviceAttributes GetDeviceAttributes(SafeFileHandle hidHandle)
        {
            var deviceAttributes = default(NativeMethods.HIDD_ATTRIBUTES);
            deviceAttributes.Size = Marshal.SizeOf(deviceAttributes);
            NativeMethods.HidD_GetAttributes(hidHandle.DangerousGetHandle(), ref deviceAttributes);
            return new HidDeviceAttributes(deviceAttributes);
        }

        private static HidDeviceCapabilities GetDeviceCapabilities(SafeFileHandle hidHandle)
        {
            var capabilities = default(NativeMethods.HIDP_CAPS);
            var preparsedDataPointer = default(IntPtr);

            if (!NativeMethods.HidD_GetPreparsedData(hidHandle.DangerousGetHandle(), ref preparsedDataPointer))
                return new HidDeviceCapabilities(capabilities);

            NativeMethods.HidP_GetCaps(preparsedDataPointer, ref capabilities);
            NativeMethods.HidD_FreePreparsedData(preparsedDataPointer);

            return new HidDeviceCapabilities(capabilities);
        }

        [Obsolete("Unused.")]
        public void flush_Queue()
        {
            if (SafeReadHandle != null)
            {
                NativeMethods.HidD_FlushQueue(SafeReadHandle);
            }
        }

        /// <summary>
        /// Takes a reference on the open handle for one read or write. These
        /// used to re-read <see cref="SafeReadHandle"/> several times and, once
        /// another thread had closed the device, quietly reopen it exclusively
        /// (a handle nobody owned, so the pad could not be opened again until
        /// restart) or dereference null on the input thread, which ended the
        /// process. With the reference held, CloseDevice's CancelIoEx still
        /// cancels the pending request and the real close waits for the release.
        /// </summary>
        private bool TryAcquireHandle(out SafeFileHandle handle)
        {
            lock (handleLock)
            {
                handle = safeReadHandle;
                if (handle == null || handle.IsClosed || handle.IsInvalid)
                {
                    handle = null;
                    return false;
                }

                bool added = false;
                handle.DangerousAddRef(ref added);
                if (!added)
                {
                    handle = null;
                    return false;
                }

                return true;
            }
        }

        /// <summary>
        /// Call once a request is pending. CloseDevice cancels what it finds; one
        /// that was submitted just after that found nobody to cancel it, and a
        /// read without a timeout then waited for a report that never came.
        /// CloseDevice clears the handle before it cancels, so one of the two
        /// always sees the request. No lock here: waiting for one can throw on an
        /// interrupted thread and leave the request pending.
        /// </summary>
        private unsafe void CancelIfClosed(SafeFileHandle handle, NativeOverlapped* request)
        {
            if (!ReferenceEquals(Volatile.Read(ref safeReadHandle), handle))
            {
                NativeMethods.CancelIoEx(handle.DangerousGetHandle(), (IntPtr)request);
            }
        }

        /// <summary>
        /// Takes a pending request back. Until this returns, Windows may write to
        /// the request and its buffer, so both must stay where they are.
        /// </summary>
        private unsafe void CancelAndDrain(SafeFileHandle handle, NativeOverlapped* request)
        {
            NativeMethods.CancelIoEx(handle.DangerousGetHandle(), (IntPtr)request);
            PInvoke.GetOverlappedResult(handle, in *request, out _, true);
            Cancelled?.Invoke();
        }

        private const int ErrorDeviceNotConnected = 1167;

        public unsafe ReadStatus ReadFile(Span<byte> inputBuffer, uint timeout = uint.MaxValue)
        {
            if (!TryAcquireHandle(out SafeFileHandle handle))
            {
                // Callers read the last error to tell a disconnect from a fault.
                Marshal.SetLastPInvokeError(ErrorDeviceNotConnected);
                return ReadStatus.NotConnected;
            }

            try
            {
                using AutoResetEvent wait = new(false);

                var ov = new NativeOverlapped { EventHandle = wait.SafeWaitHandle.DangerousGetHandle() };

                BeforeSubmit?.Invoke();
                fixed (byte* buffer = inputBuffer)
                {
                    if (NativeMethods.ReadFilePinned(
                        handle.DangerousGetHandle(), buffer,
                        (uint)inputBuffer.Length, null, &ov))
                    {
                        return ReadStatus.Success;
                    }

                    if (Marshal.GetLastWin32Error() !=
                        (uint)WIN32_ERROR.ERROR_IO_PENDING)
                    {
                        return ReadStatus.ReadError;
                    }

                    CancelIfClosed(handle, &ov);
                    if (!PInvoke.GetOverlappedResultEx(handle, ov, out _,
                        timeout, false))
                    {
                        uint error = (uint)Marshal.GetLastWin32Error();
                        if (ov.InternalLow == (IntPtr)NativeMethods.STATUS_PENDING)
                        {
                            CancelAndDrain(handle, &ov);
                        }

                        // The drain above can overwrite the error the caller reads.
                        Marshal.SetLastPInvokeError((int)error);
                        return error == NativeMethods.WAIT_TIMEOUT ?
                            ReadStatus.WaitTimedOut : ReadStatus.ReadError;
                    }

                    return ReadStatus.Success;
                }
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        public bool WriteOutputReportViaControl(byte[] outputBuffer)
        {
            if (!TryAcquireHandle(out SafeFileHandle handle))
            {
                return false;
            }

            try
            {
                return NativeMethods.HidD_SetOutputReport(handle, outputBuffer, outputBuffer.Length);
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        // Bound for writes whose caller passes a timeout of 0; see below.
        private const uint ZeroTimeoutWriteWaitMs = 500;

        public unsafe bool WriteOutputReportViaInterrupt(byte[] outputBuffer, int timeout)
        {
            return WriteOutputReportViaInterrupt(outputBuffer,
                outputBuffer?.Length ?? 0, timeout);
        }

        public unsafe bool WriteOutputReportViaInterrupt(byte[] outputBuffer,
            int reportLength, int timeout)
        {
            return WriteOutputReportViaInterrupt(outputBuffer, reportLength,
                timeout, out _);
        }

        public unsafe bool WriteOutputReportViaInterrupt(byte[] outputBuffer,
            int timeout, out int win32Error)
        {
            return WriteOutputReportViaInterrupt(outputBuffer,
                outputBuffer?.Length ?? 0, timeout, out win32Error);
        }

        /// <summary>
        /// The one implementation. The overloads above differ only in whether
        /// the caller wants the Win32 error; the audio-haptics streamer logs it
        /// to tell a congested Bluetooth link apart from a disconnect, and
        /// duplicating this overlapped write to add that parameter would leave
        /// two copies of the cancel-and-drain path free to drift.
        /// </summary>
        public unsafe bool WriteOutputReportViaInterrupt(byte[] outputBuffer,
            int reportLength, int timeout, out int win32Error)
        {
            if (outputBuffer == null || reportLength <= 0 ||
                reportLength > outputBuffer.Length)
            {
                // Nothing was submitted, so there is no Win32 error to report;
                // GetLastWin32Error() here would return whatever unrelated call
                // happened to fail last.
                win32Error = (int)WIN32_ERROR.ERROR_INVALID_PARAMETER;
                return false;
            }
            if (!TryAcquireHandle(out SafeFileHandle handle))
            {
                win32Error = ErrorDeviceNotConnected;
                return false;
            }

            try
            {
                return WriteOutputReportViaInterrupt(handle, outputBuffer,
                    reportLength, timeout, out win32Error);
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        private unsafe bool WriteOutputReportViaInterrupt(SafeFileHandle handle,
            byte[] outputBuffer, int reportLength, int timeout, out int win32Error)
        {
            using AutoResetEvent wait = new(false);
            var ov = new NativeOverlapped { EventHandle = wait.SafeWaitHandle.DangerousGetHandle() };

            fixed (byte* buffer = outputBuffer)
            {
                if (NativeMethods.WriteFilePinned(
                    handle.DangerousGetHandle(), buffer,
                    (uint)reportLength, null, &ov))
                {
                    win32Error = 0;
                    return true;
                }

                uint pendingError = (uint)Marshal.GetLastWin32Error();
                if (pendingError != (uint)WIN32_ERROR.ERROR_IO_PENDING)
                {
                    win32Error = (int)pendingError;
                    return false;
                }

                CancelIfClosed(handle, &ov);
                // The Switch Pro and Joy-Con drivers pass 0, which upstream
                // treated as "wait for the write" (it ignored the timeout). A
                // zero wait here returned while the write was still pending,
                // so their setup commands were reported as failed.
                uint waitMilliseconds = timeout < 0 ? uint.MaxValue :
                    timeout == 0 ? ZeroTimeoutWriteWaitMs : (uint)timeout;
                if (!PInvoke.GetOverlappedResultEx(handle, ov, out _,
                    waitMilliseconds, false))
                {
                    uint error = (uint)Marshal.GetLastWin32Error();
                    // Cancel and drain whenever the kernel still owns the
                    // request, not only on WAIT_TIMEOUT: the OVERLAPPED and the
                    // pinned buffer live on this stack frame.
                    if (ov.InternalLow == (IntPtr)NativeMethods.STATUS_PENDING)
                    {
                        CancelAndDrain(handle, &ov);
                    }

                    win32Error = (int)error;
                    return false;
                }

                win32Error = 0;
                return true;
            }
        }

        /// <summary>
        /// Writes one Sony effect report through a fresh, shared, overlapped
        /// HID handle. This intentionally mirrors PadForge's SonyEffectWriter:
        /// the input handle is never used for effects, and a disconnect cannot
        /// leave a stale persistent effect handle behind.
        /// </summary>
        public unsafe bool WriteOutputReportViaSharedOverlapped(
            byte[] outputBuffer, int timeout)
        {
            if (outputBuffer == null || outputBuffer.Length == 0)
            {
                return false;
            }

            using SafeFileHandle effectHandle = OpenHandle(_devicePath,
                isExclusive: false, enumerate: false);
            if (effectHandle == null || effectHandle.IsClosed ||
                effectHandle.IsInvalid)
            {
                return false;
            }

            using AutoResetEvent wait = new(false);
            var ov = new NativeOverlapped
            {
                EventHandle = wait.SafeWaitHandle.DangerousGetHandle()
            };

            fixed (byte* buffer = outputBuffer)
            {
                bool submitted = NativeMethods.WriteFilePinned(
                    effectHandle.DangerousGetHandle(), buffer,
                    (uint)outputBuffer.Length, null, &ov);
                if (!submitted && Marshal.GetLastWin32Error() !=
                    (int)WIN32_ERROR.ERROR_IO_PENDING)
                {
                    return false;
                }

                bool finished = submitted;
                try
                {
                    finished = finished || wait.WaitOne(
                        timeout < 0 ? Timeout.Infinite : timeout);
                }
                finally
                {
                    // Also when the wait throws: the output thread is interrupted
                    // when its controller goes away.
                    if (!finished)
                    {
                        CancelAndDrain(effectHandle, &ov);
                    }
                }

                if (!finished)
                {
                    return false;
                }

                // PadForge drains the OVERLAPPED before closing the one-shot
                // handle even when WriteFile completed synchronously.
                return PInvoke.GetOverlappedResult(
                    effectHandle, ov, out _, true);
            }
        }

        private SafeFileHandle OpenHandle(string devicePathName, bool isExclusive, bool enumerate)
        {
            return PInvoke.CreateFile(
                devicePathName,
                enumerate
                    ? (uint)FILE_ACCESS_RIGHTS.FILE_GENERIC_READ
                    : (uint)(FILE_ACCESS_RIGHTS.FILE_GENERIC_READ | FILE_ACCESS_RIGHTS.FILE_GENERIC_WRITE),
                isExclusive
                    ? 0
                    : FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
                null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OVERLAPPED,
                null
            );
        }

        public bool readFeatureData(byte[] inputBuffer)
        {
            // CloseDevice can close the handle from another thread, and Windows
            // could give its number to something else before the call below.
            if (!TryAcquireHandle(out SafeFileHandle handle))
            {
                return false;
            }

            try
            {
                return NativeMethods.HidD_GetFeature(handle.DangerousGetHandle(), inputBuffer, inputBuffer.Length);
            }
            finally
            {
                handle.DangerousRelease();
            }
        }

        public void resetSerial()
        {
            serial = null;
        }

        public string ReadSerial(byte featureID = 18)
        {
            if (serial != null)
                return serial;

            // Some devices don't have MAC address (especially gamepads with USB only suports in PC). If the serial number reading fails 
            // then use dummy zero MAC address, because there is a good chance the gamepad stll works in DS4Windows app (the code would throw
            // an index out of bounds exception anyway without IF-THEN-ELSE checks after trying to read a serial number).

            if (Capabilities.InputReportByteLength == 64)
            {
                byte[] buffer = new byte[64];
                //buffer[0] = 18;
                buffer[0] = featureID;
                if (readFeatureData(buffer))
                    serial = String.Format("{0:X02}:{1:X02}:{2:X02}:{3:X02}:{4:X02}:{5:X02}",
                        buffer[6], buffer[5], buffer[4], buffer[3], buffer[2], buffer[1]);
            }
            else
            {
                byte[] buffer = new byte[126];
#if WIN64
                ulong bufferLen = 126;
#else
                uint bufferLen = 126;
#endif
                if (NativeMethods.HidD_GetSerialNumberString(SafeReadHandle.DangerousGetHandle(), buffer, bufferLen))
                {
                    string MACAddr = System.Text.Encoding.Unicode.GetString(buffer).Replace("\0", string.Empty).ToUpper();
                    if (MACAddr.Length == 12)
                    {
                        MACAddr = $"{MACAddr[0]}{MACAddr[1]}:{MACAddr[2]}{MACAddr[3]}:{MACAddr[4]}{MACAddr[5]}:{MACAddr[6]}{MACAddr[7]}:{MACAddr[8]}{MACAddr[9]}:{MACAddr[10]}{MACAddr[11]}";
                        serial = MACAddr;
                    }
                }
            }

            // If serial# reading failed then generate a dummy MAC address based on HID device path (WinOS generated runtime unique value based on connected usb port and hub or BT channel).
            // The device path remains the same as long the gamepad is always connected to the same usb/BT port, but may be different in other usb ports. Therefore this value is unique
            // as long the same device is always connected to the same usb port.
            if (serial == null)
            {
                // Expected for some controllers (the comment above), so this is
                // information in plain words rather than a warning on every
                // connect of those controllers.
                AppLogger.LogToGui($"This controller ({this._deviceAttributes.VendorHexId}/{this._deviceAttributes.ProductHexId}) does not report a serial number, so it is recognised by the USB port or Bluetooth pairing it uses. Keep using the same port so a linked profile still finds it.", false);
                serial = GenerateFakeHwSerial();
            }

            return serial;
        }

        public string GenerateFakeHwSerial()
        {
            string MACAddr = string.Empty;

            try
            {
                // Substring: \\?\hid#vid_054c&pid_09cc&mi_03#7&1f882A25&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030} -> \\?\hid#vid_054c&pid_09cc&mi_03#7&1f882A25&0&0001#
                int endPos = this.DevicePath.LastIndexOf('{');
                if (endPos < 0)
                    endPos = this.DevicePath.Length;

                // String array: \\?\hid#vid_054c&pid_09cc&mi_03#7&1f882A25&0&0001# -> [0]=\\?\hidvid_054c, [1]=pid_09cc, [2]=mi_037, [3]=1f882A25, [4]=0, [5]=0001
                string[] devPathItems = this.DevicePath.Substring(0, endPos).Replace("#", "").Replace("-", "").Replace("{", "").Replace("}", "").Split('&');

                if (devPathItems.Length >= 3)
                    MACAddr = devPathItems[devPathItems.Length - 3].ToUpper()                   // 1f882A25
                              + devPathItems[devPathItems.Length - 2].ToUpper()                 // 0
                              + devPathItems[devPathItems.Length - 1].TrimStart('0').ToUpper(); // 0001 -> 1
                else if (devPathItems.Length >= 1)
                    // Device and usb hub and port identifiers missing in devicePath string. Fallback to use vendor and product ID values and 
                    // take a number from the last part of the devicePath. Hopefully the last part is a usb port number as it usually should be.
                    MACAddr = this._deviceAttributes.VendorId.ToString("X4")
                              + this._deviceAttributes.ProductId.ToString("X4")
                              + devPathItems[devPathItems.Length - 1].TrimStart('0').ToUpper();

                if (!string.IsNullOrEmpty(MACAddr))
                {
                    MACAddr = MACAddr.PadRight(12, '0');
                    MACAddr = $"{MACAddr[0]}{MACAddr[1]}:{MACAddr[2]}{MACAddr[3]}:{MACAddr[4]}{MACAddr[5]}:{MACAddr[6]}{MACAddr[7]}:{MACAddr[8]}{MACAddr[9]}:{MACAddr[10]}{MACAddr[11]}";
                }
                else
                    // Hmm... Shold never come here. Strange format in devicePath because all identifier items of devicePath string are missing.
                    //serial = BLANK_SERIAL;
                    MACAddr = BLANK_SERIAL;
            }
            catch (Exception e)
            {
                AppLogger.LogToGui($"ERROR: Failed to generate runtime MAC address from device path {this.DevicePath}. {e.Message}", true);
                //serial = BLANK_SERIAL;
                MACAddr = BLANK_SERIAL;
            }

            return MACAddr;
        }
    }
}
