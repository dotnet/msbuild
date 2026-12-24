// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.Construction;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;

using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.Evaluation
{
    /// <summary>
    /// Tests mainly for project evaluation
    /// </summary>
    public class ItemEvaluation_Tests : IDisposable
    {
        /// <summary>
        /// Cleanup
        /// </summary>
        public ItemEvaluation_Tests()
        {
            ProjectCollection.GlobalProjectCollection.UnloadAllProjects();
            GC.Collect();
        }

        /// <summary>
        /// Cleanup
        /// </summary>
        public void Dispose()
        {
            ProjectCollection.GlobalProjectCollection.UnloadAllProjects();
            GC.Collect();
        }

        [Fact]
        public void IncludeShouldPreserveIntermediaryReferences()
        {
            var content = @"
                            <i2 Include='a;b;c'>
                                <m1>m1_contents</m1>
                                <m2>m2_contents</m2>
                            </i2>

                            <i Include='@(i2)'/>

                            <i2 Include='d;e;f;@(i2)'>
                                <m1>m1_updated</m1>
                                <m2>m2_updated</m2>
                            </i2>";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);

            var mI2_1 = new Dictionary<string, string>
            {
                {"m1", "m1_contents"},
                {"m2", "m2_contents"},
            };

            var itemsForI = items.Where(i => i.ItemType == "i").ToList();
            ObjectModelHelpers.AssertItems(new[] { "a", "b", "c" }, itemsForI, mI2_1);

            var mI2_2 = new Dictionary<string, string>
            {
                {"m1", "m1_updated"},
                {"m2", "m2_updated"},
            };

            var itemsForI2 = items.Where(i => i.ItemType == "i2").ToList();
            ObjectModelHelpers.AssertItems(
                new[] { "a", "b", "c", "d", "e", "f", "a", "b", "c" },
                itemsForI2,
                new[] { mI2_1, mI2_1, mI2_1, mI2_2, mI2_2, mI2_2, mI2_2, mI2_2, mI2_2 });
        }

        [Theory]
        // remove the items by referencing each one
        [InlineData(
            @"
            <i2 Include='a;b;c'>
                <m1>m1_contents</m1>
                <m2>m2_contents</m2>
            </i2>

            <i Include='@(i2)'/>

            <i2 Remove='a;b;c'/>")]
        // remove the items via a glob
        [InlineData(
            @"
            <i2 Include='a;b;c'>
                <m1>m1_contents</m1>
                <m2>m2_contents</m2>
            </i2>

            <i Include='@(i2)'/>

            <i2 Remove='*'/>")]
        public void RemoveShouldPreserveIntermediaryReferences(string content)
        {
            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);

            var expectedMetadata = new Dictionary<string, string>
            {
                {"m1", "m1_contents"},
                {"m2", "m2_contents"}
            };

            var itemsForI = items.Where(i => i.ItemType == "i").ToList();
            ObjectModelHelpers.AssertItems(new[] { "a", "b", "c" }, itemsForI, expectedMetadata);

            var itemsForI2 = items.Where(i => i.ItemType == "i2").ToList();
            ObjectModelHelpers.AssertItems(Array.Empty<string>(), itemsForI2);
        }

        [Fact]
        public void RemoveRespectsItemTransform()
        {
            var content = @"
                            <i Include='a;b;c' />

                            <i Remove='@(i->WithMetadataValue(`Identity`, `b`))' />
                            <i Remove='@(i->`%(Extension)`)' /> <!-- should do nothing -->";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);

            ObjectModelHelpers.AssertItems(new[] { "a", "c" }, items);
        }

        [Fact]
        public void UpdateRespectsItemTransform()
        {
            var content = @"
                            <i Include='a;b;c' />

                            <i Update='@(i->WithMetadataValue(`Identity`, `b`))'>
                                <m1>m1_updated</m1>
                            </i>
                            <i Update=`@(i->'%(Extension)')`> <!-- should do nothing -->
                                <m2>m2_updated</m2>
                            </i>";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);

            ObjectModelHelpers.AssertItems(new[] { "a", "b", "c" }, items,
                new[] {
                    new Dictionary<string, string>(),
                    new Dictionary<string, string> { ["m1"] = "m1_updated" },
                    new Dictionary<string, string>(),
                });
        }

        [Fact]
        public void UpdateShouldPreserveIntermediaryReferences()
        {
            var content = @"
                            <i2 Include='a;b;c'>
                                <m1>m1_contents</m1>
                                <m2>%(Identity)</m2>
                            </i2>

                            <i Include='@(i2)'>
                                <m3>@(i2 -> '%(m2)')</m3>
                                <m4 Condition=""'@(i2 -> '%(m2)')' == 'a;b;c'"">m4_contents</m4>
                            </i>

                            <i2 Update='a;b;c'>
                                <m1>m1_updated</m1>
                                <m2>m2_updated</m2>
                                <m3>m3_updated</m3>
                                <m4>m4_updated</m4>
                            </i2>";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);


            var a = new Dictionary<string, string>
            {
                {"m1", "m1_contents"},
                {"m2", "a"},
                {"m3", "a;b;c"},
                {"m4", "m4_contents"},
            };

            var b = new Dictionary<string, string>
            {
                {"m1", "m1_contents"},
                {"m2", "b"},
                {"m3", "a;b;c"},
                {"m4", "m4_contents"}
            };

            var c = new Dictionary<string, string>
            {
                {"m1", "m1_contents"},
                {"m2", "c"},
                {"m3", "a;b;c"},
                {"m4", "m4_contents"},
            };

            var itemsForI = items.Where(i => i.ItemType == "i").ToList();
            ObjectModelHelpers.AssertItems(new[] { "a", "b", "c" }, itemsForI, new[] { a, b, c });

            var metadataForI2 = new Dictionary<string, string>
            {
                {"m1", "m1_updated"},
                {"m2", "m2_updated"},
                {"m3", "m3_updated"},
                {"m4", "m4_updated"}
            };

            var itemsForI2 = items.Where(i => i.ItemType == "i2").ToList();
            ObjectModelHelpers.AssertItems(new[] { "a", "b", "c" }, itemsForI2, metadataForI2);
        }

        public static IEnumerable<object[]> IndirectItemReferencesTestData
        {
            get
            {
                // indirect item reference via properties in metadata
                yield return new object[]
                {
                    @"<Project>
                      <ItemGroup>
                        <IndirectItem Include=`1` />
                        <IndirectItem Include=`2` />
                      </ItemGroup>
                      <PropertyGroup>
                        <P1>@(IndirectItem)</P1>
                        <P2>$(P1)</P2>
                      </PropertyGroup>

                      <ItemGroup>
                        <i Include=`val`>
                          <m1>$(P1)</m1>
                          <m2>$(P2)</m2>
                        </i>
                      </ItemGroup>

                    </Project>",
                    new []{"val"},
                    new Dictionary<string, string>
                    {
                        {"m1", "1;2"},
                        {"m2", "1;2"}
                    }
                };

                // indirect item reference via properties in metadata condition
                yield return new object[]
                {
                    @"<Project>
                      <ItemGroup>
                        <IndirectItem Include=`1` />
                        <IndirectItem Include=`2` />
                      </ItemGroup>
                      <PropertyGroup>
                        <P1>@(IndirectItem)</P1>
                        <P2>$(P1)</P2>
                      </PropertyGroup>

                      <ItemGroup>
                        <i Include=`val`>
                          <m1 Condition=`'$(P1)' == '1;2'`>val1</m1>
                          <m2 Condition=`'$(P2)' == '1;2'`>val2</m2>
                        </i>
                      </ItemGroup>

                    </Project>",
                    new []{"val"},
                    new Dictionary<string, string>
                    {
                        {"m1", "val1"},
                        {"m2", "val2"}
                    }
                };

                // indirect item reference via properties in include
                yield return new object[]
                {
                    @"<Project>
                      <ItemGroup>
                        <IndirectItem Include=`1` />
                        <IndirectItem Include=`2` />
                      </ItemGroup>
                      <PropertyGroup>
                        <P1>@(IndirectItem)</P1>
                        <P2>$(P1)</P2>
                      </PropertyGroup>

                      <ItemGroup>
                        <i Include=`$(P1)`/>
                        <i Include=`$(P2)`/>
                      </ItemGroup>

                    </Project>",
                    new []{"1", "2", "1", "2"},
                    new Dictionary<string, string>()
                };

                // indirect item reference via properties in condition
                yield return new object[]
                {
                    @"<Project>
                      <ItemGroup>
                        <IndirectItem Include=`1` />
                        <IndirectItem Include=`2` />
                      </ItemGroup>
                      <PropertyGroup>
                        <P1>@(IndirectItem)</P1>
                        <P2>$(P1)</P2>
                      </PropertyGroup>

                      <ItemGroup>
                        <i Condition=`'$(P1)' == '1;2'` Include=`val1`/>
                        <i Condition=`'$(P2)' == '1;2'` Include=`val2`/>
                      </ItemGroup>

                    </Project>",
                    new []{"val1", "val2"},
                    new Dictionary<string, string>()
                };

                // indirect item reference via metadata reference in conditions and metadata
                yield return new object[]
                {
                    @"<Project>
                      <ItemGroup>
                        <IndirectItem Include=`1` />
                        <IndirectItem Include=`2` />
                      </ItemGroup>
                      <PropertyGroup>
                        <P1>@(IndirectItem)</P1>
                        <P2>$(P1)</P2>
                      </PropertyGroup>

                      <ItemGroup>
                        <i Include=`val`>
                          <m1 Condition=`'$(P2)' == '1;2'`>$(P2)</m1>
                          <m2 Condition=`'%(m1)' == '1;2'`>%(m1)</m2>
                        </i>
                      </ItemGroup>

                    </Project>",
                    new []{"val"},
                    new Dictionary<string, string>
                    {
                        {"m1", "1;2"},
                        {"m2", "1;2"}
                    }
                };
            }
        }

        [Theory]
        [MemberData(nameof(IndirectItemReferencesTestData))]
        public void ItemOperationsShouldExpandIndirectItemReferences(string projectContent, string[] expectedItemValues, Dictionary<string, string> expectedItemMetadata)
        {
            var items = ObjectModelHelpers.GetItems(projectContent);

            ObjectModelHelpers.AssertItems(expectedItemValues, items, expectedItemMetadata);
        }

        [Fact]
        public void OnlyPropertyReferencesGetExpandedInPropertyFunctionArgumentsInsideIncludeAttributes()
        {
            var projectContent =
@"<Project>
        <ItemGroup>
            <A Include=`1`/>
            <B Include=`$([System.String]::new('@(A)'))`/>
            <C Include=`$([System.String]::new('$(P)'))`/>
        </ItemGroup>

        <PropertyGroup>
            <P>@(A)</P>
        </PropertyGroup>
</Project>";

            var items = ObjectModelHelpers.GetItems(projectContent, allItems: true);

            ObjectModelHelpers.AssertItems(new[] { "1", "@(A)", "@(A)" }, items);
        }

        [Fact]
        public void MetadataAndPropertyReferencesGetExpandedInPropertyFunctionArgumentsInsideMetadataElements()
        {
            var projectContent =
@"<Project>
        <ItemGroup>
            <A Include=`1` />
            <B Include=`B`>
               <M>$([System.String]::new(`%(Identity)`))</M>
               <M2>$([System.String]::new(`%(M)`))</M2>
            </B>
            <C Include=`C`>
               <M>$([System.String]::new(`$(P)`))</M>
               <M2>$([System.String]::new(`%(M)`))</M2>
            </C>
            <D Include=`D`>
               <M>$([System.String]::new(`@(A)`))</M>
               <M2>$([System.String]::new(`%(M)`))</M2>
            </D>
        </ItemGroup>

        <PropertyGroup>
            <P>@(A)</P>
        </PropertyGroup>
</Project>";

            var items = ObjectModelHelpers.GetItems(projectContent, allItems: true);

            var expectedMetadata = new[]
            {
                new Dictionary<string, string>(),
                new Dictionary<string, string>
                {
                    {"M", "B"},
                    {"M2", "B"}
                },
                new Dictionary<string, string>
                {
                    {"M", "@(A)"},
                    {"M2", "@(A)"}
                },
                new Dictionary<string, string>
                {
                    {"M", "@(A)"},
                    {"M2", "@(A)"}
                }
            };

            ObjectModelHelpers.AssertItems(new[] { "1", "B", "C", "D" }, items, expectedMetadata);
        }

        [Fact]
        public void ExcludeSeesIntermediaryState()
        {
            var projectContent =
@"<Project>
  <ItemGroup>
    <a Include=`1` />
    <i Include=`1;2` Exclude=`@(a)` />
    <a Include=`2` />
    <a Condition=`'@(a)' == '1;2'` Include=`3` />
  </ItemGroup>
  <Target Name=`Build`>
    <Message Text=`Done!` />
  </Target>
</Project>";

            var items = ObjectModelHelpers.GetItems(projectContent);

            ObjectModelHelpers.AssertItems(new[] { "2" }, items);
        }

        [Fact]
        public void MultipleInterItemDependenciesOnSameItemOperation()
        {
            var content = @"
                            <i1 Include='i1_1;i1_2;i1_3;i1_4;i1_5'/>
                            <i1 Update='*'>
                                <m>i1</m>
                            </i1>
                            <i1 Remove='*i1_5'/>

                            <i_cond Condition='@(i1->Count()) == 4' Include='i1 has 4 items'/>

                            <i2 Include='@(i1);i2_4'/>
                            <i2 Remove='i?_4'/>
                            <i2 Update='i?_1'>
                               <m>i2</m>
                            </i2>

                            <i3 Include='@(i1);i3_3'/>
                            <i3 Remove='*i?_3'/>

                            <i1 Remove='*i1_2'/>
                            <i1 Include='i1_6'/>";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content, allItems: true);

            var i1BaseMetadata = new Dictionary<string, string>
            {
                {"m", "i1"}
            };

            // i1 items: i1_1; i1_3; i1_4; i1_6
            var i1Metadata = new Dictionary<string, string>[]
            {
                i1BaseMetadata,
                i1BaseMetadata,
                i1BaseMetadata,
                new Dictionary<string, string>()
            };

            var i1Items = items.Where(i => i.ItemType == "i1").ToList();
            ObjectModelHelpers.AssertItems(new[] { "i1_1", "i1_3", "i1_4", "i1_6" }, i1Items, i1Metadata);

            // i2 items: i1_1; i1_2; i1_3
            var i2Metadata = new Dictionary<string, string>[]
            {
                new Dictionary<string, string>
                {
                    {"m", "i2"}
                },
                i1BaseMetadata,
                i1BaseMetadata
            };

            var i2Items = items.Where(i => i.ItemType == "i2").ToList();
            ObjectModelHelpers.AssertItems(new[] { "i1_1", "i1_2", "i1_3" }, i2Items, i2Metadata);

            // i3 items: i1_1; i1_2; i1_4
            var i3Items = items.Where(i => i.ItemType == "i3").ToList();
            ObjectModelHelpers.AssertItems(new[] { "i1_1", "i1_2", "i1_4" }, i3Items, i1BaseMetadata);

            var i_condItems = items.Where(i => i.ItemType == "i_cond").ToList();
            ObjectModelHelpers.AssertItems(new[] { "i1 has 4 items" }, i_condItems);
        }

        [Fact]
        public void LongIncludeChain()
        {
            const int INCLUDE_COUNT = 10000;

            // This was about the minimum count needed to repro a StackOverflowException
            // const int INCLUDE_COUNT = 4000;

            StringBuilder content = new StringBuilder();
            for (int i = 0; i < INCLUDE_COUNT; i++)
            {
                content.Append("<i Include='ItemValue").Append(i).AppendLine("' />");
            }

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content.ToString());

            Assert.Equal(INCLUDE_COUNT, items.Count);
        }

        // see https://github.com/dotnet/msbuild/issues/2069
        [Fact]
        public void ImmutableListBuilderBug()
        {
            var content = @"<i Include=""0;x1;x2;x3;x4;x5;6;7;8;9""/>
                            <i Remove=""x*""/>";

            IList<ProjectItem> items = ObjectModelHelpers.GetItemsFromFragment(content);

            Assert.Equal("0;6;7;8;9", String.Join(";", items.Select(i => i.EvaluatedInclude)));
        }

        [Fact]
        public void LazyWildcardExpansionDoesNotEvaluateWildCardsIfNotReferenced()
        {
            var content = @"
<Project>
   <Import Project=`foo/*.props`/>
   <ItemGroup>
      <i Include=`**/foo/**/*.cs` />
      <i2 Include=`**/bar/**/*.cs` />
      <i3 Include=`**/yyy/**/*.cs` Exclude=`mock-value` />
   </ItemGroup>

   <ItemGroup>
      <ItemReference Include=`@(i)`/>
      <FullPath Include=`@(i->'%(FullPath)')`/>
      <Identity Include=`@(i->'%(Identity)')`/>
      <RecursiveDir Include=`@(i->'%(RecursiveDir)')`/>
   </ItemGroup>
</Project>
".Cleanup();

            var import = @"
<Project>
   <PropertyGroup>
      <FromImport>true</FromImport>
   </PropertyGroup>
</Project>
".Cleanup();
            using (var env = TestEnvironment.Create())
            {
                var projectFiles = env.CreateTestProjectWithFiles(content, new[] { "foo/extra.props", "foo/a.cs", "foo/b.cs", "bar/c.cs", "bar/d.cs", "yyy/d.cs" });

                File.WriteAllText(projectFiles.CreatedFiles[0], import);

                env.SetEnvironmentVariable("MsBuildSkipEagerWildCardEvaluationRegexes", ".*foo.*;.*yyy*.");

                EngineFileUtilities.CaptureLazyWildcardRegexes();

                var project = new Project(projectFiles.ProjectFile);

                Assert.Equal("true", project.GetPropertyValue("FromImport"));
                Assert.Equal("**/foo/**/*.cs", project.GetConcatenatedItemsOfType("i"));
                Assert.Equal("**/yyy/**/*.cs", project.GetConcatenatedItemsOfType("i3"));

                var expectedItems = "bar\\c.cs;bar\\d.cs";

                if (!NativeMethodsShared.IsWindows)
                {
                    expectedItems = expectedItems.ToSlash();
                }

                Assert.Equal(expectedItems, project.GetConcatenatedItemsOfType("i2"));

                var fullPathItems = project.GetConcatenatedItemsOfType("FullPath");
                Assert.Contains("a.cs", fullPathItems);
                Assert.Contains("b.cs", fullPathItems);

                var identityItems = project.GetConcatenatedItemsOfType("Identity");
                Assert.Contains("a.cs", identityItems);
                Assert.Contains("b.cs", identityItems);

                // direct item references do not expand the lazy wildcard
                Assert.Equal("**/foo/**/*.cs", project.GetConcatenatedItemsOfType("ItemReference"));

                // recursive dir does not work with lazy wildcards
                Assert.Equal(string.Empty, project.GetConcatenatedItemsOfType("RecursiveDir"));
            }
        }

        [Fact]
        public void DoesNotCrashWhenUnEvaluatedWildCardLooksLikeUNC()
        {
            var content = """
                <Project>

                  <PropertyGroup>
                    <A>$(B)\</A>
                  </PropertyGroup>

                  <ItemGroup>
                    <None Include="$(A)\csc.*" />
                    <None Update="2.txt">
                      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
                    </None>
                  </ItemGroup>

                  <Target Name="a" />

                </Project>
                """.Cleanup();

            using var env = TestEnvironment.Create();

            var projectFiles = env.CreateTestProjectWithFiles(content);

            env.SetEnvironmentVariable("MsBuildSkipEagerWildCardEvaluationRegexes", ".*");

            EngineFileUtilities.CaptureLazyWildcardRegexes();

            Project project = Should.NotThrow(() => new Project(projectFiles.ProjectFile));

            project.GetConcatenatedItemsOfType("None").ShouldContain("csc.*");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DifferentExcludesOnSameWildcardProduceDifferentResults(bool cacheFileEnumerations)
        {
            var projectContents = @"
<Project>
   <ItemGroup>
      <i Include=`**/*.cs`/>
      <i Include=`**/*.cs` Exclude=`*a.cs`/>
      <i Include=`**/*.cs` Exclude=`a.cs;c.cs`/>
   </ItemGroup>
</Project>
".Cleanup();

            try
            {
                using (var env = TestEnvironment.Create())
                {
                    if (cacheFileEnumerations)
                    {
                        env.SetEnvironmentVariable("MsBuildCacheFileEnumerations", "1");
                    }

                    ObjectModelHelpers.AssertItemEvaluationFromProject(
                        projectContents,
                        inputFiles: new[] { "a.cs", "b.cs", "c.cs" },
                        expectedInclude: new[] { "a.cs", "b.cs", "c.cs", "b.cs", "c.cs", "b.cs" });
                }
            }
            finally
            {
                FileMatcher.ClearCaches();
            }
        }

        // see https://github.com/dotnet/msbuild/issues/3460
        [Fact]
        public void MetadataPropertyFunctionBug()
        {
            const string prefix = "SomeLongPrefix-"; // Needs to be longer than "%(FileName)"
            var projectContent = $@"
<Project>
  <ItemGroup>
    <Bar Include=`{prefix}foo`>
      <Baz>$([System.String]::new(%(FileName)).Substring({prefix.Length}))</Baz>
    </Bar>
  </ItemGroup>
</Project>
".Cleanup();

            var items = ObjectModelHelpers.GetItems(projectContent, allItems: true);

            var expectedMetadata = new[]
            {
                new Dictionary<string, string>
                {
                    {"Baz", "foo"},
                },
            };

            ObjectModelHelpers.AssertItems(new[] { $"{prefix}foo" }, items, expectedMetadata);
        }

        [Fact]
        public void EvaluatorMetadataTableSnapshotsNamesAndUpdatesAnExistingIndex()
        {
            ProjectRootElement root = ProjectRootElement.Create();
            ProjectItemElement item = root.AddItemGroup().AddItem("I", "item");
            ProjectMetadataElement first = item.AddMetadata("First", "one");
            ProjectMetadataElement second = item.AddMetadata("Second", "two");
            var table = new EvaluatorMetadataTable("I", 2);

            table.GetEscapedValue("First").ShouldBeEmpty();
            table.GetEscapedValueIfPresent("i", "First").ShouldBeNull();

            table.SetValue(first, "one");
            first.Name = "Renamed";

            table.GetEscapedValue("First").ShouldBe("one");
            table.GetEscapedValue("i", "FIRST").ShouldBe("one");
            table.GetEscapedValueIfPresent("", "First").ShouldBeNull();
            table.GetEscapedValueIfPresent("Other", "First").ShouldBeNull();
            table.GetEscapedValueIfPresent(null, "Missing").ShouldBeNull();

            second.Name = "fIrSt";
            table.SetValue(second, string.Empty);

            table.GetEscapedValueIfPresent(null, "FIRST").ShouldBe(string.Empty);
            table.Count.ShouldBe(2);
            table[0].Element.ShouldBeSameAs(first);
            table[0].Name.ShouldBe("First");
            table[1].Name.ShouldBe("fIrSt");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ItemDefinitionConditionReadsEmptyMetadataBeforeFirstDefinition(bool projectInstance)
        {
            ProjectRootElement root = ProjectRootElement.Create();
            ProjectItemDefinitionGroupElement group = root.AddItemDefinitionGroup();
            ProjectItemDefinitionElement matching = group.AddItemDefinition("Matching");
            matching.Condition = "'%(Missing)' == '' and '%(Matching.Missing)' == ''";
            matching.AddMetadata("Color", "green");
            ProjectItemDefinitionElement skipped = group.AddItemDefinition("Skipped");
            skipped.Condition = "'%(Missing)' != ''";
            skipped.AddMetadata("Color", "red");
            ProjectItemGroupElement items = root.AddItemGroup();
            items.AddItem("Matching", "item");
            items.AddItem("Skipped", "item");

            if (projectInstance)
            {
                ProjectInstance project = ProjectInstance.FromProjectRootElement(root, new ProjectOptions());
                project.GetItems("Matching").ShouldHaveSingleItem().GetMetadataValue("Color").ShouldBe("green");
                project.GetItems("Skipped").ShouldHaveSingleItem().GetMetadataValue("Color").ShouldBeEmpty();
            }
            else
            {
                var project = new Project(root, null, null, ProjectCollection.GlobalProjectCollection);
                project.GetItems("Matching").ShouldHaveSingleItem().GetMetadataValue("Color").ShouldBe("green");
                project.GetItems("Skipped").ShouldHaveSingleItem().GetMetadataValue("Color").ShouldBeEmpty();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void InvariantMetadataPreservesDuplicateCasingAcrossObjectModels(bool projectInstance)
        {
            ProjectRootElement root = ProjectRootElement.Create();
            ProjectItemElement item = root.AddItemGroup().AddItem("I", "item");
            item.AddMetadata("Alpha", "one").ExpressedAsAttribute = true;
            item.AddMetadata("aLPHA", "two");

            string value = projectInstance
                ? ProjectInstance.FromProjectRootElement(root, new ProjectOptions()).GetItems("I").ShouldHaveSingleItem().GetMetadataValue("alpha")
                : new Project(root, null, null, ProjectCollection.GlobalProjectCollection).GetItems("I").ShouldHaveSingleItem().GetMetadataValue("alpha");

            value.ShouldBe("two");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RemoveOperationsReuseMemoizedSnapshotsForGlobsToIgnore(bool projectInstance)
        {
            string content = """
                <Project>
                  <ItemGroup>
                    <NoGlob Include="a.cs;b.cs">
                      <Stamp>$([System.Guid]::NewGuid())</Stamp>
                    </NoGlob>
                    <NoGlobRef1 Include="@(NoGlob)" />
                    <NoGlob Remove="*.tmp" />
                    <NoGlobRef2 Include="@(NoGlob)" />

                    <GlobLiteral Include="*.cs">
                      <Stamp>$([System.Guid]::NewGuid())</Stamp>
                    </GlobLiteral>
                    <GlobLiteralRef1 Include="@(GlobLiteral)" />
                    <GlobLiteral Remove="b.cs" />
                    <GlobLiteral Remove="*.bak" Condition="false" />
                    <GlobLiteralRef2 Include="@(GlobLiteral)" />

                    <GlobValueEq Include="*.cs;*.tmp;*.bak">
                      <Stamp>$([System.Guid]::NewGuid())</Stamp>
                    </GlobValueEq>
                    <GlobValueEqRefEmpty Include="@(GlobValueEq)" />
                    <GlobValueEq Remove="*.tmp;*.bak" />
                  </ItemGroup>
                  <ItemGroup Condition="'@(GlobValueEq)' != ''">
                    <GlobValueEqRef1 Include="@(GlobValueEq)" />
                    <GlobValueEq Remove="*.bak;*.tmp" />
                    <GlobValueEqRef2 Include="@(GlobValueEq)" />
                  </ItemGroup>
                </Project>
                """;

            using TestEnvironment env = TestEnvironment.Create();
            TransientTestProjectWithFiles projectFiles = env.CreateTestProjectWithFiles(content, ["a.cs", "b.cs", "c.tmp", "d.bak"]);

            if (projectInstance)
            {
                ProjectInstance project = ProjectInstance.FromFile(projectFiles.ProjectFile, new ProjectOptions());
                Verify(type => project.GetItems(type));
            }
            else
            {
                using ProjectCollection projectCollection = new ProjectCollection();
                Project project = new Project(projectFiles.ProjectFile, null, null, projectCollection);
                Verify(type => project.GetItems(type));
            }

            static void Verify<TItem>(Func<string, ICollection<TItem>> getItems)
                where TItem : IItem
            {
                string noGlobStamp1 = getItems("NoGlobRef1").Single(i => i.EvaluatedInclude == "a.cs").GetMetadataValue("Stamp");
                noGlobStamp1.ShouldNotBeNullOrEmpty();
                getItems("NoGlobRef2").Single(i => i.EvaluatedInclude == "a.cs").GetMetadataValue("Stamp").ShouldBe(noGlobStamp1);

                string globLiteralStamp1 = getItems("GlobLiteralRef1").Single(i => i.EvaluatedInclude == "a.cs").GetMetadataValue("Stamp");
                globLiteralStamp1.ShouldNotBeNullOrEmpty();
                getItems("GlobLiteralRef2").Select(i => i.EvaluatedInclude).ShouldBe(["a.cs"]);
                getItems("GlobLiteralRef2").Single().GetMetadataValue("Stamp").ShouldBe(globLiteralStamp1);

                string globValueEqStamp1 = getItems("GlobValueEqRef1").Single(i => i.EvaluatedInclude == "a.cs").GetMetadataValue("Stamp");
                globValueEqStamp1.ShouldNotBeNullOrEmpty();
                getItems("GlobValueEqRef1").Select(i => i.EvaluatedInclude).ShouldBe(["a.cs", "b.cs"], ignoreOrder: true);
                getItems("GlobValueEqRef2").Select(i => i.EvaluatedInclude).ShouldBe(["a.cs", "b.cs"], ignoreOrder: true);
                getItems("GlobValueEqRef2").Single(i => i.EvaluatedInclude == "a.cs").GetMetadataValue("Stamp").ShouldBe(globValueEqStamp1);
                getItems("GlobValueEqRefEmpty").Select(i => i.EvaluatedInclude).ShouldBe(["a.cs", "b.cs", "c.tmp", "d.bak"], ignoreOrder: true);
            }
        }

        [Fact]
        public void DesignTimeItemsIgnoringConditionPreservesGlobsToIgnoreSemantics()
        {
            string content = """
                <Project>
                  <ItemGroup>
                    <I Include="*.cs;*.tmp" Condition="false" />
                    <I Remove="*.tmp" />
                  </ItemGroup>
                </Project>
                """;

            using TestEnvironment env = TestEnvironment.Create();
            TransientTestProjectWithFiles projectFiles = env.CreateTestProjectWithFiles(content, ["a.cs", "b.tmp"]);

            using ProjectCollection projectCollection = new ProjectCollection();
            Project project = new Project(projectFiles.ProjectFile, null, null, projectCollection);

            project.GetItems("I").ShouldBeEmpty();
            project.GetItemsIgnoringCondition("I").Select(i => i.EvaluatedInclude).ShouldBe(["a.cs"]);
        }

        [Fact]
        public void GetMatchedItemsFiltersFalseConditionsAndHandlesSubsequentRemovals()
        {
            string content = """
                <Project>
                  <ItemGroup>
                    <I Include="false1" Condition="false" />
                    <I Include="t1;t2">
                      <M>v1</M>
                    </I>
                    <Ref1 Include="@(I)" />
                    <Ref2 Include="@(I)" />
                    <CountBefore Include="@(I->Count())" />
                    <NonEmptyBefore Include="yes" Condition="'@(I)' != ''" />
                    <I Remove="false1" />
                    <I Include="t3">
                      <M>v1</M>
                    </I>
                    <Ref3 Include="@(I)" />
                    <I Update="t1">
                      <M>v2</M>
                    </I>
                    <Ref4 Include="@(I)" />
                    <CountAfterRemoveFalse Include="@(I->Count())" />
                    <I Remove="@(I)" />
                    <OnlyFalse Include="f1" Condition="false" />
                    <EmptyAfterRemoveAll Include="yes" Condition="'@(I)' == ''" />
                    <EmptyOnlyFalse Include="yes" Condition="'@(OnlyFalse)' == ''" />
                  </ItemGroup>
                </Project>
                """;

            using TestEnvironment env = TestEnvironment.Create();
            TransientTestProjectWithFiles projectFiles = env.CreateTestProjectWithFiles(content);

            using ProjectCollection projectCollection = new ProjectCollection();
            Project project = new Project(projectFiles.ProjectFile, null, null, projectCollection);

            project.GetItems("Ref1").Select(i => i.EvaluatedInclude).ShouldBe(["t1", "t2"]);
            project.GetItems("Ref2").Select(i => i.EvaluatedInclude).ShouldBe(["t1", "t2"]);
            project.GetItems("Ref3").Select(i => i.EvaluatedInclude).ShouldBe(["t1", "t2", "t3"]);
            project.GetItems("Ref4").Select(i => i.EvaluatedInclude).ShouldBe(["t1", "t2", "t3"]);

            project.GetItems("Ref1").Single(i => i.EvaluatedInclude == "t1").GetMetadataValue("M").ShouldBe("v1");
            project.GetItems("Ref2").Single(i => i.EvaluatedInclude == "t1").GetMetadataValue("M").ShouldBe("v1");
            project.GetItems("Ref3").Single(i => i.EvaluatedInclude == "t1").GetMetadataValue("M").ShouldBe("v1");
            project.GetItems("Ref4").Single(i => i.EvaluatedInclude == "t1").GetMetadataValue("M").ShouldBe("v2");

            project.GetItems("CountBefore").ShouldHaveSingleItem().EvaluatedInclude.ShouldBe("2");
            project.GetItems("NonEmptyBefore").ShouldHaveSingleItem().EvaluatedInclude.ShouldBe("yes");
            project.GetItems("CountAfterRemoveFalse").ShouldHaveSingleItem().EvaluatedInclude.ShouldBe("3");
            project.GetItems("EmptyAfterRemoveAll").ShouldHaveSingleItem().EvaluatedInclude.ShouldBe("yes");
            project.GetItems("EmptyOnlyFalse").ShouldHaveSingleItem().EvaluatedInclude.ShouldBe("yes");

            project.GetItems("I").ShouldBeEmpty();
            project.GetItemsIgnoringCondition("I").ShouldBeEmpty();
            project.GetItems("OnlyFalse").ShouldBeEmpty();
            project.GetItemsIgnoringCondition("OnlyFalse").Select(i => i.EvaluatedInclude).ShouldBe(["f1"]);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void GetAllItemsDeferredPreservesCrossTypeDeclarationOrder(bool projectInstance)
        {
            string multiTypeContent = """
                <Project>
                  <ItemGroup>
                    <OnlyRemoved Remove="missing" />
                    <Z Include="z1;z2" />
                    <B Include="b1;shared" />
                    <C Include="c1;c2" />
                    <Z Include="shared" />
                    <D Include="d1" Condition="false" />
                    <B Include="b2" />
                    <C Remove="c1;c2" />
                    <A Include="a1" />
                    <Z Include="z3" />
                    <Z Update="z2">
                      <U>updated</U>
                    </Z>
                  </ItemGroup>
                </Project>
                """;

            string singleTypeContent = """
                <Project>
                  <ItemGroup>
                    <Only Include="x1;x2" />
                  </ItemGroup>
                </Project>
                """;

            string emptyContent = "<Project />";

            (string Type, string Include)[] expectedTrueByBucket =
            [
                ("Z", "z1"),
                ("Z", "z2"),
                ("Z", "shared"),
                ("Z", "z3"),
                ("B", "b1"),
                ("B", "shared"),
                ("B", "b2"),
                ("A", "a1"),
            ];

            (string Type, string Include)[] expectedIgnoringConditionByBucket =
            [
                ("Z", "z1"),
                ("Z", "z2"),
                ("Z", "shared"),
                ("Z", "z3"),
                ("B", "b1"),
                ("B", "shared"),
                ("B", "b2"),
                ("D", "d1"),
                ("A", "a1"),
            ];

            (string Type, string Include)[] expectedAllEvaluatedOrder =
            [
                ("Z", "z1"),
                ("Z", "z2"),
                ("B", "b1"),
                ("B", "shared"),
                ("Z", "shared"),
                ("B", "b2"),
                ("A", "a1"),
                ("Z", "z3"),
            ];

            using TestEnvironment env = TestEnvironment.Create();
            TransientTestProjectWithFiles multiFiles = env.CreateTestProjectWithFiles(multiTypeContent);
            TransientTestProjectWithFiles singleFiles = env.CreateTestProjectWithFiles(singleTypeContent);
            TransientTestProjectWithFiles emptyFiles = env.CreateTestProjectWithFiles(emptyContent);

            if (projectInstance)
            {
                ProjectInstance multi = ProjectInstance.FromFile(multiFiles.ProjectFile, new ProjectOptions());
                multi.Items.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe(expectedTrueByBucket);
                multi.GetItems("Z").Single(i => i.EvaluatedInclude == "z2").GetMetadataValue("U").ShouldBe("updated");

                ProjectInstance single = ProjectInstance.FromFile(singleFiles.ProjectFile, new ProjectOptions());
                single.Items.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe([("Only", "x1"), ("Only", "x2")]);

                ProjectInstance empty = ProjectInstance.FromFile(emptyFiles.ProjectFile, new ProjectOptions());
                empty.Items.ShouldBeEmpty();
            }
            else
            {
                using ProjectCollection projectCollection = new ProjectCollection();
                Project multi = new Project(multiFiles.ProjectFile, null, null, projectCollection);
                multi.Items.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe(expectedTrueByBucket);
                multi.ItemsIgnoringCondition.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe(expectedIgnoringConditionByBucket);
                multi.AllEvaluatedItems.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe(expectedAllEvaluatedOrder);
                multi.GetItemsByEvaluatedInclude("shared").Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe([("B", "shared"), ("Z", "shared")]);
                multi.GetItems("Z").Single(i => i.EvaluatedInclude == "z2").GetMetadataValue("U").ShouldBe("updated");

                Project single = new Project(singleFiles.ProjectFile, null, null, projectCollection);
                single.Items.Select(i => (i.ItemType, i.EvaluatedInclude)).ShouldBe([("Only", "x1"), ("Only", "x2")]);

                Project empty = new Project(emptyFiles.ProjectFile, null, null, projectCollection);
                empty.Items.ShouldBeEmpty();
                empty.ItemsIgnoringCondition.ShouldBeEmpty();
            }
        }
    }
}
