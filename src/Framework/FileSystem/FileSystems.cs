// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP
using Microsoft.Build.Framework;
#endif

namespace Microsoft.Build.Shared.FileSystem
{
    /// <summary>
    /// Factory for <see cref="IFileSystem"/>
    /// </summary>
    internal static class FileSystems
    {
        public static IFileSystem Default = GetFileSystem();

        /// <summary>
        /// Whether directory stamps can vouch for <paramref name="fileSystem"/>'s answers: it reads the real disk, possibly
        /// through caching wrappers. Any other file system, such as a host's virtual one, may answer differently from the disk.
        /// </summary>
        internal static bool SupportsDirectoryCache(IFileSystem fileSystem)
        {
            while (fileSystem is CachingFileSystemWrapper wrapper)
            {
                fileSystem = wrapper.UnderlyingFileSystem;
            }

#if FEATURE_WINDOWSINTEROP
            if (NativeMethods.IsWindows && fileSystem is MSBuildOnWindowsFileSystem)
            {
                return true;
            }
#endif
            // Exactly the managed file system: a subclass may change what it answers.
            return fileSystem.GetType() == typeof(ManagedFileSystem);
        }

        private static IFileSystem GetFileSystem()
        {
#if FEATURE_WINDOWSINTEROP
            if (NativeMethods.IsWindows)
            {
                return MSBuildOnWindowsFileSystem.Singleton();
            }
            else
#endif
            {
                return ManagedFileSystem.Singleton();
            }
        }
    }
}
