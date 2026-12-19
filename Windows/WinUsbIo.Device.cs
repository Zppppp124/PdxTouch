// WinUSB implementation adapted from MuNET-OSS/AquaMai (42d44d0), Apache-2.0. See LICENSE.AquaMai.
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

#nullable enable
namespace PdxTouch.Sdk.Windows
{
    public static partial class WinUsbIo
    {
        /// <summary>One WinUSB interface. Reads, writes and control transfers can overlap.</summary>
        public sealed class Device : ITouchConnection
        {
            /// <summary>Native handle opened for overlapped I/O.</summary>
            private readonly SafeFileHandle _file;
            /// <summary>Interface owned until all pending requests have finished.</summary>
            private readonly IntPtr _winUsb;
            /// <summary>Serializes native submissions with cancellation, never the blocking wait.</summary>
            private readonly object _lifetime = new object();
            /// <summary>Single pending read.</summary>
            private readonly Operation _read = new Operation();
            /// <summary>Single pending write.</summary>
            private readonly Operation _write = new Operation();
            /// <summary>Single pending control request.</summary>
            private readonly Operation _control = new Operation();
            /// <summary>Set before issuing cancellation and releasing the handles.</summary>
            private int _disposeState;
            /// <summary>Cached USB serial string, if any.</summary>
            private string? _serialNumber;
            /// <summary>A failed serial lookup is cached as well.</summary>
            private bool _serialNumberRead;

            /// <summary>Gets the selected bulk or interrupt IN endpoint.</summary>
            public byte InPipeId { get; }
            /// <summary>Gets the selected OUT endpoint, or zero for a read-only device.</summary>
            public byte OutPipeId { get; }
            /// <summary>Gets the maximum IN packet size in bytes.</summary>
            public ushort InPacketSize { get; }
            /// <summary>Gets whether submissions are still accepted.</summary>
            public bool IsOpen => Volatile.Read(ref _disposeState) == 0 && !_file.IsInvalid && !_file.IsClosed;

            /// <inheritdoc/>
            public string? SerialNumber
            {
                get
                {
                    lock (_control)
                    {
                        if (!_serialNumberRead)
                        {
                            _serialNumber = ReadSerialNumber();
                            _serialNumberRead = true;
                        }
                        return _serialNumber;
                    }
                }
            }

            /// <summary>Takes ownership of an initialized file and interface.</summary>
            /// <param name="file">Overlapped file handle.</param>
            /// <param name="winUsb">WinUSB interface handle.</param>
            /// <param name="inPipe">IN endpoint address.</param>
            /// <param name="outPipe">OUT endpoint address or zero.</param>
            /// <param name="inPacketSize">Maximum packet size.</param>
            private Device(SafeFileHandle file, IntPtr winUsb, byte inPipe, byte outPipe, ushort inPacketSize)
            {
                _file = file;
                _winUsb = winUsb;
                InPipeId = inPipe;
                OutPipeId = outPipe;
                InPacketSize = inPacketSize;
            }

            /// <summary>Opens both bulk endpoints for a bidirectional peripheral.</summary>
            /// <param name="devicePath">Present WinUSB interface path.</param>
            /// <returns>An owned connection.</returns>
            /// <exception cref="PlatformNotSupportedException">The host is not running Windows.</exception>
            /// <exception cref="InvalidOperationException">Opening or endpoint selection failed.</exception>
            public static Device Open(string devicePath)
            {
                return OpenCore(devicePath, null, requireWrite: true);
            }

            /// <summary>Opens the requested bulk or interrupt IN endpoint.</summary>
            /// <param name="devicePath">Present WinUSB interface path.</param>
            /// <param name="readPipeId">IN endpoint address.</param>
            /// <returns>An owned connection. An OUT endpoint is optional.</returns>
            /// <exception cref="PlatformNotSupportedException">The host is not running Windows.</exception>
            /// <exception cref="InvalidOperationException">Opening or endpoint selection failed.</exception>
            public static Device Open(string devicePath, byte readPipeId)
            {
                return OpenCore(devicePath, readPipeId, requireWrite: false);
            }

