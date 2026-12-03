// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Runtime.InteropServices;
using Windows.Win32.System.Ioctl;

namespace Microsoft.Build.Shared;

/// <summary>
/// Access to one volume's change journal. Tests replace it with prepared data.
/// </summary>
/// <remarks>
/// The journal's description (<c>USN_JOURNAL_DATA_V0</c>) has every field needed here on all supported Windows versions;
/// the records come in their own formats, see <see cref="JournalRecord"/>. The real implementation,
/// <see cref="JournalVolume"/>, also disables the volume's state on errors that won't go away.
/// </remarks>
internal interface IJournalReader
{
    /// <summary>
    /// Reads the journal's ID and the range of USNs it currently holds.
    /// </summary>
    bool Query(out USN_JOURNAL_DATA_V0 journal);

    /// <summary>
    /// Reads records starting at <paramref name="startUsn"/>. The data starts with the USN to continue from (8 bytes),
    /// followed by as many whole records as fit. It is only valid until the next call.
    /// </summary>
    bool Read(long startUsn, out ReadOnlyMemory<byte> data);
}

/// <summary>
/// Reads one volume's change journal forward and applies every record to the volume's <see cref="Folders"/>.
/// </summary>
/// <remarks>
/// A stamp may only be trusted if no record was missed. The journal holds a limited range of records and Windows drops the
/// oldest ones (it "trims" the journal) as new ones arrive; it can also be deleted and recreated. So before relying on the
/// tracked folders, every catch-up confirms that it is still the same journal and that it still holds every record from
/// <see cref="Cursor"/> on. If not, the state is <see cref="Disabled"/> for good, and <see cref="DirectoryJournal"/> replaces
/// it with a new one that starts at the journal's current end.
/// <para/>
/// Not thread-safe; <see cref="DirectoryJournal"/> serializes access.
/// </remarks>
internal sealed class JournalState
{
    /// <summary>
    /// The most journal data a single stamp read may process: about 200,000 records, which carry no names. This bounds how
    /// long one read holds up the others. When more has piled up, the read gives up (the folder is listed again instead) and
    /// the next read continues from where it stopped.
    /// </summary>
    internal const int MaximumCatchUpBytes = 16 * 1024 * 1024;

    /// <summary>
    /// How many rounds of reading one catch-up does at most. A round reads up to where the journal ended when the round
    /// started; records written meanwhile need another round. A few rounds absorb a burst of changes, while a volume that
    /// keeps changing is left for a later read instead of being chased.
    /// </summary>
    private const int MaximumCatchUpRounds = 3;

    /// <summary>
    /// Whether records were requested from USN 0 since the journal was last checked. Windows treats a read from 0 as "from the
    /// oldest record still kept", so records trimmed meanwhile are skipped without an error; see <see cref="IsContinuous"/>.
    /// It is a field because a catch-up can stop early, after the cursor moved past 0, and the next check must still know.
    /// </summary>
    private bool _readFromUsnZero;

    /// <param name="journal">The journal as it is now. Tracking starts at its end: only changes from now on matter.</param>
    internal JournalState(USN_JOURNAL_DATA_V0 journal)
    {
        JournalId = journal.UsnJournalID;
        Cursor = journal.NextUsn;
        Disabled = !HasConsistentRange(journal);
    }

    /// <summary>
    /// Identifies the journal. A journal that is deleted and recreated gets a new ID.
    /// </summary>
    internal ulong JournalId { get; }

    /// <summary>
    /// The USN of the next record to read: every record before it has been applied.
    /// </summary>
    internal long Cursor { get; private set; }

    /// <summary>
    /// Whether a record may have been missed, so the volume's tracked folders can no longer be trusted.
    /// </summary>
    internal bool Disabled { get; private set; }

    /// <summary>
    /// The folders tracked on this volume.
    /// </summary>
    internal TrackedFolders Folders { get; } = new();

    /// <summary>
    /// Whether the journal's own description of its range makes sense: no negative USNs, and its end at or after its start.
    /// </summary>
    internal static bool HasConsistentRange(USN_JOURNAL_DATA_V0 journal)
        => journal.FirstUsn >= 0 && journal.LowestValidUsn >= 0
            && journal.NextUsn >= journal.FirstUsn && journal.NextUsn >= journal.LowestValidUsn;

