// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using Shouldly;
using Xunit;
using NativeMethods = Microsoft.Build.Framework.NativeMethods;

namespace Microsoft.Build.UnitTests;

/// <summary>
/// Finds a folder on a given filesystem for the directory cache's native tests.
/// </summary>
internal static class NativeFileSystemFixture
{
    /// <summary>
    /// The filesystems of the CI agents' temporary folders. Tests on these fall back to the temporary folder; tests on any
    /// other filesystem run only where a variable names a folder on it.
    /// </summary>
    private static readonly string[] s_temporaryFolderFileSystems = ["NTFS", "ext4", "apfs"];

    /// <summary>
    /// Gets a folder on <paramref name="fileSystem"/> to create test folders in, or skips the test: the folder that
    /// <c>MSBUILD_DIRECTORY_CACHE_TEST_&lt;FS&gt;_ROOT</c> names, or else, for NTFS, ext4 and APFS, the temporary folder when
    /// it is on that filesystem.
    /// </summary>
    /// <param name="fileSystem">The filesystem's name as <see cref="GetFileSystem"/> reports it, such as <c>NTFS</c> or <c>ext4</c>.</param>
    internal static string GetRoot(string fileSystem)
    {
        string variable = $"MSBUILD_DIRECTORY_CACHE_TEST_{fileSystem.ToUpperInvariant()}_ROOT";
        string? configured = Environment.GetEnvironmentVariable(variable);
        if (!string.IsNullOrEmpty(configured))
        {
            string root = Path.GetFullPath(configured!);
            GetFileSystem(root).ShouldBe(fileSystem, $"{variable} must name a folder on {fileSystem}.");
            return root;
        }

        if (Array.IndexOf(s_temporaryFolderFileSystems, fileSystem) < 0)
        {
            Assert.Skip($"Set {variable} to a folder on {fileSystem}.");
        }

        // The change journal doesn't stamp folders spelled with short 8.3 names, which the temporary folder's path may use.
        string temporary = NativeMethods.IsWindows ? NativeMethods.GetLongFilePath(Path.GetTempPath()) : Path.GetTempPath();
        string actual = GetFileSystem(temporary);
        if (actual != fileSystem)
        {
            Assert.Skip($"The temporary folder {temporary} is on {actual}, not {fileSystem}. Set {variable} to a folder on {fileSystem}.");
        }

        return temporary;
    }

    /// <summary>
    /// Gets the name of the filesystem <paramref name="path"/> is on: <c>NTFS</c> or <c>ReFS</c> on Windows, <c>apfs</c> or
    /// <c>hfs</c> on macOS, and the mount's type on Linux, where <c>statfs</c> can't tell ext2, ext3 and ext4 apart because
    /// they share a superblock magic number.
    /// </summary>
    internal static string GetFileSystem(string path)
    {
        if (!NativeMethods.IsLinux)
        {
            return new DriveInfo(NativeMethods.IsWindows ? Path.GetPathRoot(path)! : path).DriveFormat;
        }

        // The longest mount point that contains the path.
        string result = "";
        int longest = -1;
        foreach (string line in File.ReadLines("/proc/self/mountinfo"))
        {
            string[] fields = line.Split(' ');
            string mount = fields[4].Replace("\\040", " ").Replace("\\011", "\t").Replace("\\134", "\\");
            if (mount.Length <= longest || !(path == mount || mount == "/" || path.StartsWith(mount + "/", StringComparison.Ordinal)))
            {
                continue;
            }

            int separator = Array.IndexOf(fields, "-");
            if (separator < 0 || separator + 1 >= fields.Length)
            {
                continue;
            }

            longest = mount.Length;
            result = fields[separator + 1];
        }

        return result;
    }
}
