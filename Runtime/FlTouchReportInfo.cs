#nullable enable
namespace PdxTouch
{
    /// <summary>Outcome of one FLTouch transfer. The host decides which outcomes to log.</summary>
    public enum FlTouchReportStatus
    {
        /// <summary>No FLTouch transfer, an empty transfer or an unrelated report ID.</summary>
        Ignored,
        /// <summary>All declared slots were present. A continuation may still be required.</summary>
        Accepted,
        /// <summary>The report ID was present but the count byte was missing.</summary>
        TruncatedHeader,
        /// <summary>At least one required contact was incomplete.</summary>
        TruncatedSlots,
        /// <summary>A continuation arrived without a pending frame.</summary>
        Orphan,
        /// <summary>The transfer exceeded the packet capacity.</summary>
        Oversized
    }

    /// <summary>Diagnostic counts from the latest transfer. No reference to the read buffer is retained.</summary>
    public readonly struct FlTouchReportInfo
    {
        /// <summary>Gets the disposition of this transfer.</summary>
        public FlTouchReportStatus Status { get; }
        /// <summary>Gets the minimum length needed for the declared contacts.</summary>
        public int RequiredLength { get; }
        /// <summary>Gets the number of pending contacts discarded on truncation or resynchronization.</summary>
        public int DroppedContacts { get; }
        /// <summary>Gets the number of slots decoded in this transfer.</summary>
        public int Slots { get; }
        /// <summary>Gets the number of contacts still required to commit the frame.</summary>
        public int Remaining { get; }

        /// <summary>Captures an immutable report outcome.</summary>
        /// <param name="status">Reason for acceptance or rejection.</param>
        /// <param name="requiredLength">Minimum valid byte count.</param>
        /// <param name="droppedContacts">Discarded incomplete contacts.</param>
        /// <param name="slots">Slots accepted in this packet.</param>
        /// <param name="remaining">Contacts needed from later packets.</param>
        internal FlTouchReportInfo(FlTouchReportStatus status, int requiredLength, int droppedContacts,
            int slots = 0, int remaining = 0)
        {
            Status = status;
            RequiredLength = requiredLength;
            DroppedContacts = droppedContacts;
            Slots = slots;
            Remaining = remaining;
        }
    }
}