    /// <summary>
    /// Whether reading on from <see cref="Cursor"/> can't miss a record: it is the same journal, and nothing from the cursor
    /// on has been trimmed.
    /// </summary>
    internal bool IsContinuous(USN_JOURNAL_DATA_V0 journal)
    {
        if (Disabled || !HasConsistentRange(journal) || journal.UsnJournalID != JournalId)
        {
            return false;
        }

        // FirstUsn is the oldest record that can still be read; trimming moves it forward. LowestValidUsn is the oldest USN
        // that belongs to this journal at all. The cursor must not be behind either, nor past the end.
        if (Cursor < journal.FirstUsn || Cursor < journal.LowestValidUsn || Cursor > journal.NextUsn)
        {
            return false;
        }

        // After a read from USN 0, the journal must still start at 0, or records may have been trimmed during that read.
        return !_readFromUsnZero || (journal.FirstUsn == 0 && journal.LowestValidUsn == 0);
    }

    /// <summary>
    /// Applies every record written since <see cref="Cursor"/>, so the tracked folders reflect all changes up to now.
    /// </summary>
    /// <param name="reader">The volume's journal.</param>
    /// <param name="remainingBytes">How much more journal data the current stamp read may process, shared by all catch-ups of
    /// that read; reduced by what this call reads.</param>
    /// <returns><see langword="false"/> when the journal couldn't be read up to its end. The state stays usable for a later
    /// try unless a record may have been missed, in which case it is <see cref="Disabled"/>.</returns>
    internal bool CatchUp(IJournalReader reader, ref int remainingBytes)
    {
        if (Disabled || !reader.Query(out USN_JOURNAL_DATA_V0 journal) || !DisableUnlessContinuous(journal))
        {
            return false;
        }

        for (int round = 0; Cursor != journal.NextUsn; round++)
        {
            if (round == MaximumCatchUpRounds
                || !ReadUpTo(journal.NextUsn, reader, ref remainingBytes)
                || !reader.Query(out journal)
                || !DisableUnlessContinuous(journal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Applies the records in one buffer returned by <see cref="IJournalReader.Read"/> and moves <see cref="Cursor"/> past them.
    /// </summary>
    /// <returns><see langword="false"/> when the buffer is malformed. Records before the bad one may already have been
    /// applied, so the state is disabled. A buffer with no records, which only repeats the cursor, counts as malformed, so
    /// callers skip it.</returns>
    internal bool ApplyBuffer(ReadOnlySpan<byte> data)
    {
        if (!TryApplyBuffer(data))
        {
            Disable();
            return false;
        }

        return true;
    }

    private bool TryApplyBuffer(ReadOnlySpan<byte> data)
    {
        if (Disabled || data.Length < sizeof(long))
        {
            return false;
        }

        // Windows puts the USN to continue from before the records. It must move forward.
        long nextUsn = MemoryMarshal.Read<long>(data);
        if (nextUsn <= Cursor)
        {
            return false;
        }

        _readFromUsnZero |= Cursor == 0;

        // Records come in increasing USN order, from the cursor up to (but not including) the USN to continue from.
        long minimumUsn = Cursor;
        ReadOnlySpan<byte> records = data.Slice(sizeof(long));
        while (!records.IsEmpty)
        {
            if (!JournalRecord.TryParse(records, out JournalRecord record) || record.Usn < minimumUsn || record.Usn >= nextUsn)
            {
                return false;
            }

            Folders.Apply(record);
            minimumUsn = record.Usn + 1;
            records = records.Slice(record.Length);
        }

        Cursor = nextUsn;
        return true;
    }

    /// <summary>
    /// Stops trusting the journal of this volume and forgets every tracked folder, so no stamp from it is issued again.
    /// </summary>
    internal void Disable()
    {
        Disabled = true;
        Folders.Clear();
    }

    private bool DisableUnlessContinuous(USN_JOURNAL_DATA_V0 journal)
    {
        if (!IsContinuous(journal))
        {
            Disable();
            return false;
        }

        _readFromUsnZero = false;
        return true;
    }

    private bool ReadUpTo(long endUsn, IJournalReader reader, ref int remainingBytes)
    {
        while (Cursor < endUsn)
        {
            if (remainingBytes <= 0 || !reader.Read(Cursor, out ReadOnlyMemory<byte> data))
            {
                return false;
            }

            // The budget limits the work done while other reads wait, which includes applying records. Data over the budget
            // isn't applied; a later read reads it again.
            remainingBytes -= data.Length;
            if (remainingBytes < 0)
            {
                return false;
            }

            // Data that holds only the USN to continue from, unchanged, means no record past the cursor is readable yet
            // (for example while a change is still being written). That isn't corrupt, so try again on a later read.
            if (data.Length == sizeof(long) && MemoryMarshal.Read<long>(data.Span) == Cursor)
            {
                return false;
            }

            if (!ApplyBuffer(data.Span))
            {
                return false;
            }
        }

        return true;
    }
}
#endif
