using System;

#nullable enable
namespace PdxTouch
{
    /// <summary>Immutable PDX connection parameters. The host owns discovery, I/O and retries.</summary>
    public sealed class UsbConnectionOptions
    {
        /// <summary>Gets the USB vendor filter.</summary>
        public ushort VendorId { get; }
        /// <summary>Gets the USB product filter.</summary>
        public ushort ProductId { get; }
        /// <summary>Gets the device path or serial selector. Empty selects the first match.</summary>
        public string Identifier { get; }
        /// <summary>Gets the optional interface filter.</summary>
        public byte? InterfaceNumber { get; }
        /// <summary>Gets the optional input endpoint override.</summary>
        public byte? EndpointId { get; }
        /// <summary>Gets the transport timeout in milliseconds, independent of touch expiry.</summary>
        public int ReadTimeoutMs { get; }
        /// <summary>Gets the requested WinUSB automatic suspend policy.</summary>
        public bool AutoSuspend { get; }

        /// <summary>Creates a connection policy with standard PDX defaults.</summary>
        /// <param name="vendorId">USB vendor filter.</param>
        /// <param name="productId">USB product filter.</param>
        /// <param name="identifier">Serial number or path.</param>
        /// <param name="interfaceNumber">Optional USB interface filter.</param>
        /// <param name="endpointId">Optional nonzero IN endpoint on a pinned interface.</param>
        /// <param name="readTimeoutMs">Positive USB read timeout.</param>
        /// <param name="autoSuspend">Requested device power policy.</param>
        /// <exception cref="ArgumentOutOfRangeException">Invalid interface, timeout or endpoint address.</exception>
        /// <exception cref="ArgumentException">An endpoint has no matching interface filter.</exception>
        public UsbConnectionOptions(ushort vendorId = 0x3356, ushort productId = 0x3003, string? identifier = null,
            byte? interfaceNumber = null, byte? endpointId = null, int readTimeoutMs = 100, bool autoSuspend = false)
        {
            if (interfaceNumber > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(interfaceNumber));
            }
            if (readTimeoutMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(readTimeoutMs));
            }
            if (endpointId < 0x81 || endpointId > 0x8F)
            {
                throw new ArgumentOutOfRangeException(nameof(endpointId));
            }
            if (endpointId.HasValue && !interfaceNumber.HasValue)
            {
                throw new ArgumentException("An endpoint override requires a pinned interface.");
            }
            VendorId = vendorId;
            ProductId = productId;
            Identifier = identifier?.Trim() ?? string.Empty;
            InterfaceNumber = interfaceNumber;
            EndpointId = endpointId;
            ReadTimeoutMs = readTimeoutMs;
            AutoSuspend = autoSuspend;
        }
    }
}
