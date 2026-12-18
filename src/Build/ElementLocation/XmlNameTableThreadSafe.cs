// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Xml;
using Microsoft.NET.StringTools;

#nullable disable

namespace Microsoft.Build.Construction
{
    /// <summary>
    /// Thread-safe <see cref="XmlNameTable"/> with a lock-free read path for concurrent XML parsing.
    /// </summary>
    /// <remarks>
    /// Readers traverse immutable <see cref="Entry"/> chains via volatile bucket loads without acquiring a lock.
    /// Writers serialize inserts and table growth under <see cref="_writeLock"/>, copying entries into new
    /// immutable chains on resize so concurrent readers always observe a consistent snapshot and atomized
    /// references remain strictly unique (<see cref="object.ReferenceEquals"/>).
    /// </remarks>
    internal sealed class XmlNameTableThreadSafe : XmlNameTable
    {
        // Covers typical MSBuild XML element/attribute vocabularies with short chains and avoids early resizes.
        private const int InitialBucketCount = 512;

#if !NET
        private static readonly int s_hashSeed = Environment.TickCount;
#endif

        private readonly LockType _writeLock = new();
        private volatile Entry[] _buckets = new Entry[InitialBucketCount];
        private int _count;

        /// <summary>
        /// Add a string to the table.
        /// </summary>
        public override string Add(string key)
        {
            ArgumentNullException.ThrowIfNull(key);

            if (key.Length == 0)
            {
                return string.Empty;
            }

            ReadOnlySpan<char> span = key.AsSpan();
            int hashCode = ComputeHashCode(span);
            string existing = FindEntry(key, span, hashCode);
            if (existing is not null)
            {
                return existing;
            }

            return AddSlow(key, span, hashCode);
        }

        /// <summary>
        /// Add a string to the table, passed in as
        /// an extent in a char array.
        /// </summary>
        public override string Add(char[] key, int start, int len)
        {
            if (len == 0)
            {
                return string.Empty;
            }

            if (len < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(len));
            }

            ArgumentNullException.ThrowIfNull(key);

            if ((uint)start >= (uint)key.Length || (uint)len > (uint)(key.Length - start))
            {
                throw new IndexOutOfRangeException();
            }

            ReadOnlySpan<char> span = key.AsSpan(start, len);
            int hashCode = ComputeHashCode(span);
            string existing = FindEntry(null, span, hashCode);
            if (existing is not null)
            {
                return existing;
            }

            return AddSlow(null, span, hashCode);
        }

        /// <summary>
        /// Get a string from the table.
        /// </summary>
        public override string Get(string value)
        {
            ArgumentNullException.ThrowIfNull(value);

            if (value.Length == 0)
            {
                return string.Empty;
            }

            ReadOnlySpan<char> span = value.AsSpan();
            int hashCode = ComputeHashCode(span);
            return FindEntry(value, span, hashCode);
        }

        /// <summary>
        /// Get a string from the table, passed in as
        /// an extent in a char array.
        /// </summary>
        public override string Get(char[] key, int start, int len)
        {
            if (len == 0)
            {
                return string.Empty;
            }

            if (len < 0)
            {
                return null;
            }

            ArgumentNullException.ThrowIfNull(key);

            if ((uint)start >= (uint)key.Length || (uint)len > (uint)(key.Length - start))
            {
                throw new IndexOutOfRangeException();
            }

            ReadOnlySpan<char> span = key.AsSpan(start, len);
            int hashCode = ComputeHashCode(span);
            return FindEntry(null, span, hashCode);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string FindEntry(string keyString, ReadOnlySpan<char> keySpan, int hashCode)
        {
            Entry[] buckets = _buckets;
            int index = hashCode & (buckets.Length - 1);
            for (Entry e = Volatile.Read(ref buckets[index]); e is not null; e = e.Next)
            {
                if (e.HashCode == hashCode && (ReferenceEquals(e.Str, keyString) || keySpan.SequenceEqual(e.Str.AsSpan())))
                {
                    return e.Str;
                }
            }

            return null;
        }

        private string AddSlow(string keyString, ReadOnlySpan<char> keySpan, int hashCode)
        {
            lock (_writeLock)
            {
                Entry[] buckets = _buckets;
                int index = hashCode & (buckets.Length - 1);
                for (Entry e = buckets[index]; e is not null; e = e.Next)
                {
                    if (e.HashCode == hashCode && (ReferenceEquals(e.Str, keyString) || keySpan.SequenceEqual(e.Str.AsSpan())))
                    {
                        return e.Str;
                    }
                }

                // Intern via StringTools on first-time miss to share instances with the rest of MSBuild,
                // while retaining a strong reference in Entry to uphold XmlNameTable's ReferenceEquals contract.
                string atomized = keyString is not null ? Strings.WeakIntern(keyString) : Strings.WeakIntern(keySpan);
                Entry newEntry = new Entry(atomized, hashCode, buckets[index]);
                Volatile.Write(ref buckets[index], newEntry);

                if (++_count >= buckets.Length)
                {
                    Grow(buckets);
                }

                return atomized;
            }
        }

        private void Grow(Entry[] oldBuckets)
        {
            int newLength = oldBuckets.Length * 2;
            if (newLength <= 0)
            {
                return;
            }

            int newMask = newLength - 1;
            Entry[] newBuckets = new Entry[newLength];

            for (int i = 0; i < oldBuckets.Length; i++)
            {
                for (Entry e = oldBuckets[i]; e is not null; e = e.Next)
                {
                    int newIndex = e.HashCode & newMask;
                    newBuckets[newIndex] = new Entry(e.Str, e.HashCode, newBuckets[newIndex]);
                }
            }

            _buckets = newBuckets;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ComputeHashCode(ReadOnlySpan<char> span)
        {
#if NET
            return string.GetHashCode(span);
#else
            int hashCode = s_hashSeed + span.Length;
            for (int i = 0; i < span.Length; i++)
            {
                hashCode += (hashCode << 7) ^ span[i];
            }

            hashCode -= hashCode >> 17;
            hashCode -= hashCode >> 11;
            hashCode -= hashCode >> 5;
            return hashCode;
#endif
        }

        private sealed class Entry
        {
            internal readonly string Str;
            internal readonly int HashCode;
            internal readonly Entry Next;

            internal Entry(string str, int hashCode, Entry next)
            {
                Str = str;
                HashCode = hashCode;
                Next = next;
            }
        }
    }
}
