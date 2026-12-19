using System;
using System.Collections.Generic;
using System.Threading;
using PdxTouch.Sdk;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>USB discovery and connection doubles with controllable report and lifetime boundaries.</summary>
    internal sealed class FakeTransport : ITouchTransport
    {
        /// <summary>Supplies candidates for one product per discovery pass.</summary>
        internal Func<ushort, ushort, IEnumerable<Port>> Discover { get; set; } = (_, _) => Array.Empty<Port>();

        /// <inheritdoc/>
        public IEnumerable<ITouchInterface> Enumerate(ushort vendorId, ushort productId)
        {
            return Discover(vendorId, productId);
        }

        /// <summary>Represents one candidate and records the policy applied to its handle.</summary>
        internal sealed class Port : ITouchInterface, ITouchConnection
        {
            /// <inheritdoc/>
            public byte InterfaceNumber { get; init; } = 1;
            /// <inheritdoc/>
            public string? SerialNumber { get; init; }
            /// <summary>USB location visible before opening.</summary>
            internal string Path { get; init; } = string.Empty;
            /// <summary>Requested endpoint, zero if never opened.</summary>
            internal byte Endpoint { get; private set; }
            /// <summary>Last requested read timeout.</summary>
            internal int Timeout { get; private set; }
            /// <summary>Applied power policy.</summary>
            internal bool Suspend { get; private set; }
            /// <summary>Number of feature requests.</summary>
            internal int Transfers { get; private set; }
            /// <summary>Number of disposal attempts, including any double close.</summary>
            internal int Disposals;
            /// <summary>Optional compact descriptor to return to the host.</summary>
            internal byte[]? Descriptor { get; init; }
            /// <summary>Reject mandatory feature requests.</summary>
            internal bool Reject { get; init; }
            /// <summary>Action during discovery, before returning the handle.</summary>
            internal Action? Opening { get; init; }
            /// <summary>Releases blocked transfers when the SDK drops the connection.</summary>
            internal Action? Closing { get; init; }
            /// <summary>Next report or time-out, unless a custom read is specified.</summary>
            internal byte[] Report { get; set; } = Array.Empty<byte>();
            /// <summary>Optional custom read result, including errors and late completions.</summary>
            internal Func<byte[], int>? Receive { get; set; }

            /// <inheritdoc/>
            public bool MatchesIdentifier(string identifier)
            {
                return Path == identifier;
            }

            /// <inheritdoc/>
            public ITouchConnection Open(byte endpoint)
            {
                Opening?.Invoke();
                Endpoint = endpoint;
                return this;
            }

            /// <inheritdoc/>
            public bool SetAutoSuspend(bool enabled)
            {
                Suspend = enabled;
                return true;
            }

            /// <inheritdoc/>
            public int Read(byte[] buffer, int offset, int count, int timeoutMs)
            {
                Timeout = timeoutMs;
                if (Receive != null)
                {
                    return Receive(buffer);
                }
                Array.Copy(Report, 0, buffer, offset, Report.Length);
                return Report.Length;
            }

            /// <inheritdoc/>
            public bool ControlTransfer(byte requestType, byte request, ushort value, ushort index,
                byte[] buffer, int offset, int count, out int lengthTransferred)
            {
                Transfers++;
                lengthTransferred = count;
                switch (value)
                {
                    case 0x0303:
                        buffer[offset] = 3;
                        return !Reject;
                    case 0x0304:
                        return buffer[offset] == 4 && buffer[offset + 1] == 2;
                    case 0x2200 when Descriptor != null:
                        lengthTransferred = Descriptor.Length;
                        Descriptor.CopyTo(buffer, offset);
                        return true;
                    default:
                        return false;
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                Interlocked.Increment(ref Disposals);
                Closing?.Invoke();
            }
        }
    }
}
