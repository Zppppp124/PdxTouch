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

        /// <summary>Exercises FLTouch split frames, unpadded final fragments and stale unused slots.</summary>
        /// <param name="compact">Use the six-byte status format.</param>
        /// <param name="count">Total frame size in contacts.</param>
        [TestCase(false, 1)]
        [TestCase(false, 6)]
        [TestCase(false, 7)]
        [TestCase(false, 255)]
        [TestCase(true, 1)]
        [TestCase(true, 10)]
        [TestCase(true, 11)]
        [TestCase(true, 255)]
        public void FlTouchCommitsOnlyDeclaredSlots(bool compact, int count)
        {
            var sink = new Trace();
            var layout = compact ? FlTouchLayout.Compact : FlTouchLayout.Eraser;
            var decoder = PdxDecoder.CreateFlTouch(layout, sink);
            Assert.That(decoder.IsAt32, Is.False);
            Assert.That(decoder.EndpointId, Is.EqualTo(0x81));
            var capacity = compact ? 10 : 6;
            for (var start = 0; start < count; start += capacity)
            {
                Assert.That(sink.Events, Is.Empty);
                var packet = Reports.Fl(compact, start == 0 ? (byte)count : (byte)0, (byte)start);
                var slots = Math.Min(capacity, count - start);
                Assert.That(decoder.Feed(packet, 2 + slots * (compact ? 6 : 10)), Is.True);
                Assert.That(decoder.LastFlReport.Status, Is.EqualTo(FlTouchReportStatus.Accepted));
                Assert.That(decoder.LastFlReport.Remaining, Is.EqualTo(count - start - slots));
            }
            var frame = sink.Events.Single();
            Assert.That(frame.Kind, Is.EqualTo("frame"));
            Assert.That(frame.Points.Select(c => (int)c.Id), Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(frame.Points.All(c => c.IsPressed && c.X == 720 && c.Y == 308), Is.True);
        }

        /// <summary>Distinguishes area-based presses from status-based presses and commits releases first.</summary>
        /// <param name="compact">Use the six-byte status format.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void FlTouchPublishesEarlyReleases(bool compact)
        {
            var sink = new Trace();
            var decoder = PdxDecoder.CreateFlTouch(compact ? FlTouchLayout.Compact : FlTouchLayout.Eraser, sink);
            var head = Reports.Fl(compact, compact ? (byte)11 : (byte)7);
            head[2] = compact ? (byte)0 : (byte)7;
            if (!compact)
            {
                head[11] = 0;
                head[12] = 0;
                head[21] = 0;
                head[18] = 1;
            }
            decoder.Feed(head, 64);
            var release = sink.Events.Single();
            Assert.That(release.Kind, Is.EqualTo("release"));
            Assert.That(release.Points.Single().Id, Is.Zero);
            decoder.Feed(Reports.Fl(compact, 0, 255), 64);
            Assert.That(sink.Events[1].Kind, Is.EqualTo("frame"));
            Assert.That(sink.Events[1].Points[1].IsPressed, Is.True);
            Assert.That(sink.Events[1].Points.Last().Id, Is.EqualTo(255));
        }

        /// <summary>Never splices a truncated continuation onto a later frame.</summary>
        /// <param name="compact">Use the six-byte status format.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void FlTouchRejectsTruncationAndResynchronizes(bool compact)
        {
            var sink = new Trace();
            var decoder = PdxDecoder.CreateFlTouch(compact ? FlTouchLayout.Compact : FlTouchLayout.Eraser, sink);
            var slots = compact ? 10 : 6;
            var head = Reports.Fl(compact, (byte)(slots + 1));
            var tail = Reports.Fl(compact, 0, 255);
            var needed = compact ? 8 : 12;
            for (var size = 1; size < needed; size++)
            {
                decoder.Feed(head, 62);
                Assert.That(decoder.Feed(tail, size), Is.False);
                Assert.That(decoder.LastFlReport.Status, Is.EqualTo(size == 1
                    ? FlTouchReportStatus.TruncatedHeader : FlTouchReportStatus.TruncatedSlots));
                Assert.That(decoder.LastFlReport.RequiredLength, Is.EqualTo(size == 1 ? 2 : needed));
                Assert.That(decoder.LastFlReport.DroppedContacts, Is.EqualTo(slots));
                Assert.That(decoder.Feed(tail, 64), Is.False);
                Assert.That(decoder.LastFlReport.Status, Is.EqualTo(FlTouchReportStatus.Orphan));
            }
            decoder.Feed(head, 64);
            Assert.That(decoder.Feed(head, 61), Is.False);
            Assert.That(decoder.Feed(tail, 64), Is.False);
            decoder.Feed(head, 64);
            var oversized = new byte[65];
            oversized[0] = 2;
            Assert.That(decoder.Feed(oversized, 65), Is.False);
            Assert.That(decoder.LastFlReport.Status, Is.EqualTo(FlTouchReportStatus.Oversized));
            Assert.That(decoder.Feed(tail, 64), Is.False);
            Assert.That(sink.Events, Is.Empty);
            decoder.Feed(head, 64);
            decoder.Feed(Reports.Fl(compact, 1, 99), 64);
            Assert.That(decoder.LastFlReport.DroppedContacts, Is.EqualTo(slots));
            Assert.That(sink.Events.Single().Points.Single().Id, Is.EqualTo(99));
            decoder.Feed(head, 64);
            decoder.Feed(new byte[] { 8 }, 1);
            Assert.That(decoder.LastFlReport.Status, Is.EqualTo(FlTouchReportStatus.Ignored));
            Assert.That(decoder.LastFlReport.Remaining, Is.EqualTo(1));
            decoder.Feed(Array.Empty<byte>(), 0);
            Assert.That(decoder.LastFlReport.Remaining, Is.EqualTo(1));
            Assert.That(decoder.Feed(tail, 64), Is.True);
            Assert.That(sink.Events.Last().Points.Last().Id, Is.EqualTo(255));
        }

#if PDX_SPAN
        /// <summary>Checks nonzero-offset FLTouch spans and lengths including omitted padding.</summary>
        /// <param name="layout">Firmware format.</param>
        /// <param name="length">Single-contact transfer length.</param>
        [TestCase(FlTouchLayout.Compact, 8)]
        [TestCase(FlTouchLayout.Eraser, 12)]
        public void FlTouchRespectsSpanBoundaries(FlTouchLayout layout, int length)
        {
            var sink = new Trace();
            var decoder = PdxDecoder.CreateFlTouch(layout, sink);
            var buffer = new byte[90];
            Reports.Fl(layout == FlTouchLayout.Compact, 1, 11).CopyTo(buffer, 8);
            Assert.That(decoder.Feed(buffer.AsSpan(8, length - 1)), Is.False);
            Assert.That(decoder.Feed(buffer.AsSpan(8, length)), Is.True);
            Assert.That(sink.Events.Single().Points.Single().Id, Is.EqualTo(11));
        }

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
