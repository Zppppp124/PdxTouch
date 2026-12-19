using System.Collections.Generic;

#nullable enable
namespace PdxTouch.Sdk.Windows
{
    /// <summary>Stateless WinUSB discovery for both automatic and manual devices.</summary>
    public sealed class WinUsbTransport : ITouchTransport
    {
        /// <summary>Gets the shared provider. Each opened device owns an independent handle.</summary>
        public static WinUsbTransport Instance { get; } = new WinUsbTransport();

        /// <summary>Creates the stateless provider.</summary>
        private WinUsbTransport()
        {
        }

        /// <inheritdoc/>
        public IEnumerable<ITouchInterface> Enumerate(ushort vendorId, ushort productId)
        {
            return WinUsbIo.EnumerateWinUsbInterfaces(vendorId, productId);
        }
    }
}
