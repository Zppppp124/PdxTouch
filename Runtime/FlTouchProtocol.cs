// FLTouch control requests and layout detection adapted from MuNET-OSS/AquaMai (233fa2e).
using System;

#nullable enable
namespace PdxTouch
{
    /// <summary>Wire format advertised by the FLTouch HID descriptor for report 2.</summary>
    public enum FlTouchLayout
    {
        /// <summary>Six ten-byte contacts with width and height.</summary>
        Eraser,
        /// <summary>Ten six-byte contacts with a status byte and no contact dimensions.</summary>
        Compact
    }

    /// <summary>Performs one synchronous control request on a host-owned connection.</summary>
    /// <param name="requestType">USB request direction, type and recipient.</param>
    /// <param name="request">USB request code.</param>
    /// <param name="value">Feature report or descriptor selector.</param>
    /// <param name="index">Interface or descriptor index.</param>
    /// <param name="buffer">Transfer storage borrowed for this call.</param>
    /// <param name="offset">Start of the transfer in the buffer.</param>
    /// <param name="count">Requested byte count.</param>
    /// <param name="transferred">Actual byte count.</param>
    /// <returns>True when the host completed the request.</returns>
    public delegate bool FlTouchControlTransfer(byte requestType, byte request, ushort value, ushort index,
        byte[] buffer, int offset, int count, out int transferred);

    /// <summary>FLTouch negotiation for a single open connection. The host owns all I/O.</summary>
    public static class FlTouchProtocol
    {
        /// <summary>Default USB vendor for FLTouch.</summary>
        public const ushort VendorId = 0x227D;
        /// <summary>Default USB product for FLTouch.</summary>
        public const ushort ProductId = 0x0103;
        /// <summary>Interface carrying the digitizer reports.</summary>
        public const byte InterfaceNumber = 0;
        /// <summary>Default interrupt IN endpoint on the digitizer interface.</summary>
        public const byte EndpointId = 0x81;
        /// <summary>FLTouch contact lifetime used by both host adapters.</summary>
        public const int TimeoutMilliseconds = 100;
        /// <summary>Bound the memory used by device-supplied descriptor lengths.</summary>
        internal const int MaxDescriptorLength = 4096;
        /// <summary>Request size when the configuration lacks a usable length.</summary>
        private const int DefaultDescriptorLength = 1024;

        /// <summary>Enables multi-touch and probes the layout anew on each connection.</summary>
        /// <param name="transfer">Host callback for the already opened interface zero.</param>
        /// <param name="detail">Description of the selected layout or reason for the Eraser fallback.</param>
        /// <returns>The detected layout, defaulting to Eraser if optional descriptor reads fail.</returns>
        /// <exception cref="ArgumentNullException">No transport callback was supplied.</exception>
        /// <exception cref="InvalidOperationException">A mandatory feature request failed.</exception>
        public static FlTouchLayout Initialize(FlTouchControlTransfer transfer, out string detail)
        {
            if (transfer == null)
            {
                throw new ArgumentNullException(nameof(transfer));
            }

            var info = new byte[2];
            if (!transfer(0xA1, 0x01, 0x0303, InterfaceNumber, info, 0, info.Length, out var size)
                || size != info.Length || info[0] != 3)
            {
                throw new InvalidOperationException("FLTouch capability report query failed.");
            }

            var mode = new byte[] { 4, 2, 0 };
            if (!transfer(0x21, 0x09, 0x0304, InterfaceNumber, mode, 0, mode.Length, out size)
                || size != mode.Length)
            {
                throw new InvalidOperationException("FLTouch multiple input mode setup failed.");
            }

            var descriptor = new byte[ReadDescriptorLength(transfer)];
            if (!transfer(0x81, 0x06, 0x2200, InterfaceNumber, descriptor, 0, descriptor.Length, out size))
            {
                detail = "read-failed,fallback=Eraser";
                return FlTouchLayout.Eraser;
            }
            if (FlTouchDescriptor.TryParse(descriptor, size, out var layout, out detail))
            {
                return layout;
            }
            detail += ",fallback=Eraser";
            return FlTouchLayout.Eraser;
        }

        /// <summary>Finds the report descriptor size in the USB configuration for interface zero.</summary>
        /// <param name="transfer">Control transfer callback.</param>
        /// <returns>A bounded report request size.</returns>
        private static int ReadDescriptorLength(FlTouchControlTransfer transfer)
        {
            var header = new byte[9];
            if (!transfer(0x80, 0x06, 0x0200, 0, header, 0, header.Length, out var size)
                || size != header.Length || header[1] != 2)
            {
                return DefaultDescriptorLength;
            }
            var total = header[2] | (header[3] << 8);
            if (total < header.Length || total > MaxDescriptorLength)
            {
                return DefaultDescriptorLength;
            }
            var config = new byte[total];
            if (!transfer(0x80, 0x06, 0x0200, 0, config, 0, total, out size) || size > total)
            {
                return DefaultDescriptorLength;
            }
            var selected = false;
            for (var pos = 0; pos + 2 <= size;)
            {
                var length = config[pos];
                if (length < 2 || pos + length > size)
                {
                    break;
                }
                var type = config[pos + 1];
                if (type == 4)
                {
                    selected = length >= 9 && config[pos + 2] == InterfaceNumber;
                }
                else if (selected && type == 0x21 && length >= 9)
                {
                    var entries = config[pos + 5];
                    for (var i = 0; i < entries && 9 + 3 * i <= length; i++)
                    {
                        var entry = pos + 6 + 3 * i;
                        if (config[entry] == 0x22)
                        {
                            var result = config[entry + 1] | (config[entry + 2] << 8);
                            return result > 0 && result <= MaxDescriptorLength ? result : DefaultDescriptorLength;
                        }
                    }
                }
                pos += length;
            }
            return DefaultDescriptorLength;
        }
    }
}
