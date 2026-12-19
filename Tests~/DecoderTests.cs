using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Validates accepted transfer boundaries and ordered decoder callbacks.</summary>
    [TestFixture]
    public sealed class DecoderTests
    {
        /// <summary>Copies each borrowed batch before the next report may reuse it.</summary>
        private sealed class Trace : IPdxSink
        {
            /// <summary>Gets publications in wire order.</summary>
            public List<(string Kind, PdxContact[] Points)> Events { get; } = new();

            /// <inheritdoc/>
            public void OnDelta(PdxContact contact)
            {
                Events.Add(("delta", new[] { contact }));
            }

            /// <inheritdoc/>
            public void OnReleases(IReadOnlyList<PdxContact> contacts)
            {
                Events.Add(("release", contacts.ToArray()));
            }

            /// <inheritdoc/>
            public void OnFrame(IReadOnlyList<PdxContact> contacts)
            {
                Events.Add(("frame", contacts.ToArray()));
            }
        }

        /// <summary>Rejects unsupported USB layouts and invalid caller ranges.</summary>
        [Test]
        public void ValidatesArguments()
        {
            var trace = new Trace();
            Assert.Throws<ArgumentOutOfRangeException>(() => new PdxDecoder(2, trace));
            Assert.Throws<ArgumentNullException>(() => new PdxDecoder(0, null!));
            var decoder = new PdxDecoder(1, trace);
            Assert.Throws<ArgumentNullException>(() => decoder.Feed(null!, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => decoder.Feed(new byte[64], -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => decoder.Feed(new byte[64], 65));
        }

        /// <summary>Rejects short, oversized and unrelated packets without consuming stale bytes.</summary>
        /// <param name="board">USB interface number.</param>
        /// <param name="minimum">Smallest valid transfer size.</param>
        /// <param name="endpoint">Expected input endpoint.</param>
        [TestCase(0, 62, 0x81)]
        [TestCase(1, 61, 0x82)]
        public void EnforcesTransferBounds(int board, int minimum, int endpoint)
        {
            var trace = new Trace();
            var decoder = new PdxDecoder((byte)board, trace);
            Assert.That(decoder.EndpointId, Is.EqualTo(endpoint));
            Assert.That(decoder.IsAt32, Is.EqualTo(board == 0));
            var bytes = board == 0 ? Reports.At32(1) : Reports.Modern(1, 2);
            Array.Resize(ref bytes, 65);
            for (var length = 0; length < minimum; length++)
            {
                Assert.That(decoder.Feed(bytes, length), Is.False);
            }
            Assert.That(decoder.Feed(bytes, 65), Is.False);
            bytes[0] = 3;
            Assert.That(decoder.Feed(bytes, 64), Is.False);
            Assert.That(trace.Events, Is.Empty);
            bytes[0] = 2;
            Assert.That(decoder.Feed(bytes, minimum), Is.True);
            Assert.That(trace.Events, Has.Count.EqualTo(1));
        }

        /// <summary>Checks skipped slots, high IDs, little-endian coordinates and a same-report pulse.</summary>
        [Test]
        public void ModernReportsPreserveSlotOrder()
        {
            var trace = new Trace();
            var decoder = new PdxDecoder(1, trace);
            var bytes = Reports.Modern(0x12AB, 0xCD34, 255, 7);
            Reports.Write(bytes, 7, 0, 0, 2, 0);
            Reports.Write(bytes, 55, 1, 2, 255, 4);
            decoder.Feed(bytes, 64);
            Assert.That(trace.Events.Select(e => e.Kind), Is.EqualTo(new[] { "delta", "delta" }));
            var first = trace.Events[0].Points.Single();
            var last = trace.Events[1].Points.Single();
            Assert.That((first.X, first.Y, first.Id, first.IsPressed),
                Is.EqualTo(((ushort)0x12AB, (ushort)0xCD34, (byte)255, true)));
            Assert.That((last.Id, last.IsPressed), Is.EqualTo(((byte)255, false)));
        }

        /// <summary>Checks the full count range, including last-packet padding and values above forty.</summary>
        /// <param name="count">Total contacts in the frame.</param>
        [TestCase(1)]
        [TestCase(6)]
        [TestCase(7)]
        [TestCase(40)]
        [TestCase(41)]
        [TestCase(255)]
        public void At32CommitsOnlyCompleteFrames(int count)
        {
            var trace = new Trace();
            var decoder = new PdxDecoder(0, trace);
            for (var start = 0; start < count; start += 6)
            {
                Assert.That(trace.Events, Is.Empty);
                var bytes = Reports.At32(start == 0 ? (byte)count : (byte)0, (byte)start);
                Assert.That(decoder.Feed(bytes, 62), Is.True);
            }
            var frame = trace.Events.Single();
            Assert.That(frame.Kind, Is.EqualTo("frame"));
            Assert.That(frame.Points.Select(p => (int)p.Id), Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(frame.Points.All(p => p.IsPressed), Is.True);
        }

        /// <summary>Area overrides the tip switch and release batches precede the final snapshot.</summary>
        [Test]
        public void At32PublishesReleasesBeforeCompletion()
        {
            var trace = new Trace();
            var decoder = new PdxDecoder(0, trace);
            var head = Reports.At32(8);
            head[1] = 7;
            head[7] = 0;
            decoder.Feed(head, 64);
            Assert.That(trace.Events.Single().Points.Single().IsPressed, Is.False);
            var tail = Reports.At32(0, 6);
            tail[7] = 0;
            tail[10] = 1;
            tail[17] = 0;
            decoder.Feed(tail, 64);
            Assert.That(trace.Events.Select(e => e.Kind), Is.EqualTo(new[] { "release", "release", "frame" }));
            Assert.That(trace.Events[1].Points.Single().Id, Is.EqualTo(7));
            Assert.That(trace.Events[2].Points.Select(p => p.IsPressed),
                Is.EqualTo(new[] { false, true, true, true, true, true, true, false }));
        }

        /// <summary>Never splices unrelated frames, discarded fragments or different connections.</summary>
        [Test]
        public void At32ResynchronizesAfterNewHeaderShortReportAndReset()
        {
            var trace = new Trace();
            var decoder = new PdxDecoder(0, trace);
            var continuation = Reports.At32(0, 6);
            Assert.That(decoder.Feed(continuation, 64), Is.False);
            decoder.Feed(Reports.At32(7), 64);
            decoder.Reset();
            Assert.That(decoder.Feed(continuation, 64), Is.False);
            decoder.Feed(Reports.At32(7), 64);
            Assert.That(decoder.Feed(continuation, 61), Is.False);
            Assert.That(decoder.Feed(continuation, 64), Is.False);
            decoder.Feed(Reports.At32(7), 64);
            decoder.Feed(Reports.At32(1, 88), 64);
            Assert.That(trace.Events.Single().Points.Single().Id, Is.EqualTo(88));
        }

#if PDX_SPAN
        /// <summary>Accepts a nonzero-offset span without reading stale prefix or suffix bytes.</summary>
        [Test]
        public void ReadsOnlyTheSuppliedSlice()
        {
            var trace = new Trace();
            var decoder = new PdxDecoder(1, trace);
            var frame = new byte[80];
            Reports.Modern(42, 76, 98).CopyTo(frame, 5);
            Assert.That(decoder.Feed(frame.AsSpan(5, 60)), Is.False);
            Assert.That(decoder.Feed(frame.AsSpan(5, 61)), Is.True);
            Assert.That(trace.Events.Single().Points.Single().Id, Is.EqualTo(98));
        }
#endif
    }
}
