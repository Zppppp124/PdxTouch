using System;
using System.Reflection;
using System.Runtime.InteropServices;
using NUnit.Framework;
using PdxTouch.Sdk;
using PdxTouch.Sdk.Windows;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>WinUSB contracts verifiable without a Windows driver or physical panel.</summary>
    [TestFixture]
    public sealed class WinUsbTests
    {
        /// <summary>Verifies pointer-sized fields, native packing and offsets on the running architecture.</summary>
        /// <param name="name">Native type name.</param>
        /// <param name="size32">Expected structure size on x86.</param>
        /// <param name="size64">Expected structure size on x64 or ARM64.</param>
        /// <param name="field">A field following a potential padding boundary.</param>
        /// <param name="offset32">Expected offset on x86.</param>
        /// <param name="offset64">Expected offset on x64 or ARM64.</param>
        [TestCase("SP_DEVINFO_DATA", 28, 32, "Reserved", 24, 24)]
        [TestCase("USB_INTERFACE_DESCRIPTOR", 9, 9, "iInterface", 8, 8)]
        [TestCase("WINUSB_PIPE_INFORMATION", 12, 12, "MaximumPacketSize", 6, 6)]
        [TestCase("WINUSB_SETUP_PACKET", 8, 8, "Length", 6, 6)]
        [TestCase("OVERLAPPED", 20, 32, "hEvent", 16, 24)]
        public void MatchesWindowsAbi(string name, int size32, int size64, string field, int offset32, int offset64)
        {
            var type = typeof(WinUsbIo).GetNestedType(name, BindingFlags.NonPublic)!;
            Assert.That(Marshal.SizeOf(type), Is.EqualTo(IntPtr.Size == 8 ? size64 : size32));
            Assert.That(Marshal.OffsetOf(type, field).ToInt32(), Is.EqualTo(IntPtr.Size == 8 ? offset64 : offset32));
        }

        /// <summary>Verifies non-Windows discovery exits before loading the native entry points.</summary>
        [Test]
        public void CanLoadTransportOutsideWindows()
        {
            Assert.That(WinUsbTransport.Instance.Enumerate(0xFFFE, 0xFFFD), Is.Empty);
            Assert.That(WinUsbIo.EnumerateWinUsbInterfaces(0xFFFE, 0xFFFD, 0, "None", Guid.Empty), Is.Empty);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Throws<PlatformNotSupportedException>(() => WinUsbIo.Device.Open("nonexistent"));
                Assert.Throws<PlatformNotSupportedException>(() => new WinUsbIo.DevicePath().Open(0x81));
            }
        }

        /// <summary>Checks exact interface serials, flexible port chains and descriptive identifiers.</summary>
        [Test]
        public void MatchesInterfaceMetadata()
        {
            ITouchInterface path = new WinUsbIo.DevicePath
            {
                Path = @"\\?\usb#vid_3356&pid_3003&mi_01#PDX-S123#{guid}",
                InterfaceNumber = 1,
                FriendlyName = "Touch Panel",
                InstanceId = "USB\\Instance",
                LocationPaths = new[] { "PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(2)#USB(3)" }
            };
            Assert.That(path.InterfaceNumber, Is.EqualTo(1));
            Assert.That(path.MatchesIdentifier(" pdx-s123 "), Is.True);
            Assert.That(path.MatchesIdentifier("S123"), Is.False);
            Assert.That(path.MatchesIdentifier("2.3"), Is.True);
            Assert.That(path.MatchesIdentifier("3-2"), Is.False);
            Assert.That(path.MatchesIdentifier("panel"), Is.True);
            Assert.That(path.MatchesIdentifier("instance"), Is.True);
        }

        /// <summary>Rejects malformed paths before slicing the VID and PID digits.</summary>
        /// <param name="path">Malformed Windows path.</param>
        [TestCase("vid_1")]
        [TestCase("vid_3356&pid_")]
        [TestCase("pid_0103&vid_00")]
        public void RejectsShortIdentifiers(string path)
        {
            var method = typeof(WinUsbIo).GetMethod("TryParseVidPid", BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.That(method.Invoke(null, new object?[] { path, null, null }), Is.False);
        }

        /// <summary>Checks overflow-safe bounds before the buffer is pinned for native I/O.</summary>
        /// <param name="offset">Transfer offset.</param>
        /// <param name="count">Transfer length.</param>
        /// <param name="timeout">Transfer timeout.</param>
        [TestCase(-1, 1, 100)]
        [TestCase(64, 1, 100)]
        [TestCase(1, int.MaxValue, 100)]
        [TestCase(1, -1, 100)]
        [TestCase(1, 1, -2)]
        public void RejectsOutOfBoundsNativeRequests(int offset, int count, int timeout)
        {
            var validate = typeof(WinUsbIo.Device).GetMethod("ValidateRange", BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate<Action<byte[], int, int, int>>();
            var buffer = new byte[64];
            Assert.Throws<ArgumentOutOfRangeException>(() => validate(buffer, offset, count, timeout));
            Assert.DoesNotThrow(() => validate(buffer, 0, 64, -1));
        }
    }
}
