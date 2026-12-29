// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.Framework.UnitTests
{
    public class FileClassifierTests
    {
        private sealed class FileClassifierUnderTest : FileClassifier
        {
            public void RegisterImmutableDirectory(string directory)
                => base.RegisterImmutableDirectory(directory, false);
        }

        [Fact]
        public void Shared_ReturnsInstance()
        {
            FileClassifier.Shared.ShouldNotBeNull();
        }

        [Fact]
        public void ToolsetRegistrationDoesNotFreezeSiblingProjectFiles()
        {
            FileClassifier classifier = new();
            string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string sdk = Path.Combine(root, "toolset", "current");
            string packs = Path.Combine(root, "targeting");
            classifier.RegisterKnownImmutableLocations(property => property switch
            {
                "NetCoreRoot" => root,
                "NetCoreSdkRoot" => sdk,
                "NetCoreTargetingPackRoot" => packs,
                _ => null
            });

            classifier.IsNonModifiable(Path.Combine(sdk, "Sdk.targets")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(packs, "ref.dll")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(root, "app", "Program.cs")).ShouldBeFalse();
            classifier.IsNonModifiable(Path.Combine(root, "app", "obj", "output.dll")).ShouldBeFalse();
        }

        [Fact]
        public void ToolsetRegistrationRequiresStrictDescendants()
        {
            FileClassifier classifier = new();
            string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            string sibling = root + "-other";
            classifier.RegisterKnownImmutableLocations(property => property switch
            {
                "NetCoreRoot" or "NetCoreSdkRoot" => root + Path.DirectorySeparatorChar,
                "NetCoreTargetingPackRoot" => sibling,
                _ => null
            });

            classifier.IsNonModifiable(Path.Combine(root, "app.csproj")).ShouldBeFalse();
            classifier.IsNonModifiable(Path.Combine(sibling, "app.csproj")).ShouldBeFalse();
        }

        [Fact]
        public void IsNonModifiable_EvaluatesModifiability()
        {
            FileClassifierUnderTest classifier = new();

            var volume = NativeMethodsShared.IsWindows ? @"X:\" : "/home/usr";
            classifier.RegisterImmutableDirectory($"{Path.Combine(volume, "Test1")}");
            classifier.RegisterImmutableDirectory($"{Path.Combine(volume, "Test2")}");

            classifier.IsNonModifiable(Path.Combine(volume, "Test1", "File.ext")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(volume, "Test2", "File.ext")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(volume, "Test3", "File.ext")).ShouldBeFalse();
        }

        [Fact]
        public void IsNonModifiable_DuplicateNugetRegistry_EvaluatesModifiability()
        {
            FileClassifierUnderTest classifier = new();

            var volume = NativeMethodsShared.IsWindows ? @"X:\" : "/home/usr";

            for (int i = 0; i < 3; ++i)
            {
                classifier.RegisterImmutableDirectory($"{Path.Combine(volume, "Test1")}");
                classifier.RegisterImmutableDirectory($"{Path.Combine(volume, "Test2")}");
            }

            classifier.IsNonModifiable(Path.Combine(volume, "Test1", "File.ext")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(volume, "Test2", "File.ext")).ShouldBeTrue();
            classifier.IsNonModifiable(Path.Combine(volume, "Test3", "File.ext")).ShouldBeFalse();
        }

        [Fact]
        public void IsNonModifiable_RespectsOSCaseSensitivity()
        {
            FileClassifierUnderTest classifier = new();

            var volume = NativeMethodsShared.IsWindows ? @"X:\" : "/home/usr";
            classifier.RegisterImmutableDirectory($"{Path.Combine(volume, "Test1")}");

            if (NativeMethodsShared.IsLinux)
            {
                classifier.IsNonModifiable(Path.Combine(volume, "Test1", "File.ext")).ShouldBeTrue();
                classifier.IsNonModifiable(Path.Combine(volume, "test1", "File.ext")).ShouldBeFalse();
            }
            else
            {
                classifier.IsNonModifiable(Path.Combine(volume, "Test1", "File.ext")).ShouldBeTrue();
                classifier.IsNonModifiable(Path.Combine(volume, "test1", "File.ext")).ShouldBeTrue();
            }
        }

        [Fact]
        public void IsNonModifiable_DoesntThrowWhenPackageFoldersAreNotRegistered()
        {
            FileClassifierUnderTest classifier = new();

            classifier.IsNonModifiable("X:\\Test3\\File.ext").ShouldBeFalse();
        }
    }
}
