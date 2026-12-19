using System;
using System.Threading;

#nullable enable
namespace PdxTouch.Sdk
{
    /// <summary>
    /// Owns one touch connection. Callbacks run synchronously under the device lock.
    /// They may read properties but must not block, reenter the driver or call the game engine.
    /// </summary>
    public sealed partial class TouchDevice : IDisposable
    {
        /// <summary>Serializes logical updates, snapshots and connection transitions, never USB waits.</summary>
        private readonly object _gate = new object();
        /// <summary>Supplies transport-specific discovery and handles.</summary>
        private readonly ITouchTransport _transport;
        /// <summary>Monotonic time for newly bound panels.</summary>
        private readonly Func<long>? _clock;
        /// <summary>Buffer owned by the single driver.</summary>
        private readonly byte[] _buffer = new byte[PdxDecoder.ReportSize];
        /// <summary>Active or negotiating handle. Disconnect can close it during a blocking operation.</summary>
        private ITouchConnection? _handle;
        /// <summary>Only published after negotiation succeeds.</summary>
        private PdxPanel? _panel;
        /// <summary>Latest policy to use on a connection attempt.</summary>
        private TouchDeviceOptions _options;
        /// <summary>Read timeout selected when the current handle was opened.</summary>
        private int _readTimeout;
        /// <summary>Protocol of the active panel.</summary>
        private TouchDeviceType? _activeType;
        /// <summary>Latest low 34 sensor bits.</summary>
        private ulong _mask;
        /// <summary>Invalidates an in-flight discovery pass on shutdown.</summary>
        private int _generation;
        /// <summary>Rejects simultaneous manual drivers sharing the same buffer.</summary>
        private int _driving;
        /// <summary>Terminal lifetime state.</summary>
        private bool _disposed;

        /// <summary>Fires once for each mask transition, including intermediate edges.</summary>
        public event Action<ulong>? StateChanged;
        /// <summary>Receives all publications with the original Stopwatch tick, including unchanged polls.</summary>
        public event Action<ulong, long>? StateUpdated;
        /// <summary>Signals successful negotiation, including reconnections.</summary>
        public event Action? Connected;
        /// <summary>Signals the end of a session after any necessary release publication.</summary>
        public event Action? Disconnected;
        /// <summary>Receives optional connection, report and expiry diagnostics.</summary>
        public event Action<string>? Diagnostic;

        /// <summary>Gets the immutable driver selection for this instance.</summary>
        public TouchDriveMode Mode { get; }
        /// <summary>Gets whether the device has completed its handshake.</summary>
        public bool IsConnected
        {
            get { lock (_gate) { return _panel != null; } }
        }
        /// <summary>Gets the active protocol, or null while disconnected.</summary>
        public TouchDeviceType? DeviceType
        {
            get { lock (_gate) { return _activeType; } }
        }
        /// <summary>Gets the current mask without consuming any host-latched edges.</summary>
        public ulong CurrentState
        {
            get { lock (_gate) { return _mask; } }
        }
        /// <summary>Gets the layout negotiated for this connection, if applicable.</summary>
        public FlTouchLayout? FlLayout
        {
            get { lock (_gate) { return _panel?.FlLayout; } }
        }

        /// <summary>Creates a disconnected automatic or manual device.</summary>
        /// <param name="options">Initial calibration, transport policy and fixed drive mode.</param>
        /// <param name="transport">Native or simulated interface provider.</param>
        /// <param name="clock">Optional monotonically increasing Stopwatch-compatible test clock.</param>
        /// <exception cref="ArgumentNullException">Options or transport are missing.</exception>
        public TouchDevice(TouchDeviceOptions options, ITouchTransport transport, Func<long>? clock = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _clock = clock;
            Mode = options.Mode;
        }

        /// <summary>Remaps held fingers now. Changed USB settings apply on the next connection attempt.</summary>
        /// <param name="options">Complete replacement policy for the same drive mode.</param>
        /// <exception cref="ArgumentNullException">The policy is missing.</exception>
        /// <exception cref="ArgumentException">The requested mode differs from the original mode.</exception>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public void Configure(TouchDeviceOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            if (options.Mode != Mode)
            {
                throw new ArgumentException("Drive mode is fixed for a device lifetime.", nameof(options));
            }
            CheckReentry();
            lock (_gate)
            {
                CheckLifetime();
                _options = options;
                if (_panel != null)
                {
                    _panel.Configure(Profile(_activeType!.Value));
                    ScheduleExpiry(reset: true);
                }
            }
        }

        /// <summary>Attempts one discovery pass without starting any background work.</summary>
        /// <param name="token">Cancels this attempt and interrupts pending feature requests.</param>
        /// <returns>True when the device is connected.</returns>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        /// <exception cref="InvalidOperationException">Another driver owns the device.</exception>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public bool TryConnect(CancellationToken token = default)
        {
            return DriveOnce(true, token);
        }

        /// <summary>Reads and processes at most one transfer in manual mode.</summary>
        /// <param name="token">Cancels a pending read by closing the current handle.</param>
        /// <returns>False if disconnected. A USB timeout leaves the connection open.</returns>
        /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
        /// <exception cref="InvalidOperationException">Another driver owns the device.</exception>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public bool ReadOnce(CancellationToken token = default)
        {
            return DriveOnce(false, token);
        }

