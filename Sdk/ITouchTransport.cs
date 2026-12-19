using System;
using System.Collections.Generic;

#nullable enable
namespace PdxTouch.Sdk
{
    /// <summary>Enumerates potential digitizer interfaces without owning any open handle.</summary>
    public interface ITouchTransport
    {
        /// <summary>Lists available interfaces for one product.</summary>
        /// <param name="vendorId">USB vendor identifier.</param>
        /// <param name="productId">USB product identifier.</param>
        /// <returns>Available candidates in discovery order.</returns>
        IEnumerable<ITouchInterface> Enumerate(ushort vendorId, ushort productId);
    }

    /// <summary>Metadata used to select a device before starting a reader.</summary>
    public interface ITouchInterface
    {
        /// <summary>Gets the interface number reported by the operating system.</summary>
        byte InterfaceNumber { get; }

        /// <summary>Checks the port, serial or descriptive identifier.</summary>
        /// <param name="identifier">Nonempty selector supplied by the host.</param>
        /// <returns>True for a match without querying the device.</returns>
        bool MatchesIdentifier(string identifier);

        /// <summary>Opens the selected interrupt or bulk endpoint.</summary>
        /// <param name="endpoint">USB IN endpoint address.</param>
        /// <returns>A new handle owned by the caller.</returns>
        ITouchConnection Open(byte endpoint);
    }

    /// <summary>An open interface. Dispose must interrupt pending I/O and be safe during a read.</summary>
    public interface ITouchConnection : IDisposable
    {
        /// <summary>Gets the USB serial number when it is available.</summary>
        string? SerialNumber { get; }

        /// <summary>Applies the host's suspend policy.</summary>
        /// <param name="enabled">Whether the device may suspend automatically.</param>
        /// <returns>Whether the driver accepted the request.</returns>
        bool SetAutoSuspend(bool enabled);

        /// <summary>Reads one transfer into a borrowed buffer.</summary>
        /// <param name="buffer">Destination storage.</param>
        /// <param name="offset">Start of the writable range.</param>
        /// <param name="count">Maximum transfer size.</param>
        /// <param name="timeoutMs">Maximum wait in milliseconds.</param>
        /// <returns>Bytes read, zero on timeout or a negative value on disconnection.</returns>
        int Read(byte[] buffer, int offset, int count, int timeoutMs);

        /// <summary>Executes one synchronous request for FLTouch negotiation.</summary>
        /// <param name="requestType">USB direction and recipient.</param>
        /// <param name="request">USB request code.</param>
        /// <param name="value">Feature or descriptor number.</param>
        /// <param name="index">Interface or descriptor index.</param>
        /// <param name="buffer">Borrowed transfer storage.</param>
        /// <param name="offset">Beginning of the transfer.</param>
        /// <param name="count">Requested byte count.</param>
        /// <param name="lengthTransferred">Actual byte count.</param>
        /// <returns>True on success.</returns>
        bool ControlTransfer(byte requestType, byte request, ushort value, ushort index,
            byte[] buffer, int offset, int count, out int lengthTransferred);
    }
}
