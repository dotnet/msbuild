// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using System.Xml;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Framework;
using Shouldly;
using Xunit;
using InvalidProjectFileException = Microsoft.Build.Exceptions.InvalidProjectFileException;

#nullable disable

namespace Microsoft.Build.UnitTests.OM.Construction
{
    /// <summary>
    /// Test the ProjectItemElement class
    /// </summary>
    public class ProjectItemElement_Tests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PhaseAttributeMutationAndCloning(bool disabled)
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabled ? ChangeWaves.Wave18_14.ToString() : null);
            ChangeWaves.ResetStateForTests();

            ProjectItemElement item = GetItemFromContent("""
                <Project><Target Name="Build"><ItemGroup><I Include="x" MSBuildPhase="$(Phase)" /></ItemGroup></Target></Project>
                """);
            item.MSBuildPhase.ShouldBe("$(Phase)");
            item.Metadata.Count.ShouldBe(disabled ? 1 : 0);
            item.MSBuildPhase = "Compute";
            item.MSBuildPhase.ShouldBe("Compute");
            if (disabled)
            {
                item.Metadata.ShouldHaveSingleItem().Value.ShouldBe("Compute");
            }

            ProjectItemElement copy = (ProjectItemElement)item.DeepClone(item.ContainingProject, item.Parent);
            copy.MSBuildPhase.ShouldBe("Compute");
            copy.Metadata.Count.ShouldBe(disabled ? 1 : 0);
            item.MSBuildPhase = null;
            item.MSBuildPhase.ShouldBeEmpty();
            item.Metadata.ShouldBeEmpty();
            item.MSBuildPhase = "Precompute";
            item.Metadata.Count.ShouldBe(disabled ? 1 : 0);
        }

        [Theory]
        [InlineData(false, "MSBuildPhase")]
        [InlineData(true, "MSBuildPhase")]
        [InlineData(true, "msbuildphase")]
        public void PhaseAttributeOnItemDefinitionFollowsChangeWave(bool disabled, string attributeName)
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabled ? ChangeWaves.Wave18_14.ToString() : null);
            ChangeWaves.ResetStateForTests();
            string project = $$"""
                <Project>
                  <ItemDefinitionGroup><I {{attributeName}}="metadata" /></ItemDefinitionGroup>
                  <ItemGroup><I Include="x" /></ItemGroup>
                </Project>
                """;

            if (!disabled)
            {
                Should.Throw<InvalidProjectFileException>(() => new ProjectRootElementFromString(project));
                using ProjectRootElementFromString withoutAttribute = new("""
                    <Project><ItemDefinitionGroup><I /></ItemDefinitionGroup></Project>
                    """);
                ProjectItemDefinitionElement itemDefinition = withoutAttribute.Project.ItemDefinitionGroups.Single().ItemDefinitions.Single();
                Should.Throw<InvalidProjectFileException>(() => itemDefinition.AddMetadata(attributeName, "metadata", expressAsAttribute: true));
                return;
            }

            using ProjectRootElementFromString source = new(project);
            ProjectItemDefinitionElement definition = source.Project.ItemDefinitionGroups.Single().ItemDefinitions.Single();
            ProjectItemDefinitionElement copy = (ProjectItemDefinitionElement)definition.DeepClone(source.Project, definition.Parent);
            copy.Metadata.ShouldHaveSingleItem().Value.ShouldBe("metadata");
            new Project(source.Project).GetItems("I").ShouldHaveSingleItem().GetMetadataValue("MSBuildPhase").ShouldBe("metadata");
        }

        [Theory]
        [InlineData(false, "MSBuildPhase")]
        [InlineData(true, "MSBuildPhase")]
        [InlineData(true, "msbuildphase")]
        public void PhaseAttributeOnProjectItemFollowsChangeWave(bool disabled, string attributeName)
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabled ? ChangeWaves.Wave18_14.ToString() : null);
            ChangeWaves.ResetStateForTests();

            using ProjectRootElementFromString source = new($$"""
                <Project><ItemGroup><I Include="x" {{attributeName}}="original" /></ItemGroup></Project>
                """);
            ProjectItemElement item = source.Project.ItemGroups.Single().Items.Single();
            item.Metadata.Count.ShouldBe(disabled ? 1 : 0);
            item.MSBuildPhase = "updated";
            ProjectItemElement copy = (ProjectItemElement)item.DeepClone(source.Project, item.Parent);
            copy.Metadata.Count.ShouldBe(disabled ? 1 : 0);

            if (disabled)
            {
                copy.Metadata.ShouldHaveSingleItem().Name.ShouldBe(attributeName);
            }
            else
            {
                copy.MSBuildPhase.ShouldBe("updated");
            }

            var evaluatedItems = new Project(source.Project).GetItems("I");
            evaluatedItems.Count.ShouldBe(2);
            foreach (var evaluated in evaluatedItems)
            {
                evaluated.GetMetadataValue("MSBuildPhase").ShouldBe(disabled ? "updated" : string.Empty);
            }

            if (!disabled)
            {
                ProjectMetadataElement child = item.AddMetadata("MSBuildPhase", "child");
                Should.Throw<InvalidProjectFileException>(() => child.ExpressedAsAttribute = true);
            }
            ProjectItemElement added = source.Project.AddItemGroup().AddItem("J", "y");
            if (disabled)
            {
                ProjectMetadataElement addedMetadata = added.AddMetadata(attributeName, "added", expressAsAttribute: true);
                addedMetadata.Name = "Other";
                addedMetadata.Name = attributeName;
                addedMetadata.ExpressedAsAttribute = true;
                added.Metadata.ShouldHaveSingleItem().Value.ShouldBe("added");
            }
            else
            {
                Should.Throw<InvalidProjectFileException>(() => added.AddMetadata(attributeName, "added", expressAsAttribute: true));
                ProjectMetadataElement other = added.AddMetadata("Other", "added", expressAsAttribute: true);
                Should.Throw<InvalidProjectFileException>(() => other.Name = attributeName);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PhaseAttributeInChooseItemFollowsChangeWave(bool disabled)
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", disabled ? ChangeWaves.Wave18_14.ToString() : null);
            ChangeWaves.ResetStateForTests();

            using ProjectRootElementFromString source = new("""
                <Project><Choose><When Condition="true"><ItemGroup><I Include="x" MSBuildPhase="metadata" /></ItemGroup></When></Choose></Project>
                """);
            new Project(source.Project).GetItems("I").ShouldHaveSingleItem().GetMetadataValue("MSBuildPhase").ShouldBe(disabled ? "metadata" : string.Empty);
        }

        [Fact]
        public void PhaseMetadataAsElementRemainsAvailable()
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();
            using ProjectRootElementFromString source = new("""
                <Project>
                  <ItemDefinitionGroup><I><MSBuildPhase>definition</MSBuildPhase></I></ItemDefinitionGroup>
                  <ItemGroup><I Include="x" /><J Include="y"><MSBuildPhase>child</MSBuildPhase></J></ItemGroup>
                </Project>
                """);
            Project project = new(source.Project);
            project.GetItems("I").ShouldHaveSingleItem().GetMetadataValue("MSBuildPhase").ShouldBe("definition");
            project.GetItems("J").ShouldHaveSingleItem().GetMetadataValue("MSBuildPhase").ShouldBe("child");
        }

        [Theory]
        [InlineData("<Project><ItemGroup><I Include='x' msbuildphase='Compute' /></ItemGroup></Project>")]
        [InlineData("<Project><Choose><When Condition='true'><ItemGroup><I Include='x' msbuildphase='Compute' /></ItemGroup></When></Choose></Project>")]
        [InlineData("<Project><ItemDefinitionGroup><I msbuildphase='Compute' /></ItemDefinitionGroup></Project>")]
        [InlineData("<Project><Target Name='Build'><ItemGroup><I Include='x' msbuildphase='Compute' /></ItemGroup></Target></Project>")]
        public void PhaseAttributeRequiresCorrectCasing(string project)
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();
            Should.Throw<InvalidProjectFileException>(() => new ProjectRootElementFromString(project));
        }

        private const string RemoveInTarget = @"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Remove='i'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ";

        private const string RemoveOutsideTarget = @"
                    <Project>
                            <ItemGroup>
                                <i Remove='i'/>
                            </ItemGroup>
                    </Project>
                ";
        private const string IncludeOutsideTarget = @"
                    <Project>
                        <ItemGroup>
                            <i Include='i'/>
                        </ItemGroup>
                    </Project>
                ";
        private const string IncludeInsideTarget = @"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ";
        private const string UpdateOutsideTarget = @"
                    <Project>
                            <ItemGroup>
                                <i Update='i'/>
                            </ItemGroup>
                    </Project>
                ";
        private const string UpdateInTarget = @"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Update='i'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ";

        /// <summary>
        /// Read item with no children
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void ReadNoChildren(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            Assert.Equal(0, Helpers.Count(item.Metadata));
        }

        [Fact]
        public void ReadMetadataLocationPreserved()
        {
            string project = """
                <Project>
                    <Target Name='t'>
                        <ItemGroup>
                            <i Include='i' MetadataA='123' MetadataB='xyz' />
                        </ItemGroup>
                    </Target>
                </Project>
                """;

            ProjectItemElement item = GetItemFromContent(project);
            Assert.Equal(2, item.Metadata.Count);
            ProjectMetadataElement metadatum1 = item.Metadata.First();
            ProjectMetadataElement metadatum2 = item.Metadata.Skip(1).First();

            Assert.Equal(4, metadatum1.Location.Line);
            Assert.Equal(4, metadatum2.Location.Line);
            Assert.Equal(27, metadatum1.Location.Column);
            Assert.Equal(43, metadatum2.Location.Column);
        }

        /// <summary>
        /// Read item with no include
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i/>
                        </ItemGroup>
                    </Project>
                ")]
        // https://github.com/dotnet/msbuild/issues/900
        // [InlineData(@"
        //            <Project>
        //                <Target Name='t'>
        //                    <ItemGroup>
        //                        <i/>
        //                    </ItemGroup>
        //                </Target>
        //            </Project>
        //        ")]
        public void ReadInvalidNoInclude(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item which contains text
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='a'>error text</i>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='a'>error text</i>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidContainsText(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with empty include
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include=''/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include=''/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidEmptyInclude(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with reserved element name
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <PropertyGroup Include='i1'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <PropertyGroup Include='i1'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidReservedElementName(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with Exclude without Include
        /// </summary>
        [Fact]
        public void ReadInvalidExcludeWithoutInclude()
        {
            var project = @"
                    <Project>
                        <ItemGroup>
                            <i Exclude='i1'/>
                        </ItemGroup>
                    </Project>
                ";

            var exception =
                Assert.Throws<InvalidProjectFileException>(
                    () => { ProjectRootElement.Create(XmlReader.Create(new StringReader(project))); });

            Assert.Contains("Items that are outside Target elements must have one of the following operations: Include, Update, or Remove.", exception.Message);
        }

        /// <summary>
        /// Read item with Exclude without Include under a target
        /// </summary>
        [Fact]
        public void ReadInvalidExcludeWithoutIncludeUnderTarget()
        {
            var project = @"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Exclude='i1'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ";

            var exception =
                Assert.Throws<InvalidProjectFileException>(
                    () => { ProjectRootElement.Create(XmlReader.Create(new StringReader(project))); });

            Assert.Contains("The attribute \"Exclude\" in element <i> is unrecognized.", exception.Message);
        }

        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i include='i1'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i include='i1'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='i1' exclude='i2' />
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i1' exclude='i2' />
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidItemAttributeCasing(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Basic reading of items
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i1 Include='i'>
                                <m1>v1</m1>
                            </i1>
                            <i2 Include='i' Exclude='j'>
                                <m2>v2</m2>
                            </i2>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i1 Include='i'>
                                    <m1>v1</m1>
                                </i1>
                                <i2 Include='i' Exclude='j'>
                                    <m2>v2</m2>
                                </i2>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i1 Include='i' m1='v1' />
                            <i2 Include='i' Exclude='j' m2='v2' />
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i1 Include='i' m1='v1' />
                                <i2 Include='i' Exclude='j' m2='v2' />
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadBasic(string project)
        {
            using ProjectRootElementFromString projectRootElementFromString = new(project);
            ProjectRootElement projectElement = projectRootElementFromString.Project;
            ProjectItemGroupElement itemGroup = (ProjectItemGroupElement)projectElement.AllChildren.FirstOrDefault(c => c is ProjectItemGroupElement);

            var items = Helpers.MakeList(itemGroup.Items);

            Assert.Equal("i1", items[0].ItemType);
            Assert.Equal("i", items[0].Include);

            var metadata1 = Helpers.MakeList(items[0].Metadata);
            Assert.Single(metadata1);
            Assert.Equal("m1", metadata1[0].Name);
            Assert.Equal("v1", metadata1[0].Value);

            var metadata2 = Helpers.MakeList(items[1].Metadata);
            Assert.Equal("i2", items[1].ItemType);
            Assert.Equal("i", items[1].Include);
            Assert.Equal("j", items[1].Exclude);
            Assert.Single(metadata2);
            Assert.Equal("m2", metadata2[0].Name);
            Assert.Equal("v2", metadata2[0].Value);
        }

        /// <summary>
        /// Read metadata on item
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i1 Include='i'>
                                <m1>v1</m1>
                                <m2 Condition='c'>v2</m2>
                                <m1>v3</m1>
                            </i1>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i1 Include='i'>
                                    <m1>v1</m1>
                                    <m2 Condition='c'>v2</m2>
                                    <m1>v3</m1>
                                </i1>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadMetadata(string project)
        {
            using ProjectRootElementFromString projectRootElementFromString = new(project);
            ProjectRootElement projectElement = projectRootElementFromString.Project;
            ProjectItemGroupElement itemGroup = (ProjectItemGroupElement)projectElement.AllChildren.FirstOrDefault(c => c is ProjectItemGroupElement);
            ProjectItemElement item = Helpers.GetFirst(itemGroup.Items);

            var metadata = Helpers.MakeList(item.Metadata);
            Assert.Equal(3, metadata.Count);
            Assert.Equal("m1", metadata[0].Name);
            Assert.Equal("v1", metadata[0].Value);
            Assert.Equal("m2", metadata[1].Name);
            Assert.Equal("v2", metadata[1].Value);
            Assert.Equal("c", metadata[1].Condition);
            Assert.Equal("m1", metadata[2].Name);
            Assert.Equal("v3", metadata[2].Value);
        }

        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='i1' Update='i2'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i1' Update='i2'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidUpdateWithInclude(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='i1' Exclude='i1' Update='i2'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i1' Exclude='i1' Update='i2'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidUpdateWithIncludeAndExclude(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Exclude='i1' Update='i2'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Exclude='i1' Update='i2'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidUpdateWithExclude(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with Remove inside of Target, but with metadata
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Remove='i1'>
                                    <m> </m>
                            </i>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Remove='i1'>
                                    <m> </m>
                                </i>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidRemoveWithMetadata(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with Remove inside of Target, but with Exclude: not currently supported
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Exclude='i1' Remove='i1'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Exclude='i1' Remove='i1'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidExcludeAndRemove(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with Remove inside of Target, but with Include: not currently supported
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='i1' Remove='i1'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i1' Remove='i1'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadInvalidIncludeAndRemove(string project)
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ProjectRootElement.Create(XmlReader.Create(new StringReader(project)));
            });
        }

        /// <summary>
        /// Read item with Remove inside of Target
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void ReadValidRemove(string project)
        {
            var item = GetItemFromContent(project);

            Assert.Equal("i", item.Remove);
        }

        /// <summary>
        /// Read item with Remove inside of Target
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void ReadValidUpdate(string project)
        {
            var item = GetItemFromContent(project);

            Assert.Equal("i", item.Update);
        }

        /// <summary>
        /// Read item with Exclude without Include, inside of Target
        /// </summary>
        [Theory]
        [InlineData(@"
                    <Project>
                        <ItemGroup>
                            <i Include='i1' Exclude='i2'/>
                        </ItemGroup>
                    </Project>
                ")]
        [InlineData(@"
                    <Project>
                        <Target Name='t'>
                            <ItemGroup>
                                <i Include='i1' Exclude='i2'/>
                            </ItemGroup>
                        </Target>
                    </Project>
                ")]
        public void ReadValidIncludeExclude(string project)
        {
            var item = GetItemFromContent(project);

            Assert.Equal("i1", item.Include);
            Assert.Equal("i2", item.Exclude);
        }

        /// <summary>
        /// Set the include on an item
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetInclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Include = "ib";

            Assert.Equal("ib", item.Include);
        }

        /// <summary>
        /// Set empty include: this removes it
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetEmptyInclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Include = String.Empty;

            Assert.Equal(String.Empty, item.Include);
        }

        /// <summary>
        /// Set null empty : this removes it
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetNullInclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Include = null;

            Assert.Equal(String.Empty, item.Include);
        }

        /// <summary>
        /// Set the Exclude on an item
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetExclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Exclude = "ib";

            Assert.Equal("ib", item.Exclude);
        }

        /// <summary>
        /// Set empty Exclude: this removes it
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetEmptyExclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Exclude = String.Empty;

            Assert.Equal(String.Empty, item.Exclude);
        }

        /// <summary>
        /// Set null Exclude: this removes it
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetNullExclude(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Exclude = null;

            Assert.Equal(String.Empty, item.Exclude);
        }

        /// <summary>
        /// Set Remove when Include is present, inside a target
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetInvalidRemoveWithInclude(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Remove = "i1";
            });
        }

        /// <summary>
        /// Set Update when Include is present
        /// </summary>
        [Theory]
        [InlineData(IncludeInsideTarget)]
        [InlineData(IncludeOutsideTarget)]
        public void SetInvalidUpdateWithInclude(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Update = "i1";
            });
        }

        /// <summary>
        /// Set the Remove on an item
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetRemove(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Remove = "ib";

            Assert.Equal("ib", item.Remove);
        }

        /// <summary>
        /// Set empty Remove: this removes it
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetEmptyRemove(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Remove = String.Empty;

            Assert.Equal(String.Empty, item.Remove);
        }

        /// <summary>
        /// Set null Remove: this removes it
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetNullRemove(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Remove = null;

            Assert.Equal(String.Empty, item.Remove);
        }

        /// <summary>
        /// Set Include when Remove is present
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetInvalidIncludeWithRemove(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Include = "i1";
            });
        }

        /// <summary>
        /// Set Exclude when Remove is present
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetInvalidExcludeWithRemove(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Exclude = "i1";
            });
        }

        /// <summary>
        /// Set Update when Remove is present
        /// </summary>
        [Theory]
        [InlineData(RemoveInTarget)]
        [InlineData(RemoveOutsideTarget)]
        public void SetInvalidUpdateWithRemove(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Update = "i1";
            });
        }

        ///
        /// <summary>
        /// Set the Update on an item
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetUpdate(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Update = "ib";

            Assert.Equal("ib", item.Update);
        }

        /// <summary>
        /// Set empty Update: this removes it
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetEmptyUpdate(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Update = String.Empty;

            Assert.Equal(String.Empty, item.Update);
        }

        /// <summary>
        /// Set null Update: this removes it
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetNullUpdate(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Update = null;

            Assert.Equal(String.Empty, item.Update);
        }

        /// <summary>
        /// Set Include when Update is present
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetInvalidIncludeWithUpdate(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Include = "i1";
            });
        }

        /// <summary>
        /// Set Exclude when Update is present
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetInvalidExcludeWithUpdate(string project)
        {
            Assert.Throws<InvalidOperationException>(() =>
            {
                ProjectItemElement item = GetItemFromContent(project);

                item.Exclude = "i1";
            });
        }

        /// <summary>
        /// Set the condition on an item
        /// </summary>
        [Theory]
        [InlineData(UpdateInTarget)]
        [InlineData(UpdateOutsideTarget)]
        public void SetCondition(string project)
        {
            ProjectItemElement item = GetItemFromContent(project);

            item.Condition = "c";

            Assert.Equal("c", item.Condition);
        }

        /// <summary>
        /// Setting condition should dirty the project
        /// </summary>
        [Fact]
        public void SettingItemConditionDirties()
        {
            Project project = new Project();
            ProjectItem item = project.AddItem("i", "i1")[0];
            project.ReevaluateIfNecessary();

            item.Xml.Condition = "false";
            project.ReevaluateIfNecessary();

            Assert.Empty(Helpers.MakeList(project.Items));
        }

        /// <summary>
        /// Setting include should dirty the project
        /// </summary>
        [Fact]
        public void SettingItemIncludeDirties()
        {
            Project project = new Project();
            ProjectItem item = project.AddItem("i", "i1")[0];
            project.ReevaluateIfNecessary();

            item.Xml.Include = "i2";
            project.ReevaluateIfNecessary();

            Assert.Equal("i2", Helpers.GetFirst(project.Items).EvaluatedInclude);
        }

        /// <summary>
        /// Setting exclude should dirty the project
        /// </summary>
        [Fact]
        public void SettingItemExcludeDirties()
        {
            Project project = new Project();
            ProjectItem item = project.AddItem("i", "i1")[0];
            project.ReevaluateIfNecessary();

            item.Xml.Exclude = "i1";
            project.ReevaluateIfNecessary();

            Assert.Empty(Helpers.MakeList(project.Items));
        }

        /// <summary>
        /// Setting exclude should dirty the project
        /// </summary>
        [Fact]
        public void SettingItemRemoveDirties()
        {
            ProjectRootElement project = ProjectRootElement.Create();

            ProjectItemElement item = project.AddTarget("t").AddItemGroup().AddItem("i", "i1");
            item.Include = null;
            Helpers.ClearDirtyFlag(project);

            Assert.False(project.HasUnsavedChanges);

            item.Remove = "i2";

            Assert.Equal("i2", item.Remove);
            Assert.True(project.HasUnsavedChanges);
        }

        /// <summary>
        /// Setting update should dirty the project
        /// </summary>
        [Fact]
        public void SettingItemUpdateDirties()
        {
            ProjectRootElement project = ProjectRootElement.Create();

            ProjectItemElement item = project.AddItemGroup().AddItem("i", "i1");
            item.Include = null;
            Helpers.ClearDirtyFlag(project);

            Assert.False(project.HasUnsavedChanges);

            item.Update = "i2";

            Assert.Equal("i2", item.Update);
            Assert.True(project.HasUnsavedChanges);
        }

        private static ProjectItemElement GetItemFromContent(string content)
        {
            using ProjectRootElementFromString projectRootElementFromString = new(content);
            ProjectRootElement project = projectRootElementFromString.Project;

            return Helpers.GetFirst(project.Items);
        }
    }
}
