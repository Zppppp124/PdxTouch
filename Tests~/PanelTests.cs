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
