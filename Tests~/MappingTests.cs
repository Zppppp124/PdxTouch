using System;
using NUnit.Framework;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Checks the physical bit layout, calibration and contact geometry.</summary>
    [TestFixture]
    public sealed class MappingTests
    {
        /// <summary>Uses the 1440-unit canvas without a coordinate transform.</summary>
        private static readonly TouchSettings Canvas = new(0, minX: 0, maxX: 1440, maxY: 1440, swapAxes: false);

        /// <summary>Preserves fractional origins, descending axes and invalid range handling.</summary>
        [Test]
        public void MapsFloatingPointHostRanges()
        {
            var expected = SensorMapper.Map(720, 308, Canvas);
            Assert.That(SensorMapper.MapRange(-0.25f, 308.5f, 719.75f, 0.5f, -720.25f, 1440.5f, Canvas),
                Is.EqualTo(expected));
            Assert.That(SensorMapper.MapRange(0, 0, 0, 0, 0, 1440, Canvas), Is.Zero);
            Assert.That(SensorMapper.MapRange(float.NaN, 0, 0, 0, 1440, 1440, Canvas), Is.Zero);
            Assert.Throws<ArgumentNullException>(() => SensorMapper.MapRange(0, 0, 0, 0, 1, 1, null!));
        }

        /// <summary>Uses a point well inside every region to catch index shifts, including split C.</summary>
        [Test]
        public void MapsAllPhysicalBitsInCabinetOrder()
        {
            (ushort X, ushort Y)[] points =
            {
                (930, 200), (1230, 490), (1230, 950), (930, 1240),
                (510, 1240), (210, 950), (210, 490), (510, 200),
                (830, 440), (1000, 610), (1000, 830), (830, 1000),
                (610, 1000), (440, 830), (440, 610), (610, 440),
                (780, 723), (660, 723),
                (720, 100), (1160, 280), (1340, 720), (1160, 1160),
                (720, 1340), (280, 1160), (100, 720), (280, 280),
                (720, 308), (1010, 430), (1133, 720), (1010, 1010),
                (720, 1126), (430, 1010), (313, 720), (430, 430)
            };
            Assert.That(points, Has.Length.EqualTo(34));
            for (var bit = 0; bit < points.Length; bit++)
            {
                var (x, y) = points[bit];
                Assert.That(SensorMapper.Map(x, y, Canvas), Is.EqualTo(1UL << bit), $"({x},{y}) bit {bit}");
            }
        }

        /// <summary>Checks the default inverted X axis, axis swap and a custom calibration.</summary>
        [Test]
        public void SupportsBoardCoordinatesAndReversedAxes()
        {
            var board = new TouchSettings(0);
            Assert.That(SensorMapper.Map(14490, 16384, board), Is.EqualTo(1UL << 26));
            Assert.That(SensorMapper.Map(9178, 17749, board), Is.EqualTo(1UL << 16));
            var reversed = new TouchSettings(0, minX: 10, minY: 1440, maxX: 2890, maxY: 0, swapAxes: false);
            Assert.That(SensorMapper.Map(1450, 1132, reversed), Is.EqualTo(1UL << 26));
            Assert.That(SensorMapper.Map(9, 1132, reversed), Is.Zero);
        }

        /// <summary>Rejects off-canvas input even when the radius would reach a sensor.</summary>
        [Test]
        public void RejectsPointsOutsideCalibratedArea()
        {
            var wide = new TouchSettings(2000);
            Assert.That(SensorMapper.Map(18433, 10000, wide), Is.Zero);
            Assert.That(SensorMapper.Map(300, 32768, wide), Is.Zero);
            Assert.That(SensorMapper.Map(0, 0, wide), Is.EqualTo((1UL << 34) - 1));
        }

        /// <summary>Checks per-group signed offsets and simultaneous hits.</summary>
        [Test]
        public void AdjustsOnlyTheRequestedSensorGroup()
        {
            var wider = new TouchSettings(0, e: 40, minX: 0, maxX: 1440, maxY: 1440, swapAxes: false);
            var smaller = new TouchSettings(40, e: -60, minX: 0, maxX: 1440, maxY: 1440, swapAxes: false);
            Assert.That(SensorMapper.Map(760, 430, Canvas), Is.EqualTo(1UL << 8));
            Assert.That(SensorMapper.Map(760, 430, wider), Is.EqualTo((1UL << 8) | (1UL << 26)));
            Assert.That(SensorMapper.Map(760, 430, smaller) & (1UL << 26), Is.Zero);
        }

        /// <summary>Includes exact circle-edge tangencies, even on polygons with a repeated endpoint.</summary>
        [Test]
        public void IncludesEdgeAndVertexTangencies()
        {
            var circle = new TouchSettings(10, minX: 0, maxX: 1440, maxY: 1440, swapAxes: false);
            const ulong e2 = 1UL << 27;
            Assert.That(SensorMapper.Map(920, 430, circle) & e2, Is.EqualTo(e2));
            Assert.That(SensorMapper.Map(919, 430, circle) & e2, Is.Zero);
            Assert.That(SensorMapper.Map(924, 342, circle) & e2, Is.EqualTo(e2));
            Assert.That(SensorMapper.Map(923, 342, circle) & e2, Is.Zero);
        }

        /// <summary>Rejects degenerate axes, negative timeouts and nonfinite radii.</summary>
        [Test]
        public void RejectsInvalidConfigurations()
        {
            Assert.Throws<ArgumentNullException>(() => SensorMapper.Map(0, 0, null!));
            Assert.Throws<ArgumentException>(() => new TouchSettings(0, minX: 0));
            Assert.Throws<ArgumentException>(() => new TouchSettings(0, maxY: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchSettings(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchSettings(float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchSettings(0, c: float.PositiveInfinity));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchSettings(float.MaxValue, d: float.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchSettings(0, timeoutMilliseconds: -1));
        }
    }
}
