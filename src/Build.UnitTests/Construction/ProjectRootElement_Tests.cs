// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.


using System;
using System.IO;
using System.Text;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.Construction
{
    /// <summary>
    /// Tests for the ElementLocation class
    /// </summary>
    public class ProjectRootElement_Tests
    {
        [Theory]
        [InlineData("", true)]
        [InlineData("", false)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>", true)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>", false)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
", true)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
", false)]
        public void IsEmptyXmlFileReturnsTrue(string contents, bool useByteOrderMark)
        {
            string path = useByteOrderMark ?
                ObjectModelHelpers.CreateFileInTempProjectDirectory(Guid.NewGuid().ToString("N"), contents, Encoding.UTF8) :
                ObjectModelHelpers.CreateFileInTempProjectDirectory(Guid.NewGuid().ToString("N"), contents);

            Assert.True(ProjectRootElement.IsEmptyXmlFile(path));
        }

        [Theory]
        [InlineData("<Foo/>", true)]
        [InlineData("Foo/>", false)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
<Foo/>", true)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
<Foo/>", false)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
bar", true)]
        [InlineData(@"<?xml version=""1.0"" encoding=""utf-8""?>
bar", false)]
        public void IsEmptyXmlFileReturnsFalse(string contents, bool useByteOrderMark)
        {
            string path = useByteOrderMark ?
                ObjectModelHelpers.CreateFileInTempProjectDirectory(Guid.NewGuid().ToString("N"), contents, Encoding.UTF8) :
                ObjectModelHelpers.CreateFileInTempProjectDirectory(Guid.NewGuid().ToString("N"), contents);

            Assert.False(ProjectRootElement.IsEmptyXmlFile(path));
        }

        [Fact]
        public void ProjectLoadedPreservingCommentsAndWhiteSpaceIsNotReadOnly()
        {
            var projectContents =
                @"<Project ToolsVersion='msbuilddefaulttoolsversion' DefaultTargets='Build' xmlns='msbuildnamespace'>
                  <!--Initial Comment-->

                  <!--Ending Comment-->
                </Project>
                ";

            using (var env = TestEnvironment.Create())
            {
                // reset all hooks
                XmlDocumentWithLocation.ClearReadOnlyFlags_UnitTestsOnly();
                env.SetEnvironmentVariable("MSBUILDLOADALLFILESASREADONLY", null); // clear
                env.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", null); // clear
                env.SetEnvironmentVariable("MSBUILDLOADALLFILESASWRITEABLE", null); // clear
                var testFiles = env.CreateTestProjectWithFiles(projectContents, Array.Empty<string>());
                ProjectRootElement xml = ProjectRootElement.Open(testFiles.ProjectFile);

                Assert.False(xml.XmlDocument.IsReadOnly);
                var children = xml.XmlDocument.ChildNodes;
                Assert.Single(children);
                Assert.Equal("Project", children[0].Name);
                Assert.Equal(2, children[0].ChildNodes.Count);
                Assert.Equal("Initial Comment", children[0].ChildNodes[0].Value);
                Assert.Equal("Ending Comment", children[0].ChildNodes[1].Value);
            }
        }

        [Fact]
        public void ProjectLoadedStrippingCommentsAndWhiteSpaceIsReadOnly()
        {
            var projectContents =
                @"<Project ToolsVersion='msbuilddefaulttoolsversion' DefaultTargets='Build' xmlns='msbuildnamespace'>
                  <!--Initial Comment-->

                  <!--Ending Comment-->
                </Project>
                ";

            using (var env = TestEnvironment.Create())
            {
                // set the hook for the desired read-only mode and reset the hook for the other modes
                XmlDocumentWithLocation.ClearReadOnlyFlags_UnitTestsOnly();
                env.SetEnvironmentVariable("MSBUILDLOADALLFILESASREADONLY", "1");
                env.SetEnvironmentVariable("MSBuildLoadMicrosoftTargetsReadOnly", null); // clear
                env.SetEnvironmentVariable("MSBUILDLOADALLFILESASWRITEABLE", null); // clear

                var testFiles = env.CreateTestProjectWithFiles(projectContents, Array.Empty<string>());
                ProjectRootElement xml = ProjectRootElement.Open(testFiles.ProjectFile);

                Assert.True(xml.XmlDocument.IsReadOnly);
                var children = xml.XmlDocument.ChildNodes;
                Assert.Single(children);
                Assert.Equal("Project", children[0].Name);
                Assert.Equal(2, children[0].ChildNodes.Count);
                Assert.Equal(string.Empty, children[0].ChildNodes[0].Value);
                Assert.Equal(string.Empty, children[0].ChildNodes[1].Value);

                // We cleared at the beginning, but then we set MSBUILDLOADALLFILESASREADONLY to 1.
                // This means that opening the project will cache s_readOnlyFlags as ReadOnlyLoadFlags.LoadAllReadOnly
                // Keeping the cached ReadOnlyLoadFlags.LoadAllReadOnly can impact subsequent tests that are running in the same process.
                // So ensure to re-clear.
                XmlDocumentWithLocation.ClearReadOnlyFlags_UnitTestsOnly();
            }
        }

        [Fact]
        public void CreateEphemeralCannotBeDirtied()
        {
            var projectRootElement = ProjectRootElement.CreateEphemeral(ProjectCollection.GlobalProjectCollection.ProjectRootElementCache);
            var versionBeforeMarkDirty = projectRootElement.Version;

            projectRootElement.MarkDirty("test", "test");

            Assert.Equal(projectRootElement.Version, versionBeforeMarkDirty);
        }

        [Fact]
        public void LastWriteTimeWhenReadMatchesFileInfo()
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFile projectFile = env.CreateFile("timestamp.proj", "<Project />");
            using var pc = new ProjectCollection();

            ProjectRootElement root = ProjectRootElement.Open(projectFile.Path, pc);

            root.LastWriteTimeWhenRead.ShouldBe(new FileInfo(projectFile.Path).LastWriteTime);
        }

#if NET
        [RequiresSymbolicLinksFact]
        public void SymlinkedProjectIsCachedAndInvalidatesWhenRetargetedWithSameTargetTimestamp()
        {
            using TestEnvironment env = TestEnvironment.Create();
            TransientTestFolder folder = env.CreateFolder(createFolder: true);
            DateTime sharedTargetTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            TransientTestFile targetA = folder.CreateFile("a.proj", "<Project><PropertyGroup><P>A</P></PropertyGroup></Project>");
            TransientTestFile targetB = folder.CreateFile("b.proj", "<Project><PropertyGroup><P>B</P></PropertyGroup></Project>");
            File.SetLastWriteTimeUtc(targetA.Path, sharedTargetTime);
            File.SetLastWriteTimeUtc(targetB.Path, sharedTargetTime);

            string linkPath = Path.Combine(folder.Path, "link.proj");
            File.CreateSymbolicLink(linkPath, targetA.Path);

            var cache = new ProjectRootElementCache(autoReloadFromDisk: true);
            ProjectRootElement first = ProjectRootElement.Open(linkPath, cache, isExplicitlyLoaded: true, preserveFormatting: null);
            ProjectRootElement second = ProjectRootElement.Open(linkPath, cache, isExplicitlyLoaded: true, preserveFormatting: null);

            second.ShouldBeSameAs(first);
            first.Properties.ShouldHaveSingleItem().Value.ShouldBe("A");

            // Replace the symlink to point at a different target that has the exact same target timestamp.
            File.Delete(linkPath);
            for (int attempt = 0; attempt < 25; attempt++)
            {
                File.CreateSymbolicLink(linkPath, targetB.Path);
                if (new FileInfo(linkPath).LastWriteTime != first.LastWriteTimeWhenRead)
                {
                    break;
                }

                File.Delete(linkPath);
                System.Threading.Thread.Sleep(50);
            }

            new FileInfo(linkPath).LastWriteTime.ShouldNotBe(first.LastWriteTimeWhenRead);

            ProjectRootElement third = ProjectRootElement.Open(linkPath, cache, isExplicitlyLoaded: true, preserveFormatting: null);
            third.ShouldNotBeSameAs(first);
            third.Properties.ShouldHaveSingleItem().Value.ShouldBe("B");
        }
#endif
    }
}
