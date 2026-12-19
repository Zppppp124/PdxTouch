using System;
using NUnit.Framework;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Verifies USB policy independently of host-specific device discovery.</summary>
    [TestFixture]
    public sealed class ConnectionTests
    {
        /// <summary>Automatic selection must allow both controller generations.</summary>
        [Test]
        public void DefaultsMatchTheSharedPdxTransport()
        {
            var options = new UsbConnectionOptions();
            Assert.That(options.VendorId, Is.EqualTo(0x3356));
            Assert.That(options.ProductId, Is.EqualTo(0x3003));
            Assert.That(options.Identifier, Is.Empty);
            Assert.That(options.InterfaceNumber, Is.Null);
            Assert.That(options.EndpointId, Is.Null);
            Assert.That(options.AutoSuspend, Is.False);
            Assert.That(options.ReadTimeoutMs, Is.EqualTo(100));
        }

        /// <summary>Retains a complete device-specific snapshot without normalizing the serial's case.</summary>
        [Test]
        public void AcceptsPinnedInEndpointAndConnectionSettings()
        {
            var options = new UsbConnectionOptions(1, 2, "  Serial-A  ", 1, 0x8F, 27, true);
            Assert.That(options.VendorId, Is.EqualTo(1));
            Assert.That(options.ProductId, Is.EqualTo(2));
            Assert.That(options.Identifier, Is.EqualTo("Serial-A"));
            Assert.That(options.InterfaceNumber, Is.EqualTo(1));
            Assert.That(options.EndpointId, Is.EqualTo(0x8F));
            Assert.That(options.ReadTimeoutMs, Is.EqualTo(27));
            Assert.That(options.AutoSuspend, Is.True);
        }

        /// <summary>Rejects control endpoints, OUT pipes, reserved bits and ambiguous overrides.</summary>
        [Test]
        public void RejectsUnsupportedSelectorsBeforeConnecting()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new UsbConnectionOptions(interfaceNumber: 2));
            Assert.Throws<ArgumentOutOfRangeException>(() => new UsbConnectionOptions(readTimeoutMs: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new UsbConnectionOptions(readTimeoutMs: -1));
            Assert.Throws<ArgumentException>(() => new UsbConnectionOptions(endpointId: 0x82));
            foreach (var endpoint in new byte[] { 0, 2, 0x80, 0x90, 0xFF })
            {
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    new UsbConnectionOptions(interfaceNumber: 0, endpointId: endpoint));
            }
        }
    }
}
