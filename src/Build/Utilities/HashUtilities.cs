// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.Build.Internal
{
    internal static class HashUtilities
    {
        internal static string ComputeSha256(string value)
        {
#if NET
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
            return Convert.ToHexStringLower(hash);
#else
            using var sha = SHA256.Create();
            var result = new StringBuilder();
            foreach (byte hashByte in sha.ComputeHash(Encoding.UTF8.GetBytes(value)))
            {
                result.Append(hashByte.ToString("x2"));
            }

            return result.ToString();
#endif
        }
    }
}
