using System;
using System.Threading;

#nullable enable
namespace PdxTouch.Sdk
{
    public sealed partial class TouchDevice
    {
        /// <summary>Per-connection report number for opt-in diagnostics.</summary>
        private long _sequence;

        /// <summary>Tries the preferred product and the optional FLTouch fallback using one policy snapshot.</summary>
        /// <param name="token">Worker or manual cancellation.</param>
        /// <returns>True after a successful bind.</returns>
        private bool ConnectCore(CancellationToken token)
        {
            TouchDeviceOptions options;
            int generation;
            lock (_gate)
            {
                if (_disposed || token.IsCancellationRequested)
                {
                    return false;
                }
                if (_panel != null)
                {
                    return true;
                }
                options = _options;
                generation = _generation;
            }
            var usb = options.Connection;
            var fl = options.DeviceType == TouchDeviceType.FlTouch || TouchDeviceOptions.IsFlProduct(usb);
            if (TryProduct(options, usb.VendorId, usb.ProductId, fl, generation, token))
            {
                return true;
            }
            return !fl && options.DeviceType == TouchDeviceType.Auto && !usb.InterfaceNumber.HasValue
                && TryProduct(options, FlTouchProtocol.VendorId, FlTouchProtocol.ProductId, true, generation, token);
        }

