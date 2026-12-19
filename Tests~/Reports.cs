using System;
using System.Buffers.Binary;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Creates wire bytes independently of the production parser.</summary>
    internal static class Reports
    {
        /// <summary>Creates a one-contact modern report.</summary>
        /// <param name="x">Raw X coordinate.</param>
        /// <param name="y">Raw Y coordinate.</param>
        /// <param name="id">Finger ID.</param>
        /// <param name="status">Slot status, including the tip switch.</param>
        /// <returns>A full USB transfer.</returns>
        internal static byte[] Modern(ushort x, ushort y, byte id = 1, byte status = 1)
        {
            var report = new byte[64];
            report[0] = 2;
            Write(report, 1, x, y, id, status);
            return report;
        }

        /// <summary>Creates an AT32 fragment with six consecutive active IDs.</summary>
        /// <param name="count">Frame size, or zero for a continuation.</param>
        /// <param name="firstId">First slot ID.</param>
        /// <param name="x">Raw X coordinate.</param>
        /// <param name="y">Raw Y coordinate.</param>
        /// <returns>A transfer with nonzero width and a clear tip switch.</returns>
        internal static byte[] At32(byte count, byte firstId = 0, ushort x = 720, ushort y = 308)
        {
            var report = new byte[64];
            report[0] = 2;
            report[61] = count;
            for (var i = 0; i < 6; i++)
            {
                var start = 1 + 10 * i;
                Write(report, start, x, y, (byte)(firstId + i), 4);
                report[start + 6] = 1;
            }
            return report;
        }

        /// <summary>Writes the fields shared by both layouts.</summary>
        /// <param name="report">Destination.</param>
        /// <param name="start">Slot offset.</param>
        /// <param name="x">Horizontal position.</param>
        /// <param name="y">Vertical position.</param>
        /// <param name="id">Finger ID.</param>
        /// <param name="status">Raw status.</param>
        internal static void Write(byte[] report, int start, ushort x, ushort y, byte id, byte status)
        {
            report[start] = status;
            report[start + 1] = id;
            BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(start + 2), x);
            BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(start + 4), y);
        }
    }
}