        /// <summary>Enforces single ownership of manual USB operations.</summary>
        /// <param name="connect">Select discovery instead of reading.</param>
        /// <param name="token">Cancellation for this operation.</param>
        /// <returns>Whether the current connection is usable.</returns>
        private bool DriveOnce(bool connect, CancellationToken token)
        {
            CheckReentry();
            EnterManualDriver();
            try
            {
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    CheckLifetime();
                }
                using var registration = token.CanBeCanceled ? token.Register(CancelIo, this) : default;
                var connected = connect ? ConnectCore(token) : ReadCore();
                token.ThrowIfCancellationRequested();
                return connected;
            }
            finally
            {
                Volatile.Write(ref _driving, 0);
            }
        }

        /// <summary>Reserves the decoder and input buffer for one manual operation.</summary>
        /// <exception cref="InvalidOperationException">Another driver owns the device.</exception>
        private void EnterManualDriver()
        {
            if (Mode != TouchDriveMode.Manual || Interlocked.CompareExchange(ref _driving, 1, 0) != 0)
            {
                throw new InvalidOperationException("The device already has a driver.");
            }
        }

        /// <summary>Processes an already received manual transfer on the bound connection.</summary>
        /// <param name="buffer">Borrowed report buffer.</param>
        /// <param name="length">Valid prefix of the buffer.</param>
        /// <returns>Whether the bound decoder accepted the report, which may be a partial frame.</returns>
        /// <exception cref="ArgumentNullException">The report is missing while connected.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The valid prefix exceeds the buffer.</exception>
        /// <exception cref="InvalidOperationException">Another driver owns the device.</exception>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public bool Feed(byte[] buffer, int length)
        {
            CheckReentry();
            EnterManualDriver();
            try
            {
                lock (_gate)
                {
                    CheckLifetime();
                    return _panel != null && _panel.Feed(buffer, length);
                }
            }
            finally
            {
                Volatile.Write(ref _driving, 0);
            }
        }

#if UNITY_6000_0_OR_NEWER || PDX_SPAN
        /// <summary>Processes one borrowed manual transfer without copying the buffer.</summary>
        /// <param name="report">Valid bytes from this transfer only.</param>
        /// <returns>Whether the bound decoder accepted the report, which may be a partial frame.</returns>
        /// <exception cref="InvalidOperationException">Another driver owns the device.</exception>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public bool Feed(ReadOnlySpan<byte> report)
        {
            CheckReentry();
            EnterManualDriver();
            try
            {
                lock (_gate)
                {
                    CheckLifetime();
                    return _panel != null && _panel.Feed(report);
                }
            }
            finally
            {
                Volatile.Write(ref _driving, 0);
            }
        }
#endif

        /// <summary>Interrupts a manual operation without waiting for the driver lock.</summary>
        /// <param name="device">Registered device.</param>
        private static void CancelIo(object? device)
        {
            ((TouchDevice)device!).Close();
        }

        /// <summary>Expires contacts and optionally captures a host snapshot before another report can arrive.</summary>
        /// <param name="snapshot">Optional non-reentrant frame latch operation, also called when disconnected.</param>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        public void Poll(Action? snapshot = null)
        {
            CheckReentry();
            lock (_gate)
            {
                CheckLifetime();
                _panel?.Poll();
                ScheduleExpiry();
                snapshot?.Invoke();
            }
        }

        /// <summary>Closes the current manual connection, interrupting any pending read.</summary>
        /// <exception cref="InvalidOperationException">The automatic driver owns disconnection.</exception>
        public void Disconnect()
        {
            CheckReentry();
            if (Mode != TouchDriveMode.Manual)
            {
                throw new InvalidOperationException("Use Stop for an automatic device.");
            }
            Close();
        }

        /// <summary>Protects the decoder from callbacks that attempt a nested operation.</summary>
        private void CheckReentry()
        {
            if (System.Threading.Monitor.IsEntered(_gate))
            {
                throw new InvalidOperationException("Device callbacks cannot reenter the driver.");
            }
        }

        /// <summary>Rejects work after disposal while holding the device lock.</summary>
        private void CheckLifetime()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(TouchDevice));
            }
        }

        /// <summary>Selects the live profile independently of the pending USB selection.</summary>
        /// <param name="type">Connected protocol.</param>
        /// <returns>The settings for this protocol.</returns>
        private TouchSettings Profile(TouchDeviceType type)
        {
            return type == TouchDeviceType.FlTouch ? _options.FlTouchSettings : _options.Settings;
        }

        /// <summary>Delivers intermediate edges without collapsing a press and release into one state.</summary>
        /// <param name="mask">Updated physical sensors.</param>
        /// <param name="ticks">Monotonic publication time.</param>
        private void Publish(ulong mask, long ticks)
        {
            var changed = _mask != mask;
            _mask = mask;
            try
            {
                StateUpdated?.Invoke(mask, ticks);
            }
            catch (Exception error)
            {
                Log(error.Message);
            }
            if (changed)
            {
                try
                {
                    StateChanged?.Invoke(mask);
                }
                catch (Exception error)
                {
                    Log(error.Message);
                }
            }
        }

        /// <summary>Notifies the host without failing the transport when a listener throws.</summary>
        /// <param name="callback">Lifecycle listener.</param>
        private void Notify(Action? callback)
        {
            try
            {
                callback?.Invoke();
            }
            catch (Exception error)
            {
                Log(error.Message);
            }
        }

        /// <summary>Isolates optional logging from transport failures.</summary>
        /// <param name="message">Diagnostic for the host.</param>
        private void Log(string message)
        {
            try
            {
                lock (_gate)
                {
                    Diagnostic?.Invoke(message);
                }
            }
            catch (Exception)
            {
                // A failing diagnostic listener must not bring down an input thread.
            }
        }
    }
}
