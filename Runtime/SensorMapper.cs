using System;

#nullable enable
namespace PdxTouch
{
    /// <summary>Maps raw coordinates to A, B, split C, D and E sensor bits.</summary>
    public static partial class SensorMapper
    {
        /// <summary>Maps a point using the host's calibration and group radii.</summary>
        /// <param name="x">Raw X coordinate.</param>
        /// <param name="y">Raw Y coordinate.</param>
        /// <param name="settings">Validated panel configuration.</param>
        /// <returns>The low 34 bits of the sensor mask, or zero outside the canvas.</returns>
        /// <exception cref="ArgumentNullException">No settings were provided.</exception>
        public static ulong Map(ushort x, ushort y, TouchSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }
            return MapRange(x, y, settings.MinX, settings.MinY, settings.MaxX, settings.MaxY, settings);
        }

        /// <summary>Maps fractional coordinates for hosts whose public mappers accept floating-point ranges.</summary>
        /// <param name="x">Raw X coordinate.</param>
        /// <param name="y">Raw Y coordinate.</param>
        /// <param name="minX">Raw X mapped to zero.</param>
        /// <param name="minY">Raw Y mapped to zero.</param>
        /// <param name="maxX">Raw X mapped to 1440.</param>
        /// <param name="maxY">Raw Y mapped to 1440.</param>
        /// <param name="settings">Radii and axis swap. Explicit ranges override the integer axes.</param>
        /// <returns>Sensor coverage, or zero for invalid or out-of-bounds coordinates.</returns>
        /// <exception cref="ArgumentNullException">The settings are missing.</exception>
        public static ulong MapRange(float x, float y, float minX, float minY, float maxX, float maxY,
            TouchSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }
            var u = (x - minX) * 1440f / (maxX - minX);
            var v = (y - minY) * 1440f / (maxY - minY);
            if (!(u >= 0 && u <= 1440 && v >= 0 && v <= 1440))
            {
                return 0;
            }
            if (settings.SwapAxes)
            {
                (u, v) = (v, u);
            }

            var mask = 0UL;
            for (var i = 0; i < Sensors.Length; i++)
            {
                var extra = i switch
                {
                    < 8 => settings.A,
                    < 16 => settings.B,
                    < 18 => settings.C,
                    < 26 => settings.D,
                    _ => settings.E
                };
                var radius = Math.Max(0, settings.Radius + extra);
                if (Sensors[i].Hit(u, v, radius))
                {
                    mask |= 1UL << i;
                }
            }
            return mask;
        }

        /// <summary>Stores a polygon and its bounds for cheap rejection.</summary>
        private sealed class Polygon
        {
            /// <summary>Stores absolute alternating canvas coordinates.</summary>
            private readonly int[] _xy;
            /// <summary>Left edge.</summary>
            private readonly int _left = 1440;
            /// <summary>Right edge.</summary>
            private readonly int _right;
            /// <summary>Top edge.</summary>
            private readonly int _top = 1440;
            /// <summary>Bottom edge.</summary>
            private readonly int _bottom;

            /// <summary>Precomputes the enclosing rectangle once per polygon.</summary>
            /// <param name="xy">Alternating absolute X and Y coordinates.</param>
            internal Polygon(params int[] xy)
            {
                _xy = xy;
                for (var i = 0; i < xy.Length; i += 2)
                {
                    _left = Math.Min(_left, xy[i]);
                    _right = Math.Max(_right, xy[i]);
                    _top = Math.Min(_top, xy[i + 1]);
                    _bottom = Math.Max(_bottom, xy[i + 1]);
                }
            }

            /// <summary>Combines ray casting with the original floating-point distance tests.</summary>
            /// <param name="x">Horizontal canvas position.</param>
            /// <param name="y">Vertical canvas position.</param>
            /// <param name="radius">Nonnegative contact radius.</param>
            /// <returns>Whether the point or its contact circle hits the sensor.</returns>
            internal bool Hit(float x, float y, float radius)
            {
                if (_left - x > radius || x - _right > radius || _top - y > radius || y - _bottom > radius)
                {
                    return false;
                }
                var inside = false;
                for (var i = 0; i < _xy.Length; i += 2)
                {
                    var j = i + 2 == _xy.Length ? 0 : i + 2;
                    var ax = (float)_xy[i];
                    var ay = (float)_xy[i + 1];
                    var bx = (float)_xy[j];
                    var by = (float)_xy[j + 1];
                    if ((by > y ^ ay > y) && x < (ax - bx) * (y - by) / (ay - by) + bx)
                    {
                        inside = !inside;
                    }
                    if (radius <= 0)
                    {
                        continue;
                    }
                    var dx = bx - ax;
                    var dy = by - ay;
                    var lengthSquared = dx * dx + dy * dy;
                    var t = lengthSquared == 0 ? 0 : ((x - ax) * dx + (y - ay) * dy) / lengthSquared;
                    t = Math.Max(0, Math.Min(1, t));
                    var px = x - (ax + t * dx);
                    var py = y - (ay + t * dy);
                    if ((float)Math.Sqrt(px * px + py * py) <= radius)
                    {
                        return true;
                    }
                }
                return inside;
            }
        }
    }
}
