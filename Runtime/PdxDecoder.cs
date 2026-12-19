// Report layouts and frame semantics adapted from MuNET-OSS/AquaMai (76e4030).
// This version accepts bounded transfers, separates delivery and reuses batch storage.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

#nullable enable
namespace PdxTouch
{
    /// <summary>One contact in unscaled device coordinates.</summary>
    public readonly struct PdxContact
    {
        /// <summary>Gets the device-assigned identifier.</summary>
        public byte Id { get; }
        /// <summary>Gets the raw X coordinate.</summary>
        public ushort X { get; }
        /// <summary>Gets the raw Y coordinate.</summary>
        public ushort Y { get; }
        /// <summary>Gets whether the contact is down under this board's rules.</summary>
        public bool IsPressed { get; }

        /// <summary>Creates a decoded contact.</summary>
        /// <param name="id">Finger identifier.</param>
        /// <param name="x">Raw X coordinate.</param>
        /// <param name="y">Raw Y coordinate.</param>
        /// <param name="isPressed">Whether the finger is down.</param>
        internal PdxContact(byte id, ushort x, ushort y, bool isPressed)
        {
            Id = id;
            X = x;
            Y = y;
            IsPressed = isPressed;
        }
    }

    /// <summary>Receives synchronous updates. Do not retain batches or reenter the decoder.</summary>
    public interface IPdxSink
    {
        /// <summary>Applies one modern slot without replacing other fingers.</summary>
        /// <param name="contact">The changed contact.</param>
        void OnDelta(PdxContact contact);

        /// <summary>Applies only explicit AT32 releases, even from an incomplete frame.</summary>
        /// <param name="contacts">Borrowed release batch in slot order.</param>
        void OnReleases(IReadOnlyList<PdxContact> contacts);

        /// <summary>Replaces all prior fingers with a complete AT32 frame.</summary>
        /// <param name="contacts">Borrowed frame including explicit releases.</param>
        void OnFrame(IReadOnlyList<PdxContact> contacts);
    }

    /// <summary>Decodes one PDX connection. The owner serializes all calls.</summary>
    public sealed class PdxDecoder
    {
        /// <summary>Maximum size of one USB input report, including the report ID.</summary>
        public const int ReportSize = 64;
        /// <summary>Input report identifier shared by both layouts.</summary>
        private const byte ReportId = 2;
        /// <summary>Number of modern contact slots.</summary>
        private const int ModernSlots = 10;
        /// <summary>Number of AT32 contacts per transfer.</summary>
        private const int At32Slots = 6;
        /// <summary>Offset of the total contact count in an AT32 frame header.</summary>
        private const int CountOffset = 61;
        /// <summary>Stores a frame up to the full range of the one-byte count.</summary>
        private readonly List<PdxContact> _frame = new List<PdxContact>(byte.MaxValue);
        /// <summary>Stores releases for the current AT32 packet.</summary>
        private readonly List<PdxContact> _releases = new List<PdxContact>(At32Slots);
        /// <summary>Provides a reusable read-only frame view.</summary>
        private readonly ReadOnlyCollection<PdxContact> _frameView;
        /// <summary>Provides a reusable read-only release view.</summary>
        private readonly ReadOnlyCollection<PdxContact> _releaseView;
        /// <summary>Receives updates on the caller's thread.</summary>
        private readonly IPdxSink _sink;
        /// <summary>Tracks outstanding contacts across packets.</summary>
        private int _remaining;
        /// <summary>Gets the USB input endpoint for this connection.</summary>
        public byte EndpointId { get; }
        /// <summary>Gets whether the device sends AT32 area reports.</summary>
        public bool IsAt32 { get; }

