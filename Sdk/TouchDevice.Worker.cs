using System;
using System.Threading;

#nullable enable
namespace PdxTouch.Sdk
{
    public sealed partial class TouchDevice
    {
        /// <summary>Only automatic mode creates a reader and a one-shot expiry timer.</summary>
        private Thread? _worker;
        /// <summary>Interrupts the retry wait and prevents new reads during shutdown.</summary>
        private CancellationTokenSource? _stop;
        /// <summary>Expires contacts even while the native USB read is blocked.</summary>
        private Timer? _expiry;
        /// <summary>An earlier wakeup can service a later deadline without resetting the timer on each read.</summary>
        private bool _expiryArmed;

        /// <summary>Starts the automatic driver once. Calling Start again while running has no effect.</summary>
        /// <exception cref="ObjectDisposedException">The device is disposed.</exception>
        /// <exception cref="InvalidOperationException">The caller selected manual mode.</exception>
        public void Start()
        {
            CheckReentry();
            lock (_gate)
            {
                CheckLifetime();
                if (Mode != TouchDriveMode.Automatic)
                {
                    throw new InvalidOperationException("Manual mode requires a host driver.");
                }
                if (_worker != null)
                {
                    return;
                }
                var stop = new CancellationTokenSource();
                _stop = stop;
                try
                {
                    _expiry = new Timer(Expire, null, Timeout.Infinite, Timeout.Infinite);
                    _worker = new Thread(() => Run(stop))
                    {
                        IsBackground = true,
                        Name = "PdxTouch reader"
                    };
                    _worker.Start();
                }
                catch
                {
                    _expiry?.Dispose();
                    _expiry = null;
                    _worker = null;
                    _stop = null;
                    stop.Dispose();
                    throw;
                }
            }
        }

        /// <summary>Runs discovery, a single read loop and cancellable retry waits.</summary>
        /// <param name="stop">Cancellation source owned by this worker.</param>
        private void Run(CancellationTokenSource stop)
        {
            var token = stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (ConnectCore(token))
                    {
                        while (!token.IsCancellationRequested && ReadCore())
                        {
                        }
                    }
                    TouchDeviceOptions options;
                    lock (_gate)
                    {
                        options = _options;
                    }
                    if (!options.AutoReconnect || token.WaitHandle.WaitOne(options.ReconnectIntervalMs))
                    {
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                Log($"Reader stopped: {error.Message}");
            }
            finally
            {
                Close();
                lock (_gate)
                {
                    _expiry?.Dispose();
                    _expiry = null;
                    _worker = null;
                    _stop = null;
                    stop.Dispose();
                }
            }
        }

        /// <summary>Arms the automatic timer only while a physical contact is held.</summary>
        /// <param name="reset">A shorter configured timeout can bring the deadline forward.</param>
        private void ScheduleExpiry(bool reset = false)
        {
            if (_expiry == null || _panel == null || (_expiryArmed && !reset))
            {
                return;
            }
            var delay = _panel.GetExpiryDelayMilliseconds();
            if (delay != Timeout.Infinite || _expiryArmed)
            {
                _expiry.Change(delay, Timeout.Infinite);
                _expiryArmed = delay != Timeout.Infinite;
            }
        }

        /// <summary>Rechecks the active deadline to tolerate early timer delivery and reconnection.</summary>
        /// <param name="state">Unused timer state.</param>
        private void Expire(object? state)
        {
            lock (_gate)
            {
                if (_disposed || _expiry == null || _panel == null)
                {
                    return;
                }
                _expiryArmed = false;
                if (_panel.GetExpiryDelayMilliseconds() == 0)
                {
                    _panel.Poll();
                }
                ScheduleExpiry();
            }
        }

        /// <summary>Interrupts the active connection and waits for the automatic reader to exit.</summary>
        public void Stop()
        {
            CheckReentry();
            Thread? worker;
            ITouchConnection? handle;
            lock (_gate)
            {
                _stop?.Cancel();
                worker = _worker;
                handle = Detach();
            }
            Release(handle);
            if (worker != null && worker != Thread.CurrentThread)
            {
                worker.Join();
            }
        }

        /// <summary>Stops the device permanently. Repeated disposal is safe.</summary>
        public void Dispose()
        {
            CheckReentry();
            lock (_gate)
            {
                _disposed = true;
            }
            Stop();
        }
    }
}
