using System;
using System.Buffers.Binary;
using System.Collections.Generic;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Creates wire bytes independently of the production parser.</summary>
    internal static class Reports
    {
        /// <summary>Builds a report descriptor with unrelated reports and nested global state.</summary>
        /// <param name="compact">Whether a finger contains six bytes instead of ten.</param>
        /// <param name="includeCount">Include the count field in the first finger.</param>
        /// <returns>A synthetic HID report descriptor.</returns>
        internal static byte[] Fingers(bool compact, bool includeCount)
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

        /// <summary>Builds a complete FLTouch packet including stale unused slots.</summary>
        /// <param name="compact">Six-byte contacts if true, otherwise ten-byte contacts.</param>
        /// <param name="count">Total contacts in the frame, or zero for a continuation.</param>
        /// <param name="firstId">First contact ID in this transfer.</param>
        /// <param name="x">Horizontal coordinate.</param>
        /// <param name="y">Vertical coordinate.</param>
        /// <returns>One 64-byte transfer with consecutive IDs and nonzero pressure.</returns>
        internal static byte[] Fl(bool compact, byte count, byte firstId = 0, ushort x = 720, ushort y = 308)
        {
            var report = new byte[64];
            report[0] = 2;
            report[1] = count;
            var stride = compact ? 6 : 10;
            for (var i = 0; i < 60 / stride; i++)
            {
                var start = 2 + i * stride;
                Write(report, start, x, y, (byte)(firstId + i), 4);
                if (!compact)
                {
                    report[start + 9] = 1;
                }
            }
            return report;
        }

        /// <summary>Writes the fields shared by the layouts.</summary>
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
