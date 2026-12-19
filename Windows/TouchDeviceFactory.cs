using System;
using System.Collections.Generic;

#nullable enable
namespace PdxTouch.Sdk.Windows
{
    /// <summary>Creates touch devices backed by the Windows USB driver.</summary>
    public static partial class TouchDeviceFactory
    {
        /// <summary>Shared discovery provider. Each device owns a separate connection.</summary>
        private static readonly ITouchTransport Transport = new WinUsbTransport();

        /// <summary>Creates a disconnected device. Call Start or TryConnect according to its drive mode.</summary>
        /// <param name="options">Touch settings, USB selection and drive mode.</param>
        /// <param name="clock">Optional monotonic clock in Stopwatch ticks.</param>
        /// <returns>A new touch session owned by the caller.</returns>
        /// <exception cref="ArgumentNullException">The options are missing.</exception>
        public static TouchDevice Create(TouchDeviceOptions options, Func<long>? clock = null)
        {
            return new TouchDevice(options, Transport, clock);
        }

        /// <summary>Keeps raw USB enumeration and handles private even in a source-linked host.</summary>
        private sealed class WinUsbTransport : ITouchTransport
        {
            /// <inheritdoc/>
            public IEnumerable<ITouchInterface> Enumerate(ushort vendorId, ushort productId)
            {
                return EnumerateWinUsbInterfaces(vendorId, productId);
            }
        }
    }
}
