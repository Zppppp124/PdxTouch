using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Replays complete input histories against a deterministic clock.</summary>
    [TestFixture]
    public sealed class PanelTests
    {
        /// <summary>E1 sensor bit.</summary>
        private const ulong E1 = 1UL << 26;
        /// <summary>B1 sensor bit.</summary>
        private const ulong B1 = 1UL << 8;
        /// <summary>Right center sensor bit.</summary>
        private const ulong C1 = 1UL << 16;
        /// <summary>Observed publications.</summary>
        private readonly List<(ulong Mask, long Tick)> _events = new();
        /// <summary>Simulated time.</summary>
        private long _now;
        /// <summary>Current test session.</summary>
        private PdxPanel _panel = null!;

        /// <summary>Creates an identity calibration for the test canvas.</summary>
        /// <param name="extra">Extra E radius.</param>
        /// <param name="timeout">Finger lifetime in milliseconds.</param>
        /// <returns>A complete immutable profile.</returns>
        private static TouchSettings Canvas(float extra = 0, int timeout = 20)
        {
            return new TouchSettings(0, e: extra, timeoutMilliseconds: timeout,
                minX: 0, maxX: 1440, maxY: 1440, swapAxes: false);
        }

        /// <summary>Opens a fresh modern connection.</summary>
        [SetUp]
        public void SetUp()
        {
            _events.Clear();
            _now = 100;
            _panel = new PdxPanel(Canvas(), (mask, tick) => _events.Add((mask, tick)), () => _now);
            _panel.Bind(1);
        }

        /// <summary>A press and release in one transfer must both reach the host latch.</summary>
        [Test]
        public void ForwardsIntermediateEdgesInOrder()
        {
            var packet = Reports.Modern(720, 308);
            Reports.Write(packet, 7, 0, 0, 1, 4);
            _panel.Feed(packet, packet.Length);
            _now = 101;
            _panel.Poll();
            Assert.That(_events, Is.EqualTo(new[] { (E1, 100L), (0UL, 100L), (0UL, 101L) }));
        }

        /// <summary>Exercises both extreme IDs and movement across independent and overlapping sensors.</summary>
        [Test]
        public void FingerReleaseLeavesOtherCoverageIntact()
        {
            _panel.Feed(Reports.Modern(720, 308, 0), 64);
            _panel.Feed(Reports.Modern(720, 308, 255), 64);
            _panel.Feed(Reports.Modern(0, 0, 0, 4), 64);
            Assert.That(_panel.Mask, Is.EqualTo(E1));
            _panel.Feed(Reports.Modern(780, 723, 0), 64);
            Assert.That(_panel.Mask, Is.EqualTo(E1 | C1));
            _panel.Feed(Reports.Modern(1600, 500, 255), 64);
            Assert.That(_panel.Mask, Is.EqualTo(C1));
        }

        /// <summary>Only idle contacts older than the configured age expire.</summary>
        [Test]
        public void ExpiresEachContactStrictlyAfterItsDeadline()
        {
            var interval = Stopwatch.Frequency * 20 / 1000;
            _panel.Feed(Reports.Modern(720, 308, 2), 64);
            _now += interval;
            _panel.Feed(Reports.Modern(780, 723, 3), 64);
            _panel.Poll();
            Assert.That(_panel.Mask, Is.EqualTo(E1 | C1));
            _now++;
            _panel.Poll();
            Assert.That(_panel.Mask, Is.EqualTo(C1));
            _now += interval;
            _panel.Poll();
            Assert.That(_panel.Mask, Is.Zero);
        }

        /// <summary>Schedules only live contacts and observes physical times across calibration edits.</summary>
        [Test]
        public void ExpiryDelayTracksTheOldestLiveContact()
        {
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.EqualTo(-1));
            _panel.Feed(Reports.Modern(1500, 300, 1), 64);
            Assert.That(_panel.Mask, Is.Zero);
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.InRange(20, 21));
            _now += Stopwatch.Frequency / 100;
            _panel.Feed(Reports.Modern(720, 308, 2), 64);
            _panel.Configure(Canvas(10));
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.InRange(10, 11));
            _now = 100 + Stopwatch.Frequency * 20 / 1000;
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.EqualTo(1));
            _now++;
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.Zero);
            _panel.Poll();
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.InRange(9, 11));
            _panel.Disconnect();
            Assert.That(_panel.GetExpiryDelayMilliseconds(), Is.EqualTo(-1));
        }

        /// <summary>Remaps without refreshing the physical timestamp.</summary>
        [Test]
        public void RetunesHeldContactsWithoutExtendingLifetime()
        {
            _panel.Feed(Reports.Modern(760, 430), 64);
            Assert.That(_panel.Mask, Is.EqualTo(B1));
            _now += Stopwatch.Frequency * 20 / 1000;
            _panel.Configure(Canvas(40));
            Assert.That(_panel.Mask, Is.EqualTo(B1 | E1));
            Assert.That(_events[^1].Tick, Is.EqualTo(_now));
            _now++;
            _panel.Configure(Canvas(timeout: 200));
            Assert.That(_panel.Mask, Is.Zero);
            _panel.Feed(Reports.Modern(720, 308), 64);
            _now++;
            _panel.Configure(Canvas(timeout: 0));
            Assert.That(_panel.Mask, Is.Zero);
        }

        /// <summary>A complete frame replaces omitted contacts, with releases visible while waiting.</summary>
        [Test]
        public void At32ReleasesEarlyAndReplacesByFrame()
        {
            Assert.That(_panel.Bind(0), Is.EqualTo(0x81));
            Assert.That(_panel.IsAt32, Is.True);
            _panel.Feed(Reports.At32(1), 64);
            var first = Reports.At32(7, x: 780, y: 723);
            first[7] = 0;
            _panel.Feed(first, 64);
            Assert.That(_panel.Mask, Is.Zero);
            _panel.Configure(Canvas(40));
            _panel.Feed(Reports.At32(0, 6, 760, 430), 64);
            Assert.That(_panel.Mask, Is.EqualTo(C1 | B1 | E1));
            _panel.Feed(Reports.At32(1, 8, 780, 723), 64);
            Assert.That(_panel.Mask, Is.EqualTo(C1));
        }

        /// <summary>Unplug drops fragments and releases exactly once. Other panels stay live.</summary>
        [Test]
        public void IsolatesConnectionsAndDropsLateReports()
        {
            var other = new PdxPanel(Canvas(), (_, _) => { });
            other.Bind(1);
            other.Feed(Reports.Modern(780, 723), 64);
            _panel.Bind(0);
            _panel.Feed(Reports.At32(1), 64);
            _panel.Feed(Reports.At32(7), 64);
            _panel.Disconnect();
            _panel.Disconnect();
            Assert.That(_events, Is.EqualTo(new[] { (E1, 100L), (0UL, 100L) }));
            Assert.That(_panel.Feed(Reports.At32(1), 64), Is.False);
            _panel.Bind(0);
            Assert.That(_panel.Feed(Reports.At32(0, 6), 64), Is.False);
            Assert.That(other.Mask, Is.EqualTo(C1));
        }

        /// <summary>Invalid settings and unsupported interfaces preserve the last valid session.</summary>
        [Test]
        public void RejectsInvalidChangesBeforeMutatingState()
        {
            _panel.Feed(Reports.Modern(720, 308), 64);
            var previous = _panel.Settings;
            Assert.Throws<ArgumentNullException>(() => _panel.Configure(null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => _panel.Bind(9));
            Assert.That(_panel.Settings, Is.SameAs(previous));
            Assert.That(_panel.Mask, Is.EqualTo(E1));
        }

        /// <summary>Exercises held contacts, early releases, recalibration and per-ID expiry.</summary>
        /// <param name="layout">Negotiated layout.</param>
        [TestCase(FlTouchLayout.Eraser)]
        [TestCase(FlTouchLayout.Compact)]
        public void FlTouchTracksPhysicalContactsAndTimeouts(FlTouchLayout layout)
        {
            var compact = layout == FlTouchLayout.Compact;
            var expired = new List<byte>();
            _panel.FingerExpired += expired.Add;
            _panel.Configure(Canvas(timeout: 100));
            Assert.That(_panel.BindFlTouch(layout), Is.EqualTo(0x81));
            Assert.That(_panel.FlLayout, Is.EqualTo(layout));
            Assert.That(_panel.IsAt32, Is.False);
            var first = Reports.Fl(compact, 2, 254, 760, 430);
            _panel.Feed(first, 64);
            Assert.That(_panel.Mask, Is.EqualTo(B1));
            var next = Reports.Fl(compact, compact ? (byte)11 : (byte)7, 254);
            next[compact ? 2 : 11] = 0;
            _panel.Feed(next, 64);
            Assert.That(_panel.Mask, Is.EqualTo(B1), "The second finger still covers B1");
            _now += Stopwatch.Frequency / 10;
            _panel.Configure(Canvas(40, 100));
            Assert.That(_panel.Mask, Is.EqualTo(B1 | E1));
            Assert.That(expired, Is.Empty);
            _now++;
            _panel.Configure(Canvas(40, 200));
            _panel.Poll();
            Assert.That(_panel.Mask, Is.Zero);
            Assert.That(expired, Is.EqualTo(new byte[] { 255 }));
        }

        /// <summary>Prevents late transfers and pending snapshots from crossing a firmware change.</summary>
        [Test]
        public void FlTouchSwitchesOnlyAfterSuccessfulBinding()
        {
            _panel.BindFlTouch(FlTouchLayout.Eraser);
            _panel.Feed(Reports.Fl(false, 1), 12);
            Assert.Throws<ArgumentOutOfRangeException>(() => _panel.BindFlTouch((FlTouchLayout)17));
            Assert.That(_panel.Mask, Is.EqualTo(E1));
            _panel.Feed(Reports.Fl(false, 7), 64);
            _panel.Disconnect();
            Assert.That(_panel.FlLayout, Is.Null);
            Assert.That(_panel.Feed(Reports.Fl(false, 1), 64), Is.False);
            Assert.That(_events, Is.EqualTo(new[] { (E1, 100L), (0UL, 100L) }));
            _panel.BindFlTouch(FlTouchLayout.Compact);
            Assert.That(_panel.Feed(Reports.Fl(true, 0), 64), Is.False);
            _panel.Feed(Reports.Fl(true, 1, 7, 780, 723), 8);
            Assert.That(_panel.Mask, Is.EqualTo(C1));
            _panel.Bind(0);
            Assert.That(_panel.FlLayout, Is.Null);
            Assert.That(_panel.Mask, Is.Zero);
            Assert.That(_panel.IsAt32, Is.True);
        }

        /// <summary>Checks that a warmed release batch and split frame reuse their storage.</summary>
        /// <param name="layout">Selected FLTouch format.</param>
        [TestCase(FlTouchLayout.Eraser)]
        [TestCase(FlTouchLayout.Compact)]
        public void FlTouchReusesSplitFrameStorage(FlTouchLayout layout)
        {
            var compact = layout == FlTouchLayout.Compact;
            var panel = new PdxPanel(Canvas(), (_, _) => { }, () => 1);
            panel.BindFlTouch(layout);
            var head = Reports.Fl(compact, compact ? (byte)11 : (byte)7);
            var tail = Reports.Fl(compact, 0, 255);
            head[compact ? 2 : 11] = 0;
            long before = 0;
            for (var i = 0; i < 11000; i++)
            {
                if (i == 1000)
                {
                    before = GC.GetAllocatedBytesForCurrentThread();
                }
                panel.Feed(head, 62);
                panel.Feed(tail, 64);
                panel.Poll();
            }
            Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
        }

        /// <summary>Verifies that steady-state report handling is allocation free.</summary>
        /// <param name="at32">Whether to use a full AT32 frame.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void ReusesBuffersAfterWarmup(bool at32)
        {
            var panel = new PdxPanel(Canvas(), (_, _) => { }, () => 1);
            panel.Bind(at32 ? (byte)0 : (byte)1);
            var data = at32 ? Reports.At32(6) : Reports.Modern(720, 308);
            for (var i = 0; i < 1000; i++)
            {
                panel.Feed(data, 64);
                panel.Poll();
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10000; i++)
            {
                panel.Feed(data, 64);
                panel.Poll();
            }
            var delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(delta, Is.Zero);
        }
    }
}
