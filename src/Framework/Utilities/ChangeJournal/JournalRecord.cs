// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using System;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Ioctl;

namespace Microsoft.Build.Shared;

/// <summary>
/// The ID that NTFS or ReFS gives a file or folder. It stays the same when the item is renamed or moved within its volume.
/// </summary>
/// <param name="Low">The ID on NTFS, or the first half of the 128-bit ID on ReFS.</param>
/// <param name="High">The second half of the 128-bit ID on ReFS; 0 on NTFS.</param>
internal readonly record struct FileId(ulong Low, ulong High = 0);

/// <summary>
/// One entry of a volume's change journal: what happened (<see cref="Reason"/>) to which item (<see cref="Id"/>) in which
/// folder (<see cref="ParentId"/>). Records identify items by file ID only; they carry no path, and the unprivileged read
/// this cache uses also leaves out the item's name.
/// </summary>
/// <remarks>
/// Windows uses the same format to describe a single item's current state (<c>FSCTL_READ_FILE_USN_DATA</c>); then
/// <see cref="Usn"/> is the position of the item's latest change and <see cref="Reason"/> is 0.
/// </remarks>
/// <param name="Length">The record's size in bytes. The next record starts right after it.</param>
/// <param name="Id">The item that changed.</param>
/// <param name="ParentId">The folder the item is in (for a rename, the folder of the name this record describes).</param>
/// <param name="Usn">The record's position in the journal ("update sequence number"). Later changes have larger numbers.</param>
/// <param name="Reason">What happened, as <c>USN_REASON_*</c> flags.</param>
/// <param name="Attributes">The item's file attributes, for example whether it is a folder or a link.</param>
internal readonly record struct JournalRecord(int Length, FileId Id, FileId ParentId, long Usn, uint Reason, uint Attributes)
{
    /// <summary>
    /// The record format <c>USN_RECORD_V2</c>, used by NTFS. It is the oldest format this code decodes.
    /// </summary>
    internal const ushort FormatV2 = 2;

    /// <summary>
    /// The record format <c>USN_RECORD_V3</c>, used by ReFS for its 128-bit file IDs. It is the newest format this code decodes.
    /// </summary>
    internal const ushort FormatV3 = 3;

    /// <summary>
    /// Changes that add, remove or rename an entry of the folder <see cref="ParentId"/>, so that folder's listing may differ.
    /// A rename produces one record for the old name and one for the new name, so both folders are covered. Adding or
    /// removing a hard link adds or removes a name in a folder without creating or deleting a file.
    /// </summary>
    internal const uint EntryListChanges = PInvoke.USN_REASON_FILE_CREATE | PInvoke.USN_REASON_FILE_DELETE
        | PInvoke.USN_REASON_RENAME_OLD_NAME | PInvoke.USN_REASON_RENAME_NEW_NAME | PInvoke.USN_REASON_HARD_LINK_CHANGE;

    /// <summary>
    /// Changes after which a tracked folder <see cref="Id"/> can no longer be trusted at its path: it was deleted; it was
    /// renamed or moved away (reported as the old name, as soon as it leaves the path); it was turned into a junction or
    /// symbolic link; or its permissions changed, which can change whether it can be listed at all.
    /// </summary>
    internal const uint FolderInvalidatingChanges = PInvoke.USN_REASON_FILE_DELETE | PInvoke.USN_REASON_RENAME_OLD_NAME
        | PInvoke.USN_REASON_REPARSE_POINT_CHANGE | PInvoke.USN_REASON_SECURITY_CHANGE;

    /// <summary>
    /// Whether this change may alter the listing of the folder <see cref="ParentId"/>.
    /// </summary>
    internal bool ChangesEntryList => (Reason & EntryListChanges) != 0;

    /// <summary>
    /// Whether this change means a tracked folder <see cref="Id"/> can no longer be trusted at its path.
    /// </summary>
    internal bool InvalidatesFolder => (Reason & FolderInvalidatingChanges) != 0;

    /// <summary>
    /// Whether the item is a folder and not a reparse point, such as a junction, symbolic link, mount point or cloud
    /// placeholder, whose path can lead somewhere else.
    /// </summary>
    internal bool IsPlainFolder
        => (Attributes & (uint)(FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY | FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT))
            == (uint)FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY;

    /// <summary>
    /// Decodes the record at the start of <paramref name="data"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the bytes aren't a well-formed record of a supported format.</returns>
    internal static unsafe bool TryParse(ReadOnlySpan<byte> data, out JournalRecord record)
    {
        record = default;
        if (data.Length < sizeof(USN_RECORD_COMMON_HEADER))
        {
            return false;
        }

        fixed (byte* start = data)
        {
            var header = (USN_RECORD_COMMON_HEADER*)start;
            uint length = header->RecordLength;

            // Windows aligns every record to 8 bytes, and a record must not run past the data. Each format below also
            // requires the whole struct, so a length of 0 can't make a caller loop forever.
            if (length > data.Length || length % 8 != 0)
            {
                return false;
            }

            // A valid record never has a negative USN. A record without a name still fills the whole struct: records are 8-byte
            // aligned, so its length rounds up to the struct's size.
            switch (header->MajorVersion)
            {
                case FormatV2 when length >= sizeof(USN_RECORD_V2):
                {
                    var v2 = (USN_RECORD_V2*)start;
                    if (v2->Usn < 0 || !IsNameInsideRecord(v2->FileNameOffset, v2->FileNameLength, (byte*)&v2->FileName - start, length))
                    {
                        return false;
                    }

                    record = new JournalRecord((int)length, new FileId(v2->FileReferenceNumber), new FileId(v2->ParentFileReferenceNumber),
                        v2->Usn, v2->Reason, v2->FileAttributes);
                    return true;
                }

                case FormatV3 when length >= sizeof(USN_RECORD_V3):
                {
                    var v3 = (USN_RECORD_V3*)start;
                    if (v3->Usn < 0 || !IsNameInsideRecord(v3->FileNameOffset, v3->FileNameLength, (byte*)&v3->FileName - start, length))
                    {
                        return false;
                    }

                    record = new JournalRecord((int)length, ToFileId(&v3->FileReferenceNumber), ToFileId(&v3->ParentFileReferenceNumber),
                        v3->Usn, v3->Reason, v3->FileAttributes);
                    return true;
                }

                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// The name isn't used, but Windows always describes where it is (also when it leaves the name out, with a length of 0).
    /// A name that starts before the name field, isn't made of whole UTF-16 characters, or runs past the record means the
    /// record is corrupt. The name field is compared by its offset rather than by the struct's size, because the struct
    /// ends with a one-character placeholder for the name plus padding.
    /// </summary>
    private static bool IsNameInsideRecord(ushort offset, ushort length, long nameFieldOffset, uint recordLength)
        => offset >= nameFieldOffset && offset % sizeof(char) == 0 && length % sizeof(char) == 0 && (uint)offset + length <= recordLength;

    /// <summary>
    /// Splits a 128-bit ReFS ID into its two 64-bit halves.
    /// </summary>
    private static unsafe FileId ToFileId(FILE_ID_128* id)
    {
        ReadOnlySpan<byte> bytes = new(id, sizeof(FILE_ID_128));
        return new FileId(MemoryMarshal.Read<ulong>(bytes), MemoryMarshal.Read<ulong>(bytes.Slice(sizeof(ulong))));
    }
}
#endif
