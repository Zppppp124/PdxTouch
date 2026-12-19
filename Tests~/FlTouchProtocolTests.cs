using System;
using System.Collections.Generic;
using NUnit.Framework;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Replays the setup sequence with independent USB and HID fixtures.</summary>
    [TestFixture]
    public sealed class FlTouchProtocolTests
    {
        /// <summary>Builds a report descriptor with unrelated reports and nested global state.</summary>
        /// <param name="compact">Whether a finger contains six bytes instead of ten.</param>
        /// <param name="includeCount">Include the count field in the first finger.</param>
        /// <returns>A synthetic HID report descriptor.</returns>
        private static byte[] Fingers(bool compact, bool includeCount)
        {
            var bytes = new List<byte> { 0x05, 13, 0x09, 4, 0xA1, 1, 0x85, 2, 0x75, 8, 0xFE, 1, 55, 9 };
            for (var i = 0; i < (compact ? 10 : 6); i++)
            {
                bytes.AddRange(new byte[] { 0x09, 0x22, 0xA1, 2, 0xA4, 0x85, 7, 0x95, 1, 0x81, 2, 0xB4 });
                var size = (compact ? 6 : 10) + (includeCount && i == 0 ? 1 : 0);
                bytes.AddRange(new byte[] { 0x95, (byte)size, 0x81, 2, 0xC0 });
            }
            bytes.Add(0xC0);
            return bytes.ToArray();
        }

        /// <summary>Checks finger collections and the optional count field on both firmware families.</summary>
        /// <param name="compact">Expected six-byte layout.</param>
        /// <param name="count">Include an extra count byte.</param>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void DetectsFingerLayout(bool compact, bool count)
        {
            var descriptor = Fingers(compact, count);
            Assert.That(FlTouchDescriptor.TryParse(descriptor, descriptor.Length, out var layout, out _), Is.True);
            Assert.That(layout, Is.EqualTo(compact ? FlTouchLayout.Compact : FlTouchLayout.Eraser));
            for (var length = 0; length < descriptor.Length; length++)
            {
                Assert.That(FlTouchDescriptor.TryParse(descriptor, length, out _, out _), Is.False);
            }
        }

        /// <summary>Accepts extra vendor fields in the first collection only.</summary>
        /// <param name="compact">Whether to expect Compact reports.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void DetectsLayoutFromUniformTail(bool compact)
        {
            var descriptor = Fingers(compact, false);
            var firstCount = Array.IndexOf(descriptor, (byte)0x95, Array.IndexOf(descriptor, (byte)0xB4)) + 1;
            descriptor[firstCount] += 2;
            Assert.That(FlTouchDescriptor.TryParse(descriptor, descriptor.Length, out var layout, out var detail), Is.True);
            Assert.That(layout, Is.EqualTo(compact ? FlTouchLayout.Compact : FlTouchLayout.Eraser));
            Assert.That(detail, Does.Contain("fingers-tail"));
            var secondCount = Array.IndexOf(descriptor, (byte)0x95, Array.IndexOf(descriptor, (byte)0xB4, firstCount)) + 1;
            descriptor[secondCount]++;
            Assert.That(FlTouchDescriptor.TryParse(descriptor, descriptor.Length, out _, out _), Is.False);
        }

        /// <summary>Falls back to usage counts when the firmware groups all IDs into one collection.</summary>
        [Test]
        public void DetectsGroupedContactIds()
        {
            var grouped = new byte[] { 0x05, 13, 0x09, 0x22, 0xA1, 2, 0x85, 2, 0x75, 8, 0x95, 10,
                0x09, 0x51, 0x81, 2, 0xC0 };
            Assert.That(FlTouchDescriptor.TryParse(grouped, grouped.Length, out var layout, out _), Is.True);
            Assert.That(layout, Is.EqualTo(FlTouchLayout.Compact));
        }

        /// <summary>Checks flat HID fields, extended usages and usage ranges.</summary>
        [Test]
        public void DetectsFlatContactIdsAndDimensions()
        {
            var flat = new byte[] { 0x85, 2, 0x75, 8, 0x95, 10, 0x0B, 0x51, 0, 13, 0, 0x81, 2,
                0x05, 13, 0x19, 0x48, 0x29, 0x49, 0x81, 2 };
            Assert.That(FlTouchDescriptor.TryParse(flat, 13, out var compact, out _), Is.True);
            Assert.That(compact, Is.EqualTo(FlTouchLayout.Compact));
            Assert.That(FlTouchDescriptor.TryParse(flat, flat.Length, out _, out _), Is.False);
            flat[5] = 6;
            Assert.That(FlTouchDescriptor.TryParse(flat, flat.Length, out var eraser, out _), Is.True);
            Assert.That(eraser, Is.EqualTo(FlTouchLayout.Eraser));
            flat[1] = 1;
            Assert.That(FlTouchDescriptor.TryParse(flat, flat.Length, out _, out _), Is.False);
        }

        /// <summary>Rejects malformed lengths, unbalanced collections and impossible field counts.</summary>
        [Test]
        public void RejectsInvalidDescriptors()
        {
            Assert.That(FlTouchDescriptor.TryParse(null, 0, out _, out _), Is.False);
            Assert.That(FlTouchDescriptor.TryParse(new byte[1], 2, out _, out _), Is.False);
            foreach (var bytes in new[]
            {
                new byte[4097], new byte[] { 0xFE, 4, 1 }, new byte[] { 0x75 }, new byte[] { 0xB4 },
                new byte[] { 0xC0 }, new byte[] { 0x85, 2, 0x75, 8, 0x97, 255, 255, 255, 255, 0x81, 2 }
            })
            {
                Assert.That(FlTouchDescriptor.TryParse(bytes, bytes.Length, out var fallback, out _), Is.False);
                Assert.That(fallback, Is.EqualTo(FlTouchLayout.Eraser));
            }
        }

        /// <summary>Requires feature 3 before feature 4, and rejects incomplete writes and invalid replies.</summary>
        /// <param name="failure">Failure injected into the transport.</param>
        [TestCase("query")]
        [TestCase("short")]
        [TestCase("id")]
        [TestCase("mode")]
        [TestCase("partial")]
        public void RejectsFailedNegotiation(string failure)
        {
            var calls = 0;
            bool Transfer(byte type, byte request, ushort value, ushort index, byte[] data, int offset, int count, out int size)
            {
                calls++;
                size = count;
                if (calls == 1)
                {
                    Assert.That((type, request, value, index, offset, count), Is.EqualTo((0xA1, 1, 0x0303, 0, 0, 2)));
                    data[0] = failure == "id" ? (byte)4 : (byte)3;
                    size = failure == "short" ? 1 : 2;
                    return failure != "query";
                }
                Assert.That(calls, Is.EqualTo(2));
                Assert.That((type, request, value, index, offset, count), Is.EqualTo((0x21, 9, 0x0304, 0, 0, 3)));
                Assert.That(data, Is.EqualTo(new byte[] { 4, 2, 0 }));
                size = 2;
                return failure != "mode";
            }
            Assert.Throws<InvalidOperationException>(() => FlTouchProtocol.Initialize(Transfer, out _));
            Assert.Throws<ArgumentNullException>(() => FlTouchProtocol.Initialize(null!, out _));
        }

        /// <summary>Uses the size for interface zero and only the valid descriptor prefix.</summary>
        /// <param name="fixture">Configuration or descriptor variation.</param>
        [TestCase("normal")]
        [TestCase("missing-config")]
        [TestCase("bad-length")]
        [TestCase("truncated")]
        [TestCase("missing-report")]
        public void HandlesOptionalDescriptors(string fixture)
        {
            var report = Fingers(true, false);
            var config = new byte[]
            {
                9, 2, 48, 0, 2, 1, 0, 0, 0,
                9, 4, 1, 0, 0, 3, 0, 0, 0, 9, 0x21, 0, 0, 0, 1, 0x22, 32, 0,
                9, 4, 0, 0, 0, 3, 0, 0, 0, 12, 0x21, 0, 0, 0, 2, 0x23, 1, 0, 0x22, 0, 1
            };
            if (fixture == "bad-length")
            {
                config[47] = 0xFF;
            }
            var calls = new List<int>();
            bool Transfer(byte type, byte request, ushort value, ushort index, byte[] data, int offset, int count, out int size)
            {
                calls.Add(value);
                size = count;
                if (value == 0x0303)
                {
                    data[0] = 3;
                    return true;
                }
                if (value == 0x0304)
                {
                    return true;
                }
                if (value == 0x0200)
                {
                    Array.Copy(config, data, count);
                    return fixture != "missing-config";
                }
                Assert.That(type, Is.EqualTo(0x81));
                Assert.That(count, Is.EqualTo(fixture is "missing-config" or "bad-length" ? 1024 : 256));
                Array.Copy(report, data, report.Length);
                size = fixture == "truncated" ? report.Length - 1 : report.Length;
                return fixture != "missing-report";
            }
            var layout = FlTouchProtocol.Initialize(Transfer, out var detail);
            var fallback = fixture is "truncated" or "missing-report";
            Assert.That(layout, Is.EqualTo(fallback ? FlTouchLayout.Eraser : FlTouchLayout.Compact));
            Assert.That(detail.Contains("fallback=Eraser"), Is.EqualTo(fallback));
            Assert.That(calls, Is.EqualTo(fixture == "missing-config"
                ? new[] { 0x0303, 0x0304, 0x0200, 0x2200 }
                : new[] { 0x0303, 0x0304, 0x0200, 0x0200, 0x2200 }));
        }
    }
}