        /// <summary>Tests each interface and retries the next candidate on a failed open or handshake.</summary>
        /// <param name="options">Connection policy snapshot.</param>
        /// <param name="vid">Candidate vendor.</param>
        /// <param name="pid">Candidate product.</param>
        /// <param name="fl">Whether the device requires FLTouch feature negotiation.</param>
        /// <param name="generation">Discovery pass invalidated by a concurrent disconnect.</param>
        /// <param name="token">Driver cancellation.</param>
        /// <returns>True when one candidate was successfully published.</returns>
        private bool TryProduct(TouchDeviceOptions options, ushort vid, ushort pid, bool fl, int generation,
            CancellationToken token)
        {
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _generation))
            {
                return false;
            }
            var usb = options.Connection;
            try
            {
                foreach (var path in _transport.Enumerate(vid, pid))
                {
                    if (token.IsCancellationRequested || generation != Volatile.Read(ref _generation))
                    {
                        return false;
                    }
                    var number = path.InterfaceNumber;
                    if (number > 1 || (usb.InterfaceNumber.HasValue && number != usb.InterfaceNumber)
                        || (fl && number != FlTouchProtocol.InterfaceNumber))
                    {
                        continue;
                    }
                    var type = fl ? TouchDeviceType.FlTouch : number == 0 ? TouchDeviceType.At32 : TouchDeviceType.Pdx;
                    if (options.DeviceType != TouchDeviceType.Auto && options.DeviceType != type)
                    {
                        continue;
                    }

                    ITouchConnection? candidate = null;
                    var published = false;
                    var registered = false;
                    try
                    {
                        var matches = usb.Identifier.Length == 0 || path.MatchesIdentifier(usb.Identifier);
                        var endpoint = usb.EndpointId ?? (number == 0 ? (byte)0x81 : (byte)0x82);
                        candidate = path.Open(endpoint);
                        lock (_gate)
                        {
                            if (_disposed || generation != _generation || token.IsCancellationRequested)
                            {
                                return false;
                            }
                            // Make pending feature requests interruptible without exposing a half-bound panel.
                            _handle = candidate;
                            registered = true;
                        }
                        candidate.SetAutoSuspend(usb.AutoSuspend);
                        if (!matches && !string.Equals(usb.Identifier, candidate.SerialNumber?.Trim(),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var layout = FlTouchLayout.Eraser;
                        var detail = string.Empty;
                        if (fl)
                        {
                            layout = FlTouchProtocol.Initialize(candidate.ControlTransfer, out detail);
                        }
                        lock (_gate)
                        {
                            if (_disposed || token.IsCancellationRequested || generation != _generation)
                            {
                                return false;
                            }
                            var panel = new PdxPanel(Profile(type), Publish, _clock);
                            if (fl)
                            {
                                panel.BindFlTouch(layout);
                            }
                            else
                            {
                                panel.Bind(number);
                            }
                            panel.FingerExpired += OnExpiry;
                            _sequence = 0;
                            _readTimeout = usb.ReadTimeoutMs;
                            _activeType = type;
                            _panel = panel;
                            published = true;
                            if (Diagnostic != null)
                            {
                                var negotiated = fl ? $" layout={layout} detail={detail}" : string.Empty;
                                Log($"connected {type} interface={number} endpoint=0x{endpoint:X2}{negotiated}");
                            }
                            Notify(Connected);
                            return true;
                        }
                    }
                    catch (Exception error)
                    {
                        Log($"Failed to open {type}: {error.Message}");
                    }
                    finally
                    {
                        if (!published && candidate != null)
                        {
                            // A concurrent Close takes ownership of the registered handle.
                            lock (_gate)
                            {
                                if (ReferenceEquals(_handle, candidate))
                                {
                                    _handle = null;
                                }
                                else if (registered)
                                {
                                    candidate = null;
                                }
                            }
                            Release(candidate);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                Log($"Discovery failed for {vid:X4}:{pid:X4}: {error.Message}");
            }
            return false;
        }

        /// <summary>Reads outside the state lock and discards late results after disconnect.</summary>
        /// <returns>True for an active session, including USB timeouts.</returns>
        private bool ReadCore()
        {
            ITouchConnection handle;
            int timeout;
            lock (_gate)
            {
                if (_panel == null || _handle == null)
                {
                    return false;
                }
                handle = _handle;
                timeout = _readTimeout;
            }

            int count;
            try
            {
                count = handle.Read(_buffer, 0, _buffer.Length, timeout);
            }
            catch (Exception error)
            {
                Log($"Read failed: {error.Message}");
                count = -1;
            }
            if (count < 0 || count > _buffer.Length)
            {
                Close();
                return false;
            }
            lock (_gate)
            {
                if (!ReferenceEquals(_handle, handle) || _panel == null)
                {
                    return false;
                }
                if (count > 0)
                {
#if UNITY_6000_0_OR_NEWER || PDX_SPAN
                    var accepted = _panel.Feed(_buffer.AsSpan(0, count));
#else
                    var accepted = _panel.Feed(_buffer, count);
#endif
                    ScheduleExpiry();
                    if (Diagnostic != null)
                    {
                        LogReport(_panel, count, accepted);
                    }
                }
                return true;
            }
        }

        /// <summary>Records only valid bytes and the outcome of this transfer when diagnostics are enabled.</summary>
        /// <param name="panel">Bound decoder.</param>
        /// <param name="count">Actual transfer size.</param>
        /// <param name="accepted">Whether the decoder accepted the report.</param>
        private void LogReport(PdxPanel panel, int count, bool accepted)
        {
            var status = $"accepted={accepted}";
            if (panel.FlLayout.HasValue)
            {
                var info = panel.LastFlReport;
                var reason = info.Status switch
                {
                    FlTouchReportStatus.TruncatedHeader => "truncated-header",
                    FlTouchReportStatus.TruncatedSlots => "truncated-slots",
                    FlTouchReportStatus.Orphan => "zero-count-no-pending",
                    FlTouchReportStatus.Accepted when info.DroppedContacts > 0 => "resync",
                    _ => info.Status.ToString()
                };
                status = $"layout={panel.FlLayout} {reason} required={info.RequiredLength} " +
                    $"drop-pending={info.DroppedContacts} take={info.Slots} remaining={info.Remaining}";
            }
            Log($"{_activeType} report={++_sequence} bytes={count} {status} " +
                $"mask=0x{_mask:X16} raw={BitConverter.ToString(_buffer, 0, count)}");
        }

        /// <summary>Formats expiration diagnostics only when enabled.</summary>
        /// <param name="id">Expired finger.</param>
        private void OnExpiry(byte id)
        {
            if (Diagnostic != null)
            {
                Log($"{_activeType} timeout=[{id}]");
            }
        }

        /// <summary>Detaches first, publishes releases once, then interrupts the pending native request.</summary>
        private void Close()
        {
            ITouchConnection? handle;
            lock (_gate)
            {
                handle = Detach();
            }
            Release(handle);
        }

        /// <summary>Invalidates discovery and clears the active session while holding the device lock.</summary>
        /// <returns>The detached connection to dispose outside the lock.</returns>
        private ITouchConnection? Detach()
        {
            _generation++;
            var handle = _handle;
            _handle = null;
            if (_panel != null)
            {
                _expiry?.Change(Timeout.Infinite, Timeout.Infinite);
                _expiryArmed = false;
                _panel.Disconnect();
                if (Diagnostic != null)
                {
                    Log($"disconnected {_activeType}");
                }
                _panel = null;
                _activeType = null;
                Notify(Disconnected);
            }
            return handle;
        }

        /// <summary>Releases a detached connection without suppressing subsequent cleanup.</summary>
        /// <param name="handle">Native handle, if any.</param>
        private void Release(ITouchConnection? handle)
        {
            try
            {
                handle?.Dispose();
            }
            catch (Exception error)
            {
                Log($"Close failed: {error.Message}");
            }
        }
    }
}
