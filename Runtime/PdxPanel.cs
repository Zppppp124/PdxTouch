using System;
using System.Collections.Generic;
using System.Diagnostics;

#nullable enable
namespace PdxTouch
{
    /// <summary>One panel's complete report-to-mask pipeline. Serialize calls with the host's snapshot lock.</summary>
    public sealed class PdxPanel : IPdxSink
    {
        /// <summary>Retains raw coordinates so a setting change can remap a held finger.</summary>
        private struct Finger
        {
            /// <summary>Last contact received from this finger.</summary>
            public PdxContact Contact;
            /// <summary>Time of the last physical update.</summary>
            public long Updated;
            /// <summary>Cached sensor coverage.</summary>
            public ulong Mask;
        }

        /// <summary>Per-ID state for all byte values.</summary>
        private readonly Finger[] _fingers = new Finger[256];
        /// <summary>Receives every logical publication in order, including intermediate edges.</summary>
        private readonly Action<ulong, long> _publish;
        /// <summary>Monotonic time source in Stopwatch ticks.</summary>
        private readonly Func<long> _now;
        /// <summary>Oldest live physical update, including contacts outside all polygons.</summary>
        private long _oldest = long.MaxValue;
        /// <summary>Decoder for the current USB interface.</summary>
        private PdxDecoder? _decoder;
        /// <summary>Gets the active immutable calibration.</summary>
        public TouchSettings Settings { get; private set; }
        /// <summary>Gets the most recently published live state.</summary>
        public ulong Mask { get; private set; }
        /// <summary>Gets whether the selected board uses AT32 reports.</summary>
        public bool IsAt32 => _decoder?.IsAt32 == true;

        /// <summary>Gets the selected FLTouch layout or null while disconnected or using PDX.</summary>
        public FlTouchLayout? FlLayout => _decoder?.FlLayout;
        /// <summary>Gets the last FLTouch transfer result for host diagnostics.</summary>
        public FlTouchReportInfo LastFlReport => _decoder?.LastFlReport ?? default;
        /// <summary>Reports each expired ID before publication. Handlers must not throw or reenter.</summary>
        public event Action<byte>? FingerExpired;

        /// <summary>Creates a disconnected pipeline. The callback runs synchronously and must not reenter.</summary>
        /// <param name="settings">Initial calibration and timeout.</param>
        /// <param name="publish">Receives the low 34 sensor bits and their monotonic timestamp.</param>
        /// <param name="clock">Optional Stopwatch-compatible time source for repeatable playback.</param>
        /// <exception cref="ArgumentNullException">Settings or output callback are missing.</exception>
        public PdxPanel(TouchSettings settings, Action<ulong, long> publish, Func<long>? clock = null)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _publish = publish ?? throw new ArgumentNullException(nameof(publish));
            _now = clock ?? Stopwatch.GetTimestamp;
        }

        /// <summary>Starts a new session, discarding old contacts and unfinished frames.</summary>
        /// <param name="interfaceNumber">Zero for AT32 or one for modern boards.</param>
        /// <returns>The standard USB IN endpoint.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Unknown interface.</exception>
        public byte Bind(byte interfaceNumber)
        {
            return Attach(new PdxDecoder(interfaceNumber, this));
        }

        /// <summary>Starts a new FLTouch session with the layout negotiated for this connection.</summary>
        /// <param name="layout">Result from FLTouch initialization.</param>
        /// <returns>The default FLTouch interrupt IN endpoint.</returns>
        /// <exception cref="ArgumentOutOfRangeException">Unknown firmware layout.</exception>
        public byte BindFlTouch(FlTouchLayout layout)
        {
            return Attach(PdxDecoder.CreateFlTouch(layout, this));
        }

        /// <summary>Installs a validated decoder after releasing the previous session.</summary>
        /// <param name="decoder">New connection decoder.</param>
        /// <returns>The default input endpoint.</returns>
        private byte Attach(PdxDecoder decoder)
        {
            if (_decoder != null)
            {
                Disconnect();
            }
            _decoder = decoder;
            return decoder.EndpointId;
        }

        /// <summary>Ends the session and synchronously releases any live sensors.</summary>
        public void Disconnect()
        {
            _decoder = null;
            _oldest = long.MaxValue;
            Array.Clear(_fingers, 0, _fingers.Length);
            if (Mask != 0)
            {
                Mask = 0;
                _publish(0, _now());
            }
        }