        /// <summary>Selects a protocol from a USB interface number without opening the device.</summary>
        /// <param name="interfaceNumber">Zero for AT32, one for modern hardware.</param>
        /// <param name="sink">Synchronous receiver for this device.</param>
        /// <exception cref="ArgumentOutOfRangeException">The interface is unknown.</exception>
        /// <exception cref="ArgumentNullException">The receiver is missing.</exception>
        public PdxDecoder(byte interfaceNumber, IPdxSink sink)
        {
            if (interfaceNumber > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(interfaceNumber));
            }
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            IsAt32 = interfaceNumber == 0;
            EndpointId = IsAt32 ? (byte)0x81 : (byte)0x82;
            _frameView = _frame.AsReadOnly();
            _releaseView = _releases.AsReadOnly();
        }

        /// <summary>Discards partial packets. The owner separately clears live input on disconnect.</summary>
        public void Reset()
        {
            _remaining = 0;
            _frame.Clear();
            _releases.Clear();
        }

        /// <summary>Consumes exactly one USB transfer and synchronously publishes its updates.</summary>
        /// <param name="data">The input buffer.</param>
        /// <param name="length">The actual number of bytes read.</param>
        /// <returns>True for an accepted packet, including a pending fragment.</returns>
        /// <exception cref="ArgumentNullException">The input buffer is missing.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The byte count is outside the buffer.</exception>
        public bool Feed(byte[] data, int length)
        {
            if (data == null)
            {
                throw new ArgumentNullException(nameof(data));
            }
            if (length < 0 || length > data.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }
            return Decode(data, length);
        }

#if UNITY_6000_0_OR_NEWER || PDX_SPAN
        /// <summary>Consumes a single transfer from a span-capable transport.</summary>
        /// <param name="data">Exactly the bytes returned by the transport.</param>
        /// <returns>True for an accepted packet, including a pending fragment.</returns>
        public bool Feed(ReadOnlySpan<byte> data)
        {
            return Decode(data, data.Length);
        }
#endif

        /// <summary>Processes the validated buffer range in wire order.</summary>
        /// <param name="data">Transfer buffer.</param>
        /// <param name="length">Valid bytes in the buffer.</param>
        /// <returns>Whether this packet was accepted.</returns>
#if UNITY_6000_0_OR_NEWER || PDX_SPAN
        private bool Decode(ReadOnlySpan<byte> data, int length)
#else
        private bool Decode(byte[] data, int length)
#endif
        {
            if (length == 0 || data[0] != ReportId)
            {
                return false;
            }
            if (length < (IsAt32 ? CountOffset + 1 : 1 + ModernSlots * 6) || length > ReportSize)
            {
                // A lost AT32 fragment must not shift the next continuation into its place.
                Reset();
                return false;
            }
            var slots = ModernSlots;
            if (IsAt32)
            {
                if (data[CountOffset] != 0)
                {
                    _frame.Clear();
                    _remaining = data[CountOffset];
                }
                if (_remaining == 0)
                {
                    return false;
                }
                slots = Math.Min(_remaining, At32Slots);
                _releases.Clear();
            }

            for (var slot = 0; slot < slots; slot++)
            {
                var offset = 1 + slot * (IsAt32 ? 10 : 6);
                var status = data[offset];
                if (!IsAt32 && status == 0)
                {
                    continue;
                }
                var x = (ushort)(data[offset + 2] | (data[offset + 3] << 8));
                var y = (ushort)(data[offset + 4] | (data[offset + 5] << 8));
                var down = IsAt32
                    ? (data[offset + 6] | data[offset + 7] | data[offset + 8] | data[offset + 9]) != 0
                    : (status & 1) != 0;
                var contact = new PdxContact(data[offset + 1], x, y, down);
                if (!IsAt32)
                {
                    _sink.OnDelta(contact);
                    continue;
                }
                _frame.Add(contact);
                if (!down)
                {
                    _releases.Add(contact);
                }
            }

            if (IsAt32)
            {
                _remaining -= slots;
                if (_releases.Count > 0)
                {
                    _sink.OnReleases(_releaseView);
                }
                if (_remaining == 0)
                {
                    _sink.OnFrame(_frameView);
                    _frame.Clear();
                }
            }
            return true;
        }
    }
}
