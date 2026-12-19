using System;

#nullable enable
namespace PdxTouch.Sdk
{
    /// <summary>Exclusive ownership of connection attempts, reads and expiry scheduling.</summary>
    public enum TouchDriveMode
    {
        /// <summary>The SDK starts one reader and schedules expiry during USB silence.</summary>
        Automatic,
        /// <summary>The host calls TryConnect, ReadOnce, Poll and Disconnect.</summary>
        Manual
    }

    /// <summary>Protocol selection for an exclusive digitizer.</summary>
    public enum TouchDeviceType
    {
        /// <summary>Try PDX interfaces first, then FLTouch unless a protocol is pinned.</summary>
        Auto,
        /// <summary>Modern PDX on interface one.</summary>
        Pdx,
        /// <summary>AT32 on interface zero.</summary>
        At32,
        /// <summary>FLTouch on interface zero, with mandatory feature negotiation.</summary>
        FlTouch
    }

    /// <summary>Immutable configuration for a device and its optional automatic worker.</summary>
    public sealed class TouchDeviceOptions
    {
        /// <summary>Gets the owner of the read loop.</summary>
        public TouchDriveMode Mode { get; }
        /// <summary>Gets the selected or automatic protocol.</summary>
        public TouchDeviceType DeviceType { get; }
        /// <summary>Gets the PDX calibration used at the start of a connection.</summary>
        public TouchSettings Settings { get; }
        /// <summary>Gets the calibration for FLTouch connections.</summary>
        public TouchSettings FlTouchSettings { get; }
        /// <summary>Gets the USB filters, timeouts and power policy.</summary>
        public UsbConnectionOptions Connection { get; }
        /// <summary>Gets whether the automatic worker retries missing or disconnected panels.</summary>
        public bool AutoReconnect { get; }
        /// <summary>Gets the delay between automatic connection attempts.</summary>
        public int ReconnectIntervalMs { get; }

        /// <summary>Creates a device policy. A standard FLTouch VID/PID always requires its handshake.</summary>
        /// <param name="settings">Calibration and contact timeout for the selected device.</param>
        /// <param name="mode">Automatic or caller-driven I/O.</param>
        /// <param name="connection">Optional USB policy, defaulting to the selected product.</param>
        /// <param name="deviceType">Protocol selection.</param>
        /// <param name="autoReconnect">Retry automatically when the device is unavailable.</param>
        /// <param name="reconnectIntervalMs">Positive retry interval in milliseconds.</param>
        /// <param name="flTouchSettings">Override the default 100 ms FLTouch profile, including its radii.</param>
        /// <exception cref="ArgumentNullException">The calibration is missing.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Unknown mode or protocol, or invalid delay.</exception>
        /// <exception cref="ArgumentException">An explicitly selected protocol conflicts with the USB policy.</exception>
        public TouchDeviceOptions(TouchSettings settings, TouchDriveMode mode = TouchDriveMode.Automatic,
            UsbConnectionOptions? connection = null, TouchDeviceType deviceType = TouchDeviceType.Auto,
            bool autoReconnect = true, int reconnectIntervalMs = 1000, TouchSettings? flTouchSettings = null)
        {
            if (mode != TouchDriveMode.Automatic && mode != TouchDriveMode.Manual)
            {
                throw new ArgumentOutOfRangeException(nameof(mode));
            }
            if (deviceType < TouchDeviceType.Auto || deviceType > TouchDeviceType.FlTouch)
            {
                throw new ArgumentOutOfRangeException(nameof(deviceType));
            }
            if (reconnectIntervalMs < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(reconnectIntervalMs));
            }
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            Mode = mode;
            DeviceType = deviceType;
            AutoReconnect = autoReconnect;
            ReconnectIntervalMs = reconnectIntervalMs;
            Connection = connection ?? (deviceType == TouchDeviceType.FlTouch
                ? new UsbConnectionOptions(FlTouchProtocol.VendorId, FlTouchProtocol.ProductId)
                : new UsbConnectionOptions());
            var fl = IsFlProduct(Connection);
            if (fl && deviceType != TouchDeviceType.Auto && deviceType != TouchDeviceType.FlTouch)
            {
                throw new ArgumentException("FLTouch requires feature negotiation.", nameof(deviceType));
            }
            if (Connection.InterfaceNumber.HasValue && (fl || deviceType != TouchDeviceType.Auto)
                && Connection.InterfaceNumber != (deviceType == TouchDeviceType.Pdx ? 1 : 0))
            {
                throw new ArgumentException("Interface conflicts with the selected protocol.", nameof(connection));
            }
            FlTouchSettings = flTouchSettings ?? new TouchSettings(settings.Radius, settings.A, settings.B,
                settings.C, settings.D, settings.E, FlTouchProtocol.TimeoutMilliseconds,
                (ushort)settings.MinX, (ushort)settings.MinY, (ushort)settings.MaxX, (ushort)settings.MaxY,
                settings.SwapAxes);
        }

        /// <summary>Identifies FLTouch independently of the shared AT32 interface number.</summary>
        /// <param name="connection">USB product to inspect.</param>
        /// <returns>True for the standard FLTouch controller.</returns>
        internal static bool IsFlProduct(UsbConnectionOptions connection)
        {
            return connection.VendorId == FlTouchProtocol.VendorId && connection.ProductId == FlTouchProtocol.ProductId;
        }
    }
}