        /// <summary>Consumes one transfer using only its valid prefix.</summary>
        /// <param name="data">Reusable read buffer.</param>
        /// <param name="length">Actual bytes transferred.</param>
        /// <returns>Whether the current decoder accepted the report.</returns>
        /// <exception cref="ArgumentNullException">Buffer is null while bound.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Invalid buffer length while bound.</exception>
        public bool Feed(byte[] data, int length)
        {
            return _decoder != null && _decoder.Feed(data, length);
        }

#if UNITY_6000_0_OR_NEWER || PDX_SPAN
        /// <summary>Consumes a single transfer without copying it.</summary>
        /// <param name="data">Actual bytes received.</param>
        /// <returns>Whether the current decoder accepted the report.</returns>
        public bool Feed(ReadOnlySpan<byte> data)
        {
            return _decoder != null && _decoder.Feed(data);
        }
#endif

        /// <summary>Returns the delay until the first contact exceeds its lifetime.</summary>
        /// <returns>Milliseconds rounded up, zero if overdue, or -1 when no contacts are active.</returns>
        public int GetExpiryDelayMilliseconds()
        {
            if (_oldest == long.MaxValue)
            {
                return -1;
            }
            var remaining = Settings.TimeoutTicks - (_now() - _oldest);
            if (remaining < 0)
            {
                return 0;
            }
            // A contact is still valid at the exact deadline.
            var delay = Math.Ceiling((remaining + 1) * 1000.0 / Stopwatch.Frequency);
            return (int)Math.Min(int.MaxValue, delay);
        }

        /// <summary>Expires stale fingers and publishes even unchanged states before the host takes its snapshot.</summary>
        public void Poll()
        {
            var now = _now();
            Refresh(now, Settings.TimeoutTicks, false);
        }

        /// <summary>Remaps held fingers immediately without extending their lifetimes.</summary>
        /// <param name="settings">Replacement calibration and expiry policy.</param>
        /// <exception cref="ArgumentNullException">No settings were supplied.</exception>
        public void Configure(TouchSettings settings)
        {
            var oldLimit = Settings.TimeoutTicks;
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            Refresh(_now(), Math.Min(oldLimit, settings.TimeoutTicks), true);
        }

        /// <summary>Applies a timeout and optional remap in one publication.</summary>
        /// <param name="now">Current timestamp.</param>
        /// <param name="limit">Maximum accepted age in ticks.</param>
        /// <param name="remap">Recompute masks from the original coordinates.</param>
        private void Refresh(long now, long limit, bool remap)
        {
            for (var i = 0; i < _fingers.Length; i++)
            {
                ref var finger = ref _fingers[i];
                if (!finger.Contact.IsPressed)
                {
                    continue;
                }
                if (now - finger.Updated > limit)
                {
                    finger = default;
                    FingerExpired?.Invoke((byte)i);
                }
                else if (remap)
                {
                    finger.Mask = SensorMapper.Map(finger.Contact.X, finger.Contact.Y, Settings);
                }
            }
            Publish(now);
        }

        /// <inheritdoc/>
        void IPdxSink.OnDelta(PdxContact contact)
        {
            var now = _now();
            Apply(contact, now);
            Publish(now);
        }

        /// <inheritdoc/>
        void IPdxSink.OnReleases(IReadOnlyList<PdxContact> contacts)
        {
            ApplyBatch(contacts, false);
        }

        /// <inheritdoc/>
        void IPdxSink.OnFrame(IReadOnlyList<PdxContact> contacts)
        {
            ApplyBatch(contacts, true);
        }

        /// <summary>Commits an AT32 or FLTouch batch atomically.</summary>
        /// <param name="contacts">Wire-ordered updates.</param>
        /// <param name="replace">Whether omitted fingers must be released.</param>
        private void ApplyBatch(IReadOnlyList<PdxContact> contacts, bool replace)
        {
            var now = _now();
            if (replace)
            {
                Array.Clear(_fingers, 0, _fingers.Length);
            }
            for (var i = 0; i < contacts.Count; i++)
            {
                Apply(contacts[i], now);
            }
            Publish(now);
        }

        /// <summary>Updates one finger without disturbing others on the same sensor.</summary>
        /// <param name="contact">Contact to apply.</param>
        /// <param name="now">Physical update time.</param>
        private void Apply(PdxContact contact, long now)
        {
            ref var finger = ref _fingers[contact.Id];
            finger.Contact = contact;
            finger.Updated = now;
            finger.Mask = contact.IsPressed ? SensorMapper.Map(contact.X, contact.Y, Settings) : 0;
        }

        /// <summary>Combines all live masks and reports them synchronously.</summary>
        /// <param name="now">Time shared by the entire publication.</param>
        private void Publish(long now)
        {
            var mask = 0UL;
            _oldest = long.MaxValue;
            for (var i = 0; i < _fingers.Length; i++)
            {
                ref var finger = ref _fingers[i];
                mask |= finger.Mask;
                if (finger.Contact.IsPressed && finger.Updated < _oldest)
                {
                    _oldest = finger.Updated;
                }
            }
            Mask = mask;
            _publish(mask, now);
        }
    }
}