            /// <summary>Queries the default alternate setting and selects the requested endpoints.</summary>
            /// <param name="devicePath">WinUSB interface path.</param>
            /// <param name="readPipeId">Optional IN endpoint address.</param>
            /// <param name="requireWrite">Require an OUT endpoint.</param>
            /// <returns>An initialized device.</returns>
            private static Device OpenCore(string devicePath, byte? readPipeId, bool requireWrite)
            {
                if (Environment.OSVersion.Platform != PlatformID.Win32NT)
                {
                    throw new PlatformNotSupportedException("WinUSB requires Windows.");
                }
                var file = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                if (file.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    file.Dispose();
                    throw new InvalidOperationException($"CreateFile failed ({error}).");
                }

                if (!WinUsb_Initialize(file, out var winUsb))
                {
                    var err = Marshal.GetLastWin32Error();
                    file.Dispose();
                    throw new InvalidOperationException($"WinUsb_Initialize failed ({err}).");
                }

                try
                {
                    if (!WinUsb_QueryInterfaceSettings(winUsb, 0, out var desc))
                    {
                        throw new InvalidOperationException($"WinUsb_QueryInterfaceSettings failed ({Marshal.GetLastWin32Error()})");
                    }

                    byte inPipe = 0, outPipe = 0;
                    ushort inPacket = 0;
                    for (byte i = 0; i < desc.bNumEndpoints; i++)
                    {
                        if (!WinUsb_QueryPipe(winUsb, 0, i, out var pipe))
                        {
                            throw new InvalidOperationException($"WinUsb_QueryPipe failed ({Marshal.GetLastWin32Error()})");
                        }

                        // PipeType 0 = Control, 1 = Iso, 2 = Bulk, 3 = Interrupt
                        var isDataPipe = readPipeId.HasValue ? pipe.PipeType is 2 or 3 : pipe.PipeType == 2;
                        if (!isDataPipe)
                        {
                            continue;
                        }

                        if (readPipeId.HasValue)
                        {
                            if (pipe.PipeId == readPipeId.Value && (pipe.PipeId & 0x80) != 0)
                            {
                                inPipe = pipe.PipeId;
                                inPacket = pipe.MaximumPacketSize;
                            }
                            else if ((pipe.PipeId & 0x80) == 0)
                            {
                                outPipe = pipe.PipeId;
                            }
                        }
                        else if ((pipe.PipeId & 0x80) != 0)
                        {
                            inPipe = pipe.PipeId;
                            inPacket = pipe.MaximumPacketSize;
                        }
                        else
                        {
                            outPipe = pipe.PipeId;
                        }
                    }

                    if (inPipe == 0)
                    {
                        throw new InvalidOperationException(readPipeId.HasValue
                            ? $"Missing IN endpoint 0x{readPipeId.Value:X2}"
                            : "Missing bulk IN endpoint");
                    }
                    if (requireWrite && outPipe == 0)
                    {
                        throw new InvalidOperationException("Missing bulk OUT endpoint");
                    }

                    return new Device(file, winUsb, inPipe, outPipe, inPacket);
                }
                catch
                {
                    WinUsb_Free(winUsb);
                    file.Dispose();
                    throw;
                }
            }

            /// <inheritdoc/>
            public int Read(byte[] buffer, int offset, int count, int timeoutMs)
            {
                return Transfer(_read, buffer, offset, count, timeoutMs);
            }

            /// <summary>Performs one timed bulk or interrupt write.</summary>
            /// <param name="buffer">Source data.</param>
            /// <param name="offset">Beginning of the transfer.</param>
            /// <param name="count">Requested byte count.</param>
            /// <param name="timeoutMs">Maximum wait, or -1 to wait indefinitely.</param>
            /// <returns>The transferred byte count, or -1 on timeout or failure.</returns>
            /// <exception cref="ArgumentNullException">The source is missing.</exception>
            /// <exception cref="ArgumentOutOfRangeException">The buffer range or timeout is invalid.</exception>
            public int Write(byte[] buffer, int offset, int count, int timeoutMs)
            {
                return OutPipeId == 0 ? -1 : Transfer(_write, buffer, offset, count, timeoutMs);
            }

