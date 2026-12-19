using System;
using System.Diagnostics;

#nullable enable
namespace PdxTouch
{
    /// <summary>Immutable calibration, hit radii and contact lifetime for one panel.</summary>
    public sealed class TouchSettings
    {
        /// <summary>Gets the base radius on the 1440-unit canvas.</summary>
        public float Radius { get; }
        /// <summary>Gets the signed adjustment for A1–A8.</summary>
        public float A { get; }
        /// <summary>Gets the signed adjustment for B1–B8.</summary>
        public float B { get; }
        /// <summary>Gets the signed adjustment for C1 and C2.</summary>
        public float C { get; }
        /// <summary>Gets the signed adjustment for D1–D8.</summary>
        public float D { get; }
        /// <summary>Gets the signed adjustment for E1–E8.</summary>
        public float E { get; }
        /// <summary>Gets the maximum age of a held finger in milliseconds.</summary>
        public int TimeoutMilliseconds { get; }
        /// <summary>Gets the expiry threshold in Stopwatch ticks.</summary>
        internal long TimeoutTicks { get; }
        /// <summary>Gets the raw X value mapping to zero.</summary>
        public int MinX { get; }
        /// <summary>Gets the raw Y value mapping to zero.</summary>
        public int MinY { get; }
        /// <summary>Gets the raw X value mapping to 1440.</summary>
        public int MaxX { get; }
        /// <summary>Gets the raw Y value mapping to 1440.</summary>
        public int MaxY { get; }
        /// <summary>Gets whether the scaled axes are exchanged.</summary>
        public bool SwapAxes { get; }

        /// <summary>Creates a validated snapshot. Decreasing axes reverse direction.</summary>
        /// <param name="radius">Nonnegative canvas radius.</param>
        /// <param name="a">A adjustment.</param>
        /// <param name="b">B adjustment.</param>
        /// <param name="c">C adjustment.</param>
        /// <param name="d">D adjustment.</param>
        /// <param name="e">E adjustment.</param>
        /// <param name="timeoutMilliseconds">Maximum finger age. Zero expires on the next later poll.</param>
        /// <param name="minX">Raw horizontal origin.</param>
        /// <param name="minY">Raw vertical origin.</param>
        /// <param name="maxX">Raw horizontal end.</param>
        /// <param name="maxY">Raw vertical end.</param>
        /// <param name="swapAxes">Exchange the mapped coordinates.</param>
        /// <exception cref="ArgumentOutOfRangeException">A radius or timeout is invalid.</exception>
        /// <exception cref="ArgumentException">An axis has no extent.</exception>
        public TouchSettings(float radius, float a = 0, float b = 0, float c = 0, float d = 0, float e = 0,
            int timeoutMilliseconds = 20, ushort minX = 18432, ushort minY = 0,
            ushort maxX = 0, ushort maxY = 32767, bool swapAxes = true)
        {
            if (radius < 0 || float.IsNaN(radius) || float.IsInfinity(radius))
            {
                throw new ArgumentOutOfRangeException(nameof(radius));
            }
            if (timeoutMilliseconds < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
            }
            if (minX == maxX || minY == maxY)
            {
                throw new ArgumentException("Calibration axes must have nonzero length.");
            }
            Radius = radius;
            A = ValidateOffset(a, nameof(a));
            B = ValidateOffset(b, nameof(b));
            C = ValidateOffset(c, nameof(c));
            D = ValidateOffset(d, nameof(d));
            E = ValidateOffset(e, nameof(e));
            TimeoutMilliseconds = timeoutMilliseconds;
            TimeoutTicks = Stopwatch.Frequency / 1000 * timeoutMilliseconds
                + Stopwatch.Frequency % 1000 * timeoutMilliseconds / 1000;
            MinX = minX;
            MinY = minY;
            MaxX = maxX;
            MaxY = maxY;
            SwapAxes = swapAxes;
        }

        /// <summary>Rejects nonfinite effective radii before changing live state.</summary>
        /// <param name="value">Signed group offset.</param>
        /// <param name="name">Argument name for diagnostics.</param>
        /// <returns>The original offset.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The sum is not finite.</exception>
        private float ValidateOffset(float value, string name)
        {
            if (float.IsNaN(value) || float.IsInfinity(Radius + value))
            {
                throw new ArgumentOutOfRangeException(name);
            }
            return value;
        }
    }
}
