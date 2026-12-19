// FLTouch HID interpretation adapted from MuNET-OSS/AquaMai (233fa2e).
using System.Collections.Generic;

#nullable enable
namespace PdxTouch
{
    /// <summary>Identifies FLTouch report 2 without interpreting unrelated report IDs.</summary>
    public static class FlTouchDescriptor
    {
        /// <summary>HID Digitizers page, Finger.</summary>
        private const uint Finger = 0x000D0022;
        /// <summary>HID Digitizers page, Width.</summary>
        private const uint Width = 0x000D0048;
        /// <summary>HID Digitizers page, Height.</summary>
        private const uint Height = 0x000D0049;
        /// <summary>HID Digitizers page, Contact Identifier.</summary>
        private const uint ContactId = 0x000D0051;

        /// <summary>HID global items affected by Push and Pop.</summary>
        private struct Globals
        {
            /// <summary>High word of short usage items.</summary>
            public uint Page;
            /// <summary>Bits per input field.</summary>
            public uint Size;
            /// <summary>Number of fields in the next input item.</summary>
            public uint Count;
            /// <summary>Selected report ID.</summary>
            public uint Id;
        }

        /// <summary>Local usages are consumed by the next main item.</summary>
        private sealed class Usages
        {
            /// <summary>Individual extended usages.</summary>
            private readonly List<uint> _items = new List<uint>(8);
            /// <summary>First usage of a declared range.</summary>
            private uint? _minimum;
            /// <summary>Last usage of a declared range.</summary>
            private uint? _maximum;

            /// <summary>Records a local item, including a possible usage range.</summary>
            /// <param name="tag">Local item tag.</param>
            /// <param name="value">Usage with its page in the high word.</param>
            public void Add(int tag, uint value)
            {
                switch (tag)
                {
                    case 0: _items.Add(value); break;
                    case 1: _minimum = value; break;
                    case 2: _maximum = value; break;
                }
            }

            /// <summary>Checks individual usages and the optional range.</summary>
            /// <param name="value">Extended usage to match.</param>
            /// <returns>True if this usage applies to the current item.</returns>
            public bool Contains(uint value)
            {
                return _items.Contains(value) || (_minimum <= value && value <= _maximum);
            }

            /// <summary>Ends the local scope after each main item.</summary>
            public void Clear()
            {
                _items.Clear();
                _minimum = null;
                _maximum = null;
            }
        }

        /// <summary>Reads a bounded HID report descriptor, accepting both finger and flat layouts.</summary>
        /// <param name="descriptor">Buffer containing HID items.</param>
        /// <param name="length">Actual bytes received.</param>
        /// <param name="layout">Detected format, or Eraser on failure.</param>
        /// <param name="detail">Evidence for the match or reason for rejection.</param>
        /// <returns>True only for a recognized report format.</returns>
        public static bool TryParse(byte[]? descriptor, int length, out FlTouchLayout layout, out string detail)
        {
            layout = FlTouchLayout.Eraser;
            detail = "invalid-descriptor";
            if (descriptor == null || length <= 0 || length > descriptor.Length || length > FlTouchProtocol.MaxDescriptorLength)
            {
                return false;
            }

            var state = new Globals();
            var stack = new Stack<Globals>();
            var usages = new Usages();
            var slots = new List<int>(10);
            var depth = 0;
            var fingerDepth = 0;
            var bits = 0;
            var ids = 0;
            var hasSize = false;
            var pos = 0;
            while (pos < length)
            {
                var prefix = descriptor[pos++];
                if (prefix == 0xFE)
                {
                    if (pos + 2 > length || pos + 2 + descriptor[pos] > length)
                    {
                        detail = "truncated-long-item";
                        return false;
                    }
                    pos += 2 + descriptor[pos];
                    continue;
                }

                var size = prefix & 3;
                if (size == 3)
                {
                    size = 4;
                }
                if (pos + size > length)
                {
                    detail = "truncated-item";
                    return false;
                }
                uint value = 0;
                for (var i = 0; i < size; i++)
                {
                    value |= (uint)descriptor[pos++] << (8 * i);
                }
                var type = (prefix >> 2) & 3;
                var tag = prefix >> 4;
                if (type == 1)
                {
                    switch (tag)
                    {
                        case 0: state.Page = value << 16; break;
                        case 7: state.Size = value; break;
                        case 8: state.Id = value; break;
                        case 9: state.Count = value; break;
                        case 10: stack.Push(state); break;
                        case 11:
                            if (stack.Count == 0)
                            {
                                return false;
                            }
                            state = stack.Pop();
                            break;
                    }
                }
                else if (type == 2)
                {
                    usages.Add(tag, size == 4 ? value : state.Page | value);
                }
                else if (type == 0)
                {
                    if (tag == 10)
                    {
                        depth++;
                        if (fingerDepth == 0 && usages.Contains(Finger))
                        {
                            fingerDepth = depth;
                            bits = 0;
                        }
                    }
                    else if (tag == 8 && state.Id == 2)
                    {
                        // Bound untrusted size and count before converting or multiplying.
                        var fieldBits = (ulong)state.Size * state.Count;
                        if (fieldBits == 0 || fieldBits > PdxDecoder.ReportSize * 8)
                        {
                            return false;
                        }
                        if (fingerDepth != 0)
                        {
                            bits += (int)fieldBits;
                        }
                        if (usages.Contains(ContactId))
                        {
                            ids += (int)state.Count;
                        }
                        hasSize |= usages.Contains(Width) || usages.Contains(Height);
                    }
                    else if (tag == 12)
                    {
                        if (depth == 0)
                        {
                            return false;
                        }
                        if (depth == fingerDepth)
                        {
                            if (bits > 0)
                            {
                                slots.Add(bits);
                            }
                            fingerDepth = 0;
                        }
                        depth--;
                    }
                    usages.Clear();
                }
            }
            if (depth != 0 || stack.Count != 0)
            {
                detail = "incomplete-descriptor";
                return false;
            }

            // Firmware can include count and vendor fields in the first collection.
            // Match the remaining fingers before falling back to contact ID usages.
            if (slots.Count == 6 || slots.Count == 10)
            {
                var expected = slots.Count == 6 ? 80 : 48;
                var match = true;
                for (var i = 1; i < slots.Count; i++)
                {
                    if (slots[i] != expected)
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    layout = slots.Count == 6 ? FlTouchLayout.Eraser : FlTouchLayout.Compact;
                    detail = slots[0] == expected
                        ? $"fingers={slots.Count}x{expected}b"
                        : $"fingers-tail={slots.Count}x{expected}b";
                    return true;
                }
            }

            detail = $"contact-ids={ids},hasSize={hasSize}";
            if (ids == 10 && !hasSize)
            {
                layout = FlTouchLayout.Compact;
                return true;
            }
            return ids == 6 && hasSize;
        }
    }
}