            /// <inheritdoc/>
            public bool ControlTransfer(byte requestType, byte request, ushort value, ushort index,
                byte[] buffer, int offset, int count, out int lengthTransferred)
            {
                if ((uint)count > ushort.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }
                var setup = new WINUSB_SETUP_PACKET
                {
                    RequestType = requestType,
                    Request = request,
                    Value = value,
                    Index = index,
                    Length = (ushort)count
                };
                var result = Transfer(_control, buffer, offset, count, 1000, setup);
                lengthTransferred = Math.Max(0, result);
                return result >= 0;
            }

            /// <summary>Reuses the event and native layout for the lifetime of one direction.</summary>
            private sealed class Operation : IDisposable
            {
                /// <summary>Signal for the single pending operation, allocated on first use.</summary>
                private ManualResetEvent? _signal;
                /// <summary>Blittable storage pinned only while native I/O is outstanding.</summary>
                internal readonly OVERLAPPED[] Native = new OVERLAPPED[1];

                /// <summary>Resets completed state before starting another transfer.</summary>
                /// <returns>The associated event, owned by this operation.</returns>
                internal ManualResetEvent Prepare()
                {
                    _signal ??= new ManualResetEvent(false);
                    _signal.Reset();
                    Native[0] = new OVERLAPPED { hEvent = _signal.SafeWaitHandle.DangerousGetHandle() };
                    return _signal;
                }

                /// <summary>Closes the event after the driver has completed all outstanding I/O.</summary>
                public void Dispose()
                {
                    _signal?.Dispose();
                }
            }

            /// <summary>Checks bounds before any buffer is exposed to a native pointer.</summary>
            /// <param name="buffer">Borrowed managed buffer.</param>
            /// <param name="offset">First valid byte.</param>
            /// <param name="count">Requested size.</param>
            /// <param name="timeoutMs">Maximum wait or -1.</param>
            private static void ValidateRange(byte[] buffer, int offset, int count, int timeoutMs)
            {
                if (buffer == null)
                {
                    throw new ArgumentNullException(nameof(buffer));
                }
                if (offset < 0 || offset > buffer.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(offset));
                }
                if (count < 0 || count > buffer.Length - offset)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }
                if (timeoutMs < Timeout.Infinite)
                {
                    throw new ArgumentOutOfRangeException(nameof(timeoutMs));
                }
            }

