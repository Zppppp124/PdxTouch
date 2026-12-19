// Report layouts and frame semantics adapted from MuNET-OSS/AquaMai (76e4030, 233fa2e).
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
        public PdxContact(byte id, ushort x, ushort y, bool isPressed)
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

        /// <summary>Applies only explicit AT32 or FLTouch releases, even from an incomplete frame.</summary>
        /// <param name="contacts">Borrowed release batch in slot order.</param>
        void OnReleases(IReadOnlyList<PdxContact> contacts);

        /// <summary>Replaces all prior fingers with a complete AT32 or FLTouch frame.</summary>
        /// <param name="contacts">Borrowed frame including explicit releases.</param>
        void OnFrame(IReadOnlyList<PdxContact> contacts);
    }

    /// <summary>Decodes one PDX connection. The owner serializes all calls.</summary>
    public sealed class PdxDecoder
    {
        /// <summary>Maximum size of one USB input report, including the report ID.</summary>
        public const int ReportSize = 64;
        /// <summary>Input report identifier shared by all layouts.</summary>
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
        private readonly List<PdxContact> _releases = new List<PdxContact>(ModernSlots);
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

        /// <summary>Gets the negotiated FLTouch format, or null for PDX.</summary>
        public FlTouchLayout? FlLayout { get; }
        /// <summary>Gets diagnostic data from the latest FLTouch transfer.</summary>
        public FlTouchReportInfo LastFlReport { get; private set; }

        /// <summary>Selects a protocol from a USB interface number without opening the device.</summary>
        /// <param name="interfaceNumber">Zero for AT32, one for modern hardware.</param>
        /// <param name="sink">Synchronous receiver for this device.</param>
        /// <exception cref="ArgumentOutOfRangeException">The interface is unknown.</exception>
        /// <exception cref="ArgumentNullException">The receiver is missing.</exception>
        public PdxDecoder(byte interfaceNumber, IPdxSink sink)
            : this(interfaceNumber, sink, null)
        {
        }

        /// <summary>Creates a snapshot decoder for the negotiated FLTouch format.</summary>
        /// <param name="layout">Firmware report layout.</param>
        /// <param name="sink">Synchronous contact receiver.</param>
        /// <returns>A fresh FLTouch decoder with no pending fragments.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The layout is unknown.</exception>
        /// <exception cref="ArgumentNullException">The receiver is missing.</exception>
        public static PdxDecoder CreateFlTouch(FlTouchLayout layout, IPdxSink sink)
        {
            if (layout != FlTouchLayout.Eraser && layout != FlTouchLayout.Compact)
            {
                throw new ArgumentOutOfRangeException(nameof(layout));
            }
            return new PdxDecoder(FlTouchProtocol.InterfaceNumber, sink, layout);
        }

        /// <summary>Initializes storage for the selected protocol.</summary>
        /// <param name="interfaceNumber">Board interface.</param>
        /// <param name="sink">Contact receiver.</param>
        /// <param name="layout">FLTouch layout or null for PDX.</param>
        private PdxDecoder(byte interfaceNumber, IPdxSink sink, FlTouchLayout? layout)
        {
            if (interfaceNumber > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(interfaceNumber));
            }
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            FlLayout = layout;
            IsAt32 = !layout.HasValue && interfaceNumber == 0;
            EndpointId = layout.HasValue ? FlTouchProtocol.EndpointId : IsAt32 ? (byte)0x81 : (byte)0x82;
            _frameView = _frame.AsReadOnly();
            _releaseView = _releases.AsReadOnly();
        }

        /// <summary>Discards partial packets. The owner separately clears live input on disconnect.</summary>
        public void Reset()
        {
            LastFlReport = default;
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
                if (FlLayout.HasValue)
                {
                    LastFlReport = new FlTouchReportInfo(FlTouchReportStatus.Ignored, 0, 0, remaining: _remaining);
                }
                return false;
            }

            var fl = FlLayout.HasValue;
            var area = IsAt32 || FlLayout == FlTouchLayout.Eraser;
            var first = fl ? 2 : 1;
            var stride = area ? 10 : 6;
            var slots = area ? At32Slots : ModernSlots;
            if (fl)
            {
                if (length > ReportSize || length < first)
                {
                    return RejectFlReport(length > ReportSize ? FlTouchReportStatus.Oversized
                        : FlTouchReportStatus.TruncatedHeader, first);
                }
                var count = data[1];
                slots = Math.Min(count == 0 ? _remaining : count, slots);
                var required = first + stride * slots;
                if (length < required)
                {
                    return RejectFlReport(FlTouchReportStatus.TruncatedSlots, required);
                }
                if (slots == 0)
                {
                    LastFlReport = new FlTouchReportInfo(FlTouchReportStatus.Orphan, first, 0);
                    return false;
                }
                var dropped = count == 0 ? 0 : _frame.Count;
                BeginFragment(count);
                LastFlReport = new FlTouchReportInfo(FlTouchReportStatus.Accepted, required, dropped,
                    slots, _remaining - slots);
            }
            else if (length < (IsAt32 ? CountOffset + 1 : 1 + ModernSlots * 6) || length > ReportSize)
            {
                Reset();
                return false;
            }
            else if (IsAt32)
            {
                BeginFragment(data[CountOffset]);
                if (_remaining == 0)
                {
                    return false;
                }
                slots = Math.Min(_remaining, slots);
            }

            var snapshot = fl || IsAt32;
            for (var slot = 0; slot < slots; slot++)
            {
                var offset = first + slot * stride;
                var status = data[offset];
                if (!snapshot && status == 0)
                {
                    continue;
                }
                var x = (ushort)(data[offset + 2] | (data[offset + 3] << 8));
                var y = (ushort)(data[offset + 4] | (data[offset + 5] << 8));
                // Compact uses nonzero status, including 04. Modern PDX uses just the tip bit.
                var down = area
                    ? (data[offset + 6] | data[offset + 7] | data[offset + 8] | data[offset + 9]) != 0
                    : fl ? status != 0 : (status & 1) != 0;
                var contact = new PdxContact(data[offset + 1], x, y, down);
                if (!snapshot)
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

            if (snapshot)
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

        /// <summary>Replaces an incomplete snapshot on a new header and resets the release batch.</summary>
        /// <param name="count">Total contacts, or zero for a continuation.</param>
        private void BeginFragment(byte count)
        {
            if (count != 0)
            {
                _frame.Clear();
                _remaining = count;
            }
            _releases.Clear();
        }

        /// <summary>Discards a damaged frame before another continuation can complete it.</summary>
        /// <param name="status">Reason to reject this transfer.</param>
        /// <param name="required">Bytes required to read the header or slots.</param>
        /// <returns>False for the rejected packet.</returns>
        private bool RejectFlReport(FlTouchReportStatus status, int required)
        {
            var dropped = _frame.Count;
            Reset();
            LastFlReport = new FlTouchReportInfo(status, required, dropped);
            return false;
        }
    }
}