            /// <summary>Submits one request and keeps the managed buffers pinned until completion or cancellation.</summary>
            /// <param name="operation">Read, write or control slot.</param>
            /// <param name="buffer">Transfer data.</param>
            /// <param name="offset">First valid byte.</param>
            /// <param name="count">Requested size.</param>
            /// <param name="timeoutMs">Maximum wait or -1.</param>
            /// <param name="setup">Optional control request.</param>
            /// <returns>Actual bytes, zero for a read timeout, or -1 on failure.</returns>
            private int Transfer(Operation operation, byte[] buffer, int offset, int count, int timeoutMs,
                WINUSB_SETUP_PACKET setup = default)
            {
                ValidateRange(buffer, offset, count, timeoutMs);
                lock (operation)
                {
                    if (!IsOpen)
                    {
                        return -1;
                    }
                    var signal = operation.Prepare();
                    var data = default(GCHandle);
                    var native = GCHandle.Alloc(operation.Native, GCHandleType.Pinned);
                    try
                    {
                        var overlapped = native.AddrOfPinnedObject();
                        var pointer = IntPtr.Zero;
                        if (count > 0)
                        {
                            data = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                            pointer = IntPtr.Add(data.AddrOfPinnedObject(), offset);
                        }
                        uint transferred;
                        lock (_lifetime)
                        {
                            if (!IsOpen)
                            {
                                return -1;
                            }
                            bool completed;
                            if (operation == _read)
                            {
                                completed = WinUsb_ReadPipe(_winUsb, InPipeId, pointer, (uint)count, out transferred, overlapped);
                            }
                            else if (operation == _write)
                            {
                                completed = WinUsb_WritePipe(_winUsb, OutPipeId, pointer, (uint)count, out transferred, overlapped);
                            }
                            else
                            {
                                completed = WinUsb_ControlTransfer(_winUsb, setup, pointer, (uint)count, out transferred, overlapped);
                            }
                            if (completed)
                            {
                                return (int)transferred;
                            }
                            if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING)
                            {
                                return -1;
                            }
                        }

                        bool signaled;
                        try
                        {
                            signaled = signal.WaitOne(timeoutMs);
                        }
                        catch
                        {
                            CancelIoEx(_file, overlapped);
                            GetOverlappedResult(_file, overlapped, out _, true);
                            throw;
                        }
                        if (!signaled)
                        {
                            CancelIoEx(_file, overlapped);
                        }
                        // The request may have completed between WaitOne and CancelIoEx.
                        if (GetOverlappedResult(_file, overlapped, out transferred, true))
                        {
                            return (int)transferred;
                        }
                        var error = Marshal.GetLastWin32Error();
                        return !signaled && operation == _read && error == ERROR_OPERATION_ABORTED && IsOpen ? 0 : -1;
                    }
                    finally
                    {
                        if (data.IsAllocated)
                        {
                            data.Free();
                        }
                        native.Free();
                    }
                }
            }

            /// <inheritdoc/>
            public bool SetAutoSuspend(bool enabled)
            {
                byte value = enabled ? (byte)1 : (byte)0;
                lock (_lifetime)
                {
                    return IsOpen && WinUsb_SetPowerPolicy(_winUsb, WINUSB_AUTO_SUSPEND, 1, ref value);
                }
            }

            /// <summary>Reads a bounded, even-sized USB string descriptor.</summary>
            /// <returns>The serial number, or null when it cannot be read.</returns>
            private string? ReadSerialNumber()
            {
                var deviceDescriptor = new byte[18];
                if (!ControlTransfer(0x80, 0x06, 0x0100, 0, deviceDescriptor, 0, deviceDescriptor.Length,
                        out var length) ||
                    length < deviceDescriptor.Length)
                {
                    return null;
                }

                var serialIndex = deviceDescriptor[16];
                if (serialIndex == 0)
                {
                    return null;
                }

                ushort languageId = 0;
                var languageDescriptor = new byte[4];
                if (ControlTransfer(0x80, 0x06, 0x0300, 0, languageDescriptor, 0, languageDescriptor.Length,
                        out length) &&
                    length >= languageDescriptor.Length)
                {
                    languageId = BitConverter.ToUInt16(languageDescriptor, 2);
                }

                if (languageId == 0)
                {
                    languageId = 0x0409;
                }

                var header = new byte[2];
                if (!ControlTransfer(0x80, 0x06, (ushort)(0x0300 | serialIndex), languageId, header, 0, header.Length,
                        out length) ||
                    length < header.Length || header[0] < header.Length)
                {
                    return null;
                }

                var descriptor = new byte[header[0]];
                if (!ControlTransfer(0x80, 0x06, (ushort)(0x0300 | serialIndex), languageId, descriptor, 0,
                        descriptor.Length, out length) ||
                    length < header.Length || descriptor[1] != 0x03 || descriptor[0] < header.Length
                    || descriptor[0] > length || (descriptor[0] & 1) != 0)
                {
                    return null;
                }

                var charCount = (descriptor[0] - header.Length) / 2;
                return Encoding.Unicode.GetString(descriptor, header.Length, charCount * 2).TrimEnd('\0');
            }

            /// <summary>Interrupts pending requests while leaving the interface open.</summary>
            public void Abort()
            {
                lock (_lifetime)
                {
                    if (IsOpen)
                    {
                        CancelPending();
                    }
                }
            }

            /// <summary>Aborts the data pipes and cancels pending control transfers.</summary>
            private void CancelPending()
            {
                WinUsb_AbortPipe(_winUsb, InPipeId);
                if (OutPipeId != 0)
                {
                    WinUsb_AbortPipe(_winUsb, OutPipeId);
                }
                CancelIoEx(_file, IntPtr.Zero);
            }

            /// <summary>Interrupts all transfers, drains outstanding I/O and frees the interface once.</summary>
            public void Dispose()
            {
                lock (_lifetime)
                {
                    if (Interlocked.Exchange(ref _disposeState, 1) != 0)
                    {
                        return;
                    }
                    CancelPending();
                }
                // No new requests can start. Never wait for the direction locks under _lifetime.
                lock (_read)
                lock (_write)
                lock (_control)
                {
                    _read.Dispose();
                    _write.Dispose();
                    _control.Dispose();
                    WinUsb_Free(_winUsb);
                    _file.Dispose();
                }
            }
        }
    }
}
