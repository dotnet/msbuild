// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Engine.UnitTests;
using Microsoft.Build.Engine.UnitTests.Evaluation;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;
using Microsoft.Build.Utilities;
using Microsoft.Win32;
using Shouldly;
using Xunit;
using Xunit.NetCore.Extensions;
using InvalidProjectFileException = Microsoft.Build.Exceptions.InvalidProjectFileException;
using ProjectHelpers = Microsoft.Build.UnitTests.BackEnd.ProjectHelpers;
using ProjectItemInstanceFactory = Microsoft.Build.Execution.ProjectItemInstance.TaskItem.ProjectItemInstanceFactory;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;

#nullable disable

namespace Microsoft.Build.UnitTests.Evaluation
{
    public class Expander_Tests
    {
        private readonly ITestOutputHelper _output;
        private string _dateToParse = new DateTime(2010, 12, 25).ToString(CultureInfo.CurrentCulture);
        private static readonly string s_rootPathPrefix = NativeMethodsShared.IsWindows ? "C:\\" : Path.VolumeSeparatorChar.ToString();

        public Expander_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void ExpandAllIntoTaskItems0()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            IList<TaskItem> itemsOut = expander.ExpandIntoTaskItemsLeaveEscaped("", ExpanderOptions.ExpandProperties, null);

            ObjectModelHelpers.AssertItemsMatch("", GetTaskArrayFromItemList(itemsOut));
        }

        [Fact]
        public void ExpandAllIntoTaskItems1()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            IList<TaskItem> itemsOut = expander.ExpandIntoTaskItemsLeaveEscaped("foo", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            ObjectModelHelpers.AssertItemsMatch(@"foo", GetTaskArrayFromItemList(itemsOut));
        }

        [Fact]
        public void ExpandAllIntoTaskItems2()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            IList<TaskItem> itemsOut = expander.ExpandIntoTaskItemsLeaveEscaped("foo;bar", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            ObjectModelHelpers.AssertItemsMatch(@"
                foo
                bar
                ", GetTaskArrayFromItemList(itemsOut));
        }

        [Fact]
        public void ExpandAllIntoTaskItems3()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            List<ProjectItemInstance> ig = new List<ProjectItemInstance>();
            ig.Add(new ProjectItemInstance(project, "Compile", "foo.cs", project.FullPath));
            ig.Add(new ProjectItemInstance(project, "Compile", "bar.cs", project.FullPath));

            List<ProjectItemInstance> ig2 = new List<ProjectItemInstance>();
            ig2.Add(new ProjectItemInstance(project, "Resource", "bing.resx", project.FullPath));

            ItemDictionary<ProjectItemInstance> itemsByType = new ItemDictionary<ProjectItemInstance>();
            itemsByType.ImportItems(ig);
            itemsByType.ImportItems(ig2);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                pg,
                itemsByType,
                FileSystems.Default,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)));

            IList<TaskItem> itemsOut = expander.ExpandIntoTaskItemsLeaveEscaped("foo;bar;@(compile);@(resource)", ExpanderOptions.ExpandPropertiesAndItems, MockElementLocation.Instance);

            ObjectModelHelpers.AssertItemsMatch(@"
                foo
                bar
                foo.cs
                bar.cs
                bing.resx
                ", GetTaskArrayFromItemList(itemsOut));
        }

        [Fact]
        public void ExpandAllIntoTaskItems4()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("a", "aaa"));
            pg.Set(ProjectPropertyInstance.Create("b", "bbb"));
            pg.Set(ProjectPropertyInstance.Create("c", "cc;dd"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            IList<TaskItem> itemsOut = expander.ExpandIntoTaskItemsLeaveEscaped("foo$(a);$(b);$(c)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            ObjectModelHelpers.AssertItemsMatch(@"
                fooaaa
                bbb
                cc
                dd
                ", GetTaskArrayFromItemList(itemsOut));
        }

        /// <summary>
        /// Expand property expressions into ProjectPropertyInstance items
        /// </summary>
        [Fact]
        public void ExpandPropertiesIntoProjectPropertyInstances()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("a", "aaa"));
            pg.Set(ProjectPropertyInstance.Create("b", "bbb"));
            pg.Set(ProjectPropertyInstance.Create("c", "cc;dd"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");
            IList<ProjectItemInstance> itemsOut = expander.ExpandIntoItemsLeaveEscaped("foo$(a);$(b);$(c);$(d", itemFactory, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(5, itemsOut.Count);
        }

        /// <summary>
        /// Expand property expressions into ProjectPropertyInstance items
        /// </summary>
        [Fact]
        public void ExpandEmptyPropertyExpressionToEmpty()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$()", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal(String.Empty, result);
        }

        /// <summary>
        /// Expand an item vector into items of the specified type
        /// </summary>
        [Fact]
        public void ExpandItemVectorsIntoProjectItemInstancesSpecifyingItemType()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "j");

            IList<ProjectItemInstance> items = expander.ExpandIntoItemsLeaveEscaped("@(i)", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(2, items.Count);
            Assert.Equal("j", items[0].ItemType);
            Assert.Equal("j", items[1].ItemType);
            Assert.Equal("i0", items[0].EvaluatedInclude);
            Assert.Equal("i1", items[1].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item vector into items of the type of the item vector
        /// </summary>
        [Fact]
        public void ExpandItemVectorsIntoProjectItemInstancesWithoutSpecifyingItemType()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project);

            IList<ProjectItemInstance> items = expander.ExpandIntoItemsLeaveEscaped("@(i)", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(2, items.Count);
            Assert.Equal("i", items[0].ItemType);
            Assert.Equal("i", items[1].ItemType);
            Assert.Equal("i0", items[0].EvaluatedInclude);
            Assert.Equal("i1", items[1].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item vector function AnyHaveMetadataValue
        /// </summary>
        [Fact]
        public void ExpandItemVectorFunctionsAnyHaveMetadataValue()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->AnyHaveMetadataValue('Even', 'true'))", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Single(itemsTrue);
            Assert.Equal("i", itemsTrue[0].ItemType);
            Assert.Equal("true", itemsTrue[0].EvaluatedInclude);

            IList<ProjectItemInstance> itemsFalse = expander.ExpandIntoItemsLeaveEscaped("@(i->AnyHaveMetadataValue('Even', 'goop'))", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Single(itemsFalse);
            Assert.Equal("i", itemsFalse[0].ItemType);
            Assert.Equal("false", itemsFalse[0].EvaluatedInclude);
        }

        [Fact]
        public void ExpandEmptyItemVectorFunctionWithAnyHaveMetadataValue()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateItemFunctionExpander();
            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsEmpty = expander.ExpandIntoItemsLeaveEscaped("@(unsetItem->AnyHaveMetadataValue('Metadatum', 'value'))", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);
            ProjectItemInstance pii = itemsEmpty.ShouldHaveSingleItem<ProjectItemInstance>();
            pii.EvaluatedInclude.ShouldBe("false");
        }

        [Theory]
        [InlineData("@(unsetItem)", false)]
        [InlineData("@(unsetItem->Distinct())", true)]
        public void EmptyItemVectorReportsWhetherExpressionIsTransform(string expression, bool expected)
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateItemFunctionExpander();
            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> items = expander.ExpandSingleItemVectorExpressionIntoItems(
                expression,
                itemFactory,
                ExpanderOptions.ExpandItems,
                includeNullItems: false,
                out bool isTransformExpression,
                MockElementLocation.Instance);

            items.ShouldBeEmpty();
            isTransformExpression.ShouldBe(expected);
        }

        /// <summary>
        /// Expand an item vector function Metadata()->DirectoryName()->Distinct()
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsGetDirectoryNameOfMetadataValueDistinct()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta0')->DirectoryName()->Distinct())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Single(itemsTrue);
            Assert.Equal("i", itemsTrue[0].ItemType);
            Assert.Equal(Path.Combine(s_rootPathPrefix, "firstdirectory", "seconddirectory"), itemsTrue[0].EvaluatedInclude);

            IList<ProjectItemInstance> itemsDir = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta9')->DirectoryName()->Distinct())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Single(itemsDir);
            Assert.Equal("i", itemsDir[0].ItemType);
            Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), @"seconddirectory"), itemsDir[0].EvaluatedInclude);
        }

        /// <summary>
        /// /// Expand an item vector function that is an itemspec modifier
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsItemSpecModifier()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta0')->Directory())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(Path.Combine("firstdirectory", "seconddirectory") + Path.DirectorySeparatorChar, itemsTrue[5].EvaluatedInclude);

            itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta0')->Filename())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(@"file0", itemsTrue[5].EvaluatedInclude);

            itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta0')->Extension())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(@".ext", itemsTrue[5].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item expression (that isn't a real expression) but includes a property reference nested within a metadata reference
        /// </summary>
        [Fact]
        public void ExpandItemVectorFunctionsInvalid1()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped("[@(type-&gt;'%($(a)), '%'')]", ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            Assert.Equal(@"[@(type-&gt;'%(filename), '%'')]", result);
        }

        /// <summary>
        /// Expand an item expression (that isn't a real expression) but includes a metadata reference that till needs to be expanded
        /// </summary>
        [Fact]
        public void ExpandItemVectorFunctionsInvalid2()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped("[@(i->'%(Meta9))']", ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            Assert.Equal(@"[@(i->')']", result);
        }

        /// <summary>
        /// Expand an item vector function that is chained into a string
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsChained1()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped("@(i->'%(Meta0)'->'%(Directory)'->Distinct())", ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(Path.Combine("firstdirectory", "seconddirectory") + Path.DirectorySeparatorChar, result);
        }

        /// <summary>
        /// Expand an item vector function that is chained and has constants into a string
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsChained2()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped("[@(i->'%(Meta0)'->'%(Directory)'->Distinct())]", ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(@"[firstdirectory\seconddirectory\]", result);
        }

        /// <summary>
        /// Expand an item vector function that is chained and has constants into a string
        /// </summary>
        [Fact]
        public void ExpandItemVectorFunctionsChained3()
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped("@(i->'%(MetaBlank)'->'%(Directory)'->Distinct())", ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(@"", result);
        }

        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsChainedProject1()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
<Project ToolsVersion=`msbuilddefaulttoolsversion`>

    <ItemGroup>
        <Compile Include=`a.cpp`>
            <SomeMeta>C:\Value1\file1.txt</SomeMeta>
            <A>||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||</A>
            <B>##</B>
        </Compile>
        <Compile Include=`b.cpp`>
            <SomeMeta>C:\Value2\file2.txt</SomeMeta>
            <A>||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||</A>
            <B>##</B>
        </Compile>
        <Compile Include=`c.cpp`>
            <SomeMeta>C:\Value2\file3.txt</SomeMeta>
            <A>||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||</A>
            <B>##</B>
        </Compile>
        <Compile Include=`c.cpp`>
            <SomeMeta>C:\Value2\file3.txt</SomeMeta>
            <A>||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||</A>
            <B>##</B>
        </Compile>
    </ItemGroup>

    <Target Name=`Build`>
        <Message Text=`DirChain0: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct())`/>
        <Message Text=`DirChain1: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct(), '%(A)')`/>
        <Message Text=`DirChain2: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct(), '%(A)%(B)')`/>
        <Message Text=`DirChain3: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct(), '%(A)$%(B)')`/>
        <Message Text=`DirChain4: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct(), '$%(A)$%(B)')`/>
        <Message Text=`DirChain5: @(Compile->'%(SomeMeta)'->'%(Directory)'->Distinct(), '$%(A)$%(B)$')`/>
    </Target>
</Project>
                ");

            logger.AssertLogContains(@"DirChain0: Value1\;Value2\");
            logger.AssertLogContains(@"DirChain1: Value1\||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||Value2\");
            logger.AssertLogContains(@"DirChain2: Value1\||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||##Value2\");
            logger.AssertLogContains(@"DirChain3: Value1\||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||$##Value2\");
            logger.AssertLogContains(@"DirChain4: Value1\$||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||$##Value2\");
            logger.AssertLogContains(@"DirChain5: Value1\$||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||$##$Value2\");
        }

        /// <summary>
        /// Test that chained item functions work with whitespace before the second arrow operator
        /// </summary>
        [Fact]
        public void ItemFunctionChainingWithWhitespaceBeforeArrow()
        {
            string content = @"
 <Project>
    <ItemGroup>
        <I Include=`A`>
            <M>F</M>
        </I>
        <I Include=`B`>
            <M>T</M>
        </I>
        <I Include=`C`>
            <M>T</M>
        </I>
        <!-- Test with space before second arrow -->
        <Test1 Include=`@(I -> WithMetadataValue('M', 'T') -> WithMetadataValue('M', 'T'))` />
        <!-- Test without space before second arrow -->
        <Test2 Include=`@(I -> WithMetadataValue('M', 'T')-> WithMetadataValue('M', 'T'))` />
    </ItemGroup>

    <Target Name=`Build`>
        <Message Text=`Test1: [@(Test1)]` />
        <Message Text=`Test2: [@(Test2)]` />
    </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            // Both should produce the same result: B and C
            log.AssertLogContains("Test1: [B;C]");
            log.AssertLogContains("Test2: [B;C]");
        }

        [Fact]
        public void ExpandItemVectorFunctionsCount1()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
                <J Include=`;`/>
            </ItemGroup>

            <Message Text=`[@(I->Count())][@(J->Count())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogContains("[2][0]");
        }

        [Fact]
        public void ExpandItemVectorFunctionsCount2()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
                <J Include=`;`/>
                <K Include=`@(I->Count());@(J->Count())`/>
            </ItemGroup>

            <Message Text=`@(K)` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogContains("2;0");
        }

        [Fact]
        public void ExpandItemVectorFunctionsCountOperatingOnEmptyResult1()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
                <J Include=`;`/>
            </ItemGroup>

            <Message Text=`[@(I->Metadata('foo')->Count())][@(J->Metadata('foo')->Count())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogContains("[0][0]");
        }

        [Fact]
        public void ExpandItemVectorFunctionsCountOperatingOnEmptyResult2()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
                <J Include=`;`/>
                <K Include=`@(I->Metadata('foo')->Count());@(J->Metadata('foo')->Count())`/>
            </ItemGroup>

            <Message Text=`@(K)` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogContains("0;0");
        }

        [Fact]
        public void ExpandItemVectorFunctionsBuiltIn1()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
            </ItemGroup>

            <Message Text=`[@(I->FullPath())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            var current = Directory.GetCurrentDirectory();
            log.AssertLogContains(String.Format(@"[{0}foo;{0}bar]", current + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void ExpandItemVectorFunctionsBuiltIn2()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar`/>
            </ItemGroup>

            <Message Text=`[@(I->FullPath()->Distinct())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            var current = Directory.GetCurrentDirectory();
            log.AssertLogContains(String.Format(@"[{0}foo;{0}bar]", current + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void ExpandItemVectorFunctionsBuiltIn3()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar;foo;bar;foo`/>
            </ItemGroup>

            <Message Text=`[@(I->FullPath()->Distinct())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            var current = Directory.GetCurrentDirectory();
            log.AssertLogContains(String.Format(@"[{0}foo;{0}bar]", current + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void ExpandItemVectorFunctionsBuiltIn4()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`foo;bar;foo;bar;foo`/>
            </ItemGroup>

            <Message Text=`[@(I->Identity()->Distinct())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogContains("[foo;bar]");
        }

        [LongPathSupportDisabledFact(fullFrameworkOnly: true, additionalMessage: "https://github.com/dotnet/msbuild/issues/4363")]
        public void ExpandItemVectorFunctionsBuiltIn_PathTooLongError()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`fooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooooo`/>
            </ItemGroup>

            <Message Text=`[@(I->FullPath())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectFailure(content, false /* no crashes */);
            log.AssertLogContains("MSB4198");
        }

        [WindowsFullFrameworkOnlyFact(additionalMessage: ".NET Core 2.1+ no longer validates paths: https://github.com/dotnet/corefx/issues/27779#issuecomment-371253486. Cannot have invalid characters in file name on Unix.")]
        public void ExpandItemVectorFunctionsBuiltIn_InvalidCharsError()
        {
            string content = @"
 <Project DefaultTargets=`t`>

        <Target Name=`t`>
            <ItemGroup>
                <I Include=`aaa|||bbb\ccc.txt`/>
            </ItemGroup>

            <Message Text=`[@(I->Directory())]` />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectFailure(content, false /* no crashes */);
            log.AssertLogContains("MSB4198");
        }

        /// <summary>
        /// /// Expand an item vector function that is an itemspec modifier
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsItemSpecModifier2()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->'%(Meta0)'->'%(Directory)')", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(Path.Combine("firstdirectory", "seconddirectory") + Path.DirectorySeparatorChar, itemsTrue[5].EvaluatedInclude);

            itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->'%(Meta0)'->'%(Filename)')", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(@"file0", itemsTrue[5].EvaluatedInclude);

            itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->'%(Meta0)'->'%(Extension)'->Distinct())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Single(itemsTrue);
            Assert.Equal("i", itemsTrue[0].ItemType);
            Assert.Equal(@".ext", itemsTrue[0].EvaluatedInclude);

            itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->'%(Meta0)'->'%(Filename)'->Substring($(Val)))", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(@"le0", itemsTrue[5].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item vector function Metadata()->DirectoryName()
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsGetDirectoryNameOfMetadataValue()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> itemsTrue = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta0')->DirectoryName())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, itemsTrue.Count);
            Assert.Equal("i", itemsTrue[5].ItemType);
            Assert.Equal(Path.Combine(s_rootPathPrefix, "firstdirectory", "seconddirectory"), itemsTrue[5].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item vector function Metadata() that contains semi-colon delimited sub-items
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void ExpandItemVectorFunctionsMetadataValueMultiItem()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> items = expander.ExpandIntoItemsLeaveEscaped("@(i->Metadata('Meta10')->DirectoryName())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(20, items.Count);
            Assert.Equal("i", items[5].ItemType);
            Assert.Equal("i", items[6].ItemType);
            Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), @"secondd;rectory"), items[5].EvaluatedInclude);
            Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), @"someo;herplace"), items[6].EvaluatedInclude);
        }

        /// <summary>
        /// Expand an item vector function Items->ClearMetadata()
        /// </summary>
        [Fact]
        public void ExpandItemVectorFunctionsClearMetadata()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            ProjectItemInstanceFactory itemFactory = new ProjectItemInstanceFactory(project, "i");

            IList<ProjectItemInstance> items = expander.ExpandIntoItemsLeaveEscaped("@(i->ClearMetadata())", itemFactory, ExpanderOptions.ExpandItems, MockElementLocation.Instance);

            Assert.Equal(10, items.Count);
            Assert.Equal("i", items[5].ItemType);
            Assert.Empty(items[5].Metadata);
        }

        /// <summary>
        /// Creates an expander populated with some ProjectPropertyInstances and ProjectPropertyItems.
        /// </summary>
        /// <returns></returns>
        private Expander<ProjectPropertyInstance, ProjectItemInstance> CreateItemFunctionExpander()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("p", "v0"));
            pg.Set(ProjectPropertyInstance.Create("p", "v1"));
            pg.Set(ProjectPropertyInstance.Create("Val", "2"));
            pg.Set(ProjectPropertyInstance.Create("a", "filename"));

            ItemDictionary<ProjectItemInstance> ig = new ItemDictionary<ProjectItemInstance>();

            for (int n = 0; n < 10; n++)
            {
                ProjectItemInstance pi = new ProjectItemInstance(project, "i", "i" + n.ToString(), project.FullPath);
                for (int m = 0; m < 5; m++)
                {
                    pi.SetMetadata("Meta" + m.ToString(), Path.Combine(s_rootPathPrefix, "firstdirectory", "seconddirectory", "file") + m.ToString() + ".ext");
                }
                pi.SetMetadata("Meta9", Path.Combine("seconddirectory", "file.ext"));
                pi.SetMetadata("Meta10", String.Format(";{0};{1};", Path.Combine("someo%3bherplace", "foo.txt"), Path.Combine("secondd%3brectory", "file.ext")));
                pi.SetMetadata("MetaBlank", @"");

                if (n % 2 > 0)
                {
                    pi.SetMetadata("Even", "true");
                    pi.SetMetadata("Odd", "false");
                }
                else
                {
                    pi.SetMetadata("Even", "false");
                    pi.SetMetadata("Odd", "true");
                }
                ig.Add(pi);
            }

            Dictionary<string, string> itemMetadataTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            itemMetadataTable["Culture"] = "abc%253bdef;$(Gee_Aych_Ayee)";
            itemMetadataTable["Language"] = "english";
            IMetadataTable itemMetadata = new StringMetadataTable(itemMetadataTable);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, ig, itemMetadata, FileSystems.Default);

            return expander;
        }

        /// <summary>
        /// Creates an expander populated with some ProjectPropertyInstances and ProjectPropertyItems.
        /// </summary>
        /// <returns></returns>
        private Expander<ProjectPropertyInstance, ProjectItemInstance> CreateExpander()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("p", "v0"));
            pg.Set(ProjectPropertyInstance.Create("p", "v1"));

            ItemDictionary<ProjectItemInstance> ig = new ItemDictionary<ProjectItemInstance>();
            ProjectItemInstance i0 = new ProjectItemInstance(project, "i", "i0", project.FullPath);
            ProjectItemInstance i1 = new ProjectItemInstance(project, "i", "i1", project.FullPath);
            ig.Add(i0);
            ig.Add(i1);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                pg,
                ig,
                FileSystems.Default,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)));

            return expander;
        }

        /// <summary>
        /// Regression test for bug when there are literally zero items declared
        /// in the project, we should continue to expand item list references to empty-string
        /// rather than not expand them at all.
        /// </summary>
        [Fact]
        public void ZeroItemsInProjectExpandsToEmpty()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project ToolsVersion=`msbuilddefaulttoolsversion`>

                    <Target Name=`Build` Condition=`'@(foo)'!=''` >
                        <Message Text=`This target should NOT run.`/>
                    </Target>

                </Project>
                ");

            logger.AssertLogDoesntContain("This target should NOT run.");

            logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project ToolsVersion=`msbuilddefaulttoolsversion`>

                    <ItemGroup>
                        <foo Include=`abc` Condition=` '@(foo)' == '' ` />
                    </ItemGroup>

                    <Target Name=`Build`>
                        <Message Text=`Item list foo contains @(foo)`/>
                    </Target>

                </Project>
                ");

            logger.AssertLogContains("Item list foo contains abc");
        }

        [Fact]
        public void ItemIncludeContainsMultipleItemReferences()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project DefaultTarget=`ShowProps` ToolsVersion=`msbuilddefaulttoolsversion` >
                    <PropertyGroup>
                        <OutputType>Library</OutputType>
                    </PropertyGroup>
                    <ItemGroup>
                        <CFiles Include=`foo.c;bar.c`/>
                        <ObjFiles Include=`@(CFiles->'%(filename).obj')`/>
                        <ObjFiles Include=`@(CPPFiles->'%(filename).obj')`/>
                        <CleanFiles Condition=`'$(OutputType)'=='Library'` Include=`@(ObjFiles);@(TargetLib)`/>
                    </ItemGroup>
                    <Target Name=`ShowProps`>
                        <Message Text=`Property OutputType=$(OutputType)`/>
                        <Message Text=`Item ObjFiles=@(ObjFiles)`/>
                        <Message Text=`Item CleanFiles=@(CleanFiles)`/>
                    </Target>
                </Project>
                ");

            logger.AssertLogContains("Property OutputType=Library");
            logger.AssertLogContains("Item ObjFiles=foo.obj;bar.obj");
            logger.AssertLogContains("Item CleanFiles=foo.obj;bar.obj");
        }

        /// <summary>
        /// Bad path with illegal windows chars when getting metadata through ->Metadata function
        /// </summary>
        [WindowsFullFrameworkOnlyFact(additionalMessage: ".NET Core 2.1+ no longer validates paths: https://github.com/dotnet/corefx/issues/27779#issuecomment-371253486.")]
        public void InvalidPathAndMetadataItemFunctionInvalidWindowsPathChars()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='" + ":|?*" + @"'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->Metadata('FullPath'))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        /// <summary>
        /// Asking for blank metadata
        /// </summary>
        [Fact]
        public void InvalidMetadataName()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='x'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->Metadata(''))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        /// <summary>
        /// Bad path with illegal windows chars when getting metadata through ->WithMetadataValue function
        /// </summary>
        [WindowsFullFrameworkOnlyFact(additionalMessage: ".NET Core 2.1+ no longer validates paths: https://github.com/dotnet/corefx/issues/27779#issuecomment-371253486.")]
        public void InvalidPathAndMetadataItemFunctionInvalidWindowsPathChars2()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='" + ":|?*" + @"'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->WithMetadataValue('FullPath', 'x'))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        /// <summary>
        /// Asking for blank metadata with ->WithMetadataValue
        /// </summary>
        [Fact]
        public void InvalidMetadataName2()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='x'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->WithMetadataValue('', 'x'))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        /// <summary>
        /// Bad path with illegal windows chars when getting metadata through ->AnyHaveMetadataValue function
        /// </summary>
        [WindowsFullFrameworkOnlyFact(additionalMessage: ".NET Core 2.1+ no longer validates paths: https://github.com/dotnet/corefx/issues/27779#issuecomment-371253486.")]
        public void InvalidPathAndMetadataItemInvalidWindowsPathChars3()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='" + ":|?*" + @"'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->AnyHaveMetadataValue('FullPath', 'x'))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        [WindowsFullFrameworkOnlyFact(additionalMessage: ".NET Core 2.1+ no longer validates paths: https://github.com/dotnet/corefx/issues/27779#issuecomment-371253486.")]
        public void InvalidPathInDirectMetadata()
        {
            var logger = Helpers.BuildProjectContentUsingBuildManagerExpectResult(
                @"<Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include=':|?*'>
                            <m>%(FullPath)</m>
                        </x>
                    </ItemGroup>
                </Project>",
                BuildResultCode.Failure);

            logger.AssertLogContains("MSB4248");
        }

        [LongPathSupportDisabledFact(fullFrameworkOnly: true, additionalMessage: "new enough dotnet.exe transparently opts into long paths")]
        public void PathTooLongInDirectMetadata()
        {
            var logger = Helpers.BuildProjectContentUsingBuildManagerExpectResult(
                @"<Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='" + new string('x', 250) + @"'>
                            <m>%(FullPath)</m>
                        </x>
                    </ItemGroup>
                </Project>",
                BuildResultCode.Failure);

            logger.AssertLogContains("MSB4248");
        }

        /// <summary>
        /// Asking for blank metadata with ->AnyHaveMetadataValue
        /// </summary>
        [Fact]
        public void InvalidMetadataName3()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <ItemGroup>
                        <x Include='x'/>
                    </ItemGroup>
                    <Target Name='Build'>
                        <Message Text=""@(x->AnyHaveMetadataValue('', 'x'))"" />
                    </Target>
                </Project>", false);

            logger.AssertLogContains("MSB4023");
        }

        /// <summary>
        /// Filter by metadata presence
        /// </summary>
        [Fact]
        public void HasMetadata()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
<Project ToolsVersion=""msbuilddefaulttoolsversion"">

  <ItemGroup>
    <_Item Include=""One"">
      <A>aa</A>
      <B>bb</B>
      <C>cc</C>
    </_Item>
    <_Item Include=""Two"">
      <B>bb</B>
      <C>cc</C>
    </_Item>
    <_Item Include=""Three"">
      <A>aa</A>
      <C>cc</C>
    </_Item>
    <_Item Include=""Four"">
      <A>aa</A>
      <B>bb</B>
      <C>cc</C>
    </_Item>
    <_Item Include=""Five"">
      <A></A>
    </_Item>
  </ItemGroup>

  <Target Name=""AfterBuild"">
    <Message Text=""[@(_Item->HasMetadata('a'), '|')]""/>
  </Target>


</Project>");

            logger.AssertLogContains("[One|Three|Four]");
        }


        /// <summary>
        /// Filter items by WithoutMetadataValue function
        /// </summary>
        [Fact]
        public void WithoutMetadataValue()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess("""
                <Project>
                    <ItemGroup>
                            <_Item Include="One">
                                <A>true</A>
                            </_Item>
                            <_Item Include="Two">
                                <A>false</A>
                            </_Item>
                            <_Item Include="Three">
                                <A></A>
                            </_Item>
                            <_Item Include="Four">
                                <B></B>
                            </_Item>
                    </ItemGroup>
                    <Target Name="AfterBuild">
                        <Message Text="[@(_Item->WithoutMetadataValue('a', 'true'),'|')]"/>
                    </Target>
                </Project>
                """);

            logger.AssertLogContains("[Two|Three|Four]");
        }
        [Fact]
        public void DirectItemMetadataReferenceShouldBeCaseInsensitive()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project>
                  <ItemGroup>
                    <Foo Include=`Foo`>
                      <SENSITIVE>X</SENSITIVE>
                    </Foo>
                  </ItemGroup>
                  <Target Name=`Build`>
                    <Message Importance=`high` Text=`QualifiedNotMatchCase %(Foo.FileName)=%(Foo.sensitive)`/>
                    <Message Importance=`high` Text=`QualifiedMatchCase %(Foo.FileName)=%(Foo.SENSITIVE)`/>

                    <Message Importance=`high` Text=`UnqualifiedNotMatchCase %(Foo.FileName)=%(sensitive)`/>
                    <Message Importance=`high` Text=`UnqualifiedMatchCase %(Foo.FileName)=%(SENSITIVE)`/>
                  </Target>
                </Project>
                ");

            logger.AssertLogContains("QualifiedNotMatchCase Foo=X");
            logger.AssertLogContains("QualifiedMatchCase Foo=X");
            logger.AssertLogContains("UnqualifiedNotMatchCase Foo=X");
            logger.AssertLogContains("UnqualifiedMatchCase Foo=X");
        }

        [Fact]
        public void ItemDefinitionGroupMetadataReferenceShouldBeCaseInsensitive()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project>
                  <ItemDefinitionGroup>
                    <Foo>
                        <SENSITIVE>X</SENSITIVE>
                    </Foo>
                  </ItemDefinitionGroup>
                  <ItemGroup>
                    <Foo Include=`Foo`/>
                  </ItemGroup>
                  <Target Name=`Build`>
                    <Message Importance=`high` Text=`QualifiedNotMatchCase %(Foo.FileName)=%(Foo.sensitive)`/>
                    <Message Importance=`high` Text=`QualifiedMatchCase %(Foo.FileName)=%(Foo.SENSITIVE)`/>

                    <Message Importance=`high` Text=`UnqualifiedNotMatchCase %(Foo.FileName)=%(sensitive)`/>
                    <Message Importance=`high` Text=`UnqualifiedMatchCase %(Foo.FileName)=%(SENSITIVE)`/>
                  </Target>
                </Project>
                ");

            logger.AssertLogContains("QualifiedNotMatchCase Foo=X");
            logger.AssertLogContains("QualifiedMatchCase Foo=X");
            logger.AssertLogContains("UnqualifiedNotMatchCase Foo=X");
            logger.AssertLogContains("UnqualifiedMatchCase Foo=X");
        }

        [Fact]
        public void WellKnownMetadataReferenceShouldBeCaseInsensitive()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
                <Project>
                  <ItemGroup>
                    <Foo Include=`Foo`/>
                  </ItemGroup>
                  <Target Name=`Build`>
                    <Message Importance=`high` Text=`QualifiedNotMatchCase %(Foo.Identity)=%(Foo.FILENAME)`/>
                    <Message Importance=`high` Text=`QualifiedMatchCase %(Foo.Identity)=%(Foo.FileName)`/>

                    <Message Importance=`high` Text=`UnqualifiedNotMatchCase %(Foo.Identity)=%(FILENAME)`/>
                    <Message Importance=`high` Text=`UnqualifiedMatchCase %(Foo.Identity)=%(FileName)`/>
                  </Target>
                </Project>
                ");

            logger.AssertLogContains("QualifiedNotMatchCase Foo=Foo");
            logger.AssertLogContains("QualifiedMatchCase Foo=Foo");
            logger.AssertLogContains("UnqualifiedNotMatchCase Foo=Foo");
            logger.AssertLogContains("UnqualifiedMatchCase Foo=Foo");
        }

        /// <summary>
        /// Verify when there is an error due to an attempt to use a static method that we report the method name
        /// </summary>
        [Fact]
        public void StaticMethodErrorMessageHaveMethodName()
        {
            try
            {
                Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <PropertyGroup>
                        <Function>$([System.IO.Path]::Combine(null,''))</Function>
                    </PropertyGroup>
                    <Target Name='Build'>
                        <Message Text='[ $(Function) ]' />
                    </Target>
                </Project>", false);
            }
            catch (Microsoft.Build.Exceptions.InvalidProjectFileException e)
            {
                Assert.NotEqual(-1, e.Message.IndexOf("[System.IO.Path]::Combine(null, '')", StringComparison.OrdinalIgnoreCase));
                return;
            }

            Assert.Fail();
        }

        /// <summary>
        /// Verify when there is an error due to an attempt to use a static method that we report the method name
        /// </summary>
        [Fact]
        public void StaticMethodErrorMessageHaveMethodName1()
        {
            try
            {
                Helpers.BuildProjectWithNewOMExpectFailure(@"
                <Project DefaultTargets='Build'>
                    <PropertyGroup>
                        <Function>$(System.IO.Path::Combine('a','b'))</Function>
                    </PropertyGroup>
                    <Target Name='Build'>
                        <Message Text='[ $(Function) ]' />
                    </Target>
                </Project>", false);
            }
            catch (Microsoft.Build.Exceptions.InvalidProjectFileException e)
            {
                Assert.NotEqual(-1, e.Message.IndexOf("System.IO.Path::Combine('a','b')", StringComparison.OrdinalIgnoreCase));
                return;
            }

            Assert.Fail();
        }

        [Fact]
        public void StaticMethodWithThrowawayParameterSupported()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
<Project>
  <PropertyGroup>
    <MyProperty>Value is $([System.Int32]::TryParse(""3"", out _))</MyProperty>
  </PropertyGroup>
  <Target Name='Build'>
    <Message Text='$(MyProperty)' />
  </Target>
</Project>");

            logger.FullLog.ShouldContain("Value is True");
        }

        [Fact]
        public void StaticMethodWithThrowawayParameterSupported2()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
<Project>
  <PropertyGroup>
    <MyProperty>Value is $([System.Int32]::TryParse(""notANumber"", out _))</MyProperty>
  </PropertyGroup>
  <Target Name='Build'>
    <Message Text='$(MyProperty)' />
  </Target>
</Project>");

            logger.FullLog.ShouldContain("Value is False");
        }

        [Fact]
        public void StaticMethodWithUnderscoreNotConfusedWithThrowaway()
        {
            MockLogger logger = Helpers.BuildProjectWithNewOMExpectSuccess(@"
<Project>
  <PropertyGroup>
    <MyProperty>Value is $([System.String]::Join('_', 'asdf', 'jkl'))</MyProperty>
  </PropertyGroup>
  <Target Name='Build'>
    <Message Text='$(MyProperty)' />
  </Target>
</Project>");

            logger.FullLog.ShouldContain("Value is asdf_jkl");
        }

        /// <summary>
        /// Creates a set of complicated item metadata and properties, and items to exercise
        /// the Expander class.  The data here contains escaped characters, metadata that
        /// references properties, properties that reference items, and other complex scenarios.
        /// </summary>
        /// <param name="pg"></param>
        /// <param name="primaryItemsByName"></param>
        /// <param name="secondaryItemsByName"></param>
        /// <param name="itemMetadata"></param>
        private void CreateComplexPropertiesItemsMetadata(
            out Lookup readOnlyLookup,
            out StringMetadataTable itemMetadata)
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            Dictionary<string, string> itemMetadataTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            itemMetadataTable["Culture"] = "abc%253bdef;$(Gee_Aych_Ayee)";
            itemMetadataTable["Language"] = "english";
            itemMetadata = new StringMetadataTable(itemMetadataTable);

            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Gee_Aych_Ayee", "ghi"));
            pg.Set(ProjectPropertyInstance.Create("OutputPath", @"\jk ; l\mno%253bpqr\stu"));
            pg.Set(ProjectPropertyInstance.Create("TargetPath", "@(IntermediateAssembly->'%(RelativeDir)')"));

            List<ProjectItemInstance> intermediateAssemblyItemGroup = new List<ProjectItemInstance>();
            ProjectItemInstance i1 = new ProjectItemInstance(project, "IntermediateAssembly",
                NativeMethodsShared.IsWindows ? @"subdir1\engine.dll" : "subdir1/engine.dll", project.FullPath);
            intermediateAssemblyItemGroup.Add(i1);
            i1.SetMetadata("aaa", "111");
            ProjectItemInstance i2 = new ProjectItemInstance(project, "IntermediateAssembly",
                NativeMethodsShared.IsWindows ? @"subdir2\tasks.dll" : "subdir2/tasks.dll", project.FullPath);
            intermediateAssemblyItemGroup.Add(i2);
            i2.SetMetadata("bbb", "222");

            List<ProjectItemInstance> contentItemGroup = new List<ProjectItemInstance>();
            ProjectItemInstance i3 = new ProjectItemInstance(project, "Content", "splash.bmp", project.FullPath);
            contentItemGroup.Add(i3);
            i3.SetMetadata("ccc", "333");

            List<ProjectItemInstance> resourceItemGroup = new List<ProjectItemInstance>();
            ProjectItemInstance i4 = new ProjectItemInstance(project, "Resource", "string$(p).resx", project.FullPath);
            resourceItemGroup.Add(i4);
            i4.SetMetadata("ddd", "444");
            ProjectItemInstance i5 = new ProjectItemInstance(project, "Resource", "dialogs%253b.resx", project.FullPath);
            resourceItemGroup.Add(i5);
            i5.SetMetadata("eee", "555");

            List<ProjectItemInstance> contentItemGroup2 = new List<ProjectItemInstance>();
            ProjectItemInstance i6 = new ProjectItemInstance(project, "Content", "about.bmp", project.FullPath);
            contentItemGroup2.Add(i6);
            i6.SetMetadata("fff", "666");

            ItemDictionary<ProjectItemInstance> secondaryItemsByName = new ItemDictionary<ProjectItemInstance>();
            secondaryItemsByName.ImportItems(resourceItemGroup);
            secondaryItemsByName.ImportItems(contentItemGroup2);

            Lookup lookup = new Lookup(secondaryItemsByName, pg);

            // Add primary items
            lookup.EnterScope("x");
            lookup.PopulateWithItems("IntermediateAssembly", intermediateAssemblyItemGroup);
            lookup.PopulateWithItems("Content", contentItemGroup);

            readOnlyLookup = lookup;
        }

        /// <summary>
        /// Exercises ExpandAllIntoTaskItems with a complex set of data.
        /// </summary>
        [Fact]
        public void ExpandAllIntoTaskItemsComplex()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            IList<TaskItem> taskItems = expander.ExpandIntoTaskItemsLeaveEscaped(
                "@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ; $(NonExistent) ; %(NonExistent) ; " +
                "$(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)",
                 ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            // the following items are passed to the TaskItem constructor, and thus their ItemSpecs should be
            // in escaped form.
            ObjectModelHelpers.AssertItemsMatch(@"
                string$(p): ddd=444
                dialogs%253b: eee=555
                splash.bmp: ccc=333
                \jk
                l\mno%253bpqr\stu
                subdir1" + Path.DirectorySeparatorChar + @": aaa=111
                subdir2" + Path.DirectorySeparatorChar + @": bbb=222
                english_abc%253bdef
                ghi
                ", GetTaskArrayFromItemList(taskItems));
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with a complex set of data but in a piecemeal fashion
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringComplexPiecemeal()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            string stringToExpand = "@(Resource->'%(Filename)') ;";
            Assert.Equal(
                @"string$(p);dialogs%3b ;",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "@(Content)";
            Assert.Equal(
                @"splash.bmp",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "@(NonExistent)";
            Assert.Equal(
                @"",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "$(NonExistent)";
            Assert.Equal(
                @"",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "%(NonExistent)";
            Assert.Equal(
                @"",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "$(OutputPath)";
            Assert.Equal(
                @"\jk ; l\mno%3bpqr\stu",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "$(TargetPath)";
            Assert.Equal(
                "subdir1" + Path.DirectorySeparatorChar + ";subdir2" + Path.DirectorySeparatorChar,
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            stringToExpand = "%(Language)_%(Culture)";
            Assert.Equal(
                @"english_abc%3bdef;ghi",
                expander.ExpandIntoStringAndUnescape(stringToExpand, ExpanderOptions.ExpandAll, MockElementLocation.Instance));
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with an item list using a transform that is empty
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringEmpty()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            XmlAttribute xmlattribute = (new XmlDocument()).CreateAttribute("dummy");
            xmlattribute.Value = "@(IntermediateAssembly->'')";

            Assert.Equal(
                @";",
                expander.ExpandIntoStringAndUnescape(xmlattribute.Value, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            xmlattribute.Value = "@(IntermediateAssembly->'%(goop)')";

            Assert.Equal(
                @";",
                expander.ExpandIntoStringAndUnescape(xmlattribute.Value, ExpanderOptions.ExpandAll, MockElementLocation.Instance));
        }

        [Theory]
        // These modifiers do not require project context.
        [InlineData(ItemSpecModifiers.Filename, false, false)]
        [InlineData(ItemSpecModifiers.Extension, false, false)]
        [InlineData(ItemSpecModifiers.RelativeDir, false, false)]
        [InlineData(ItemSpecModifiers.Identity, false, false)]
        [InlineData(ItemSpecModifiers.ModifiedTime, false, false)]
        [InlineData(ItemSpecModifiers.CreatedTime, false, false)]
        [InlineData(ItemSpecModifiers.AccessedTime, false, false)]
        // These modifiers require the project directory.
        [InlineData(ItemSpecModifiers.FullPath, true, false)]
        [InlineData(ItemSpecModifiers.RootDir, true, false)]
        [InlineData(ItemSpecModifiers.Directory, true, false)]
        // These modifiers require both the project directory and defining-project metadata.
        [InlineData(ItemSpecModifiers.DefiningProjectFullPath, true, true)]
        [InlineData(ItemSpecModifiers.DefiningProjectDirectory, true, true)]
        [InlineData(ItemSpecModifiers.DefiningProjectName, true, true)]
        [InlineData(ItemSpecModifiers.DefiningProjectExtension, true, true)]
        public void QuotedTransformDerivableItemSpecModifierUsesRequiredContext(
            string modifier,
            bool usesProjectDirectory,
            bool usesDefiningProject)
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            string itemSpec = Path.Combine("src", "directory", "File.cs");
            string definingProject = Path.Combine(project.Directory, "Imported.targets");
            var item = new ContextTrackingItem("Compile", itemSpec, project.Directory, definingProject);
            var items = new ItemDictionary<ContextTrackingItem> { item };
            var properties = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ContextTrackingItem>(
                properties,
                items,
                FileSystems.Default,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)));

            string expected = ItemSpecModifiers.GetItemSpecModifier(itemSpec, modifier, project.Directory, definingProject);
            string actual = expander.ExpandIntoStringLeaveEscaped(
                $"@(Compile->'%({modifier})')",
                ExpanderOptions.ExpandItems,
                MockElementLocation.Instance);

            actual.ShouldBe(expected);
            item.ProjectDirectoryAccessCount.ShouldBe(usesProjectDirectory ? 1 : 0);
            item.DefiningProjectAccessCount.ShouldBe(usesDefiningProject ? 1 : 0);
        }

        private sealed class ContextTrackingItem : IItem
        {
            private readonly string _itemSpec;
            private readonly string _projectDirectory;
            private readonly string _definingProject;

            public ContextTrackingItem(string itemType, string itemSpec, string projectDirectory, string definingProject)
            {
                Key = itemType;
                _itemSpec = itemSpec;
                _projectDirectory = projectDirectory;
                _definingProject = definingProject;
            }

            public string Key { get; }

            public string EvaluatedInclude => _itemSpec;

            public string EvaluatedIncludeEscaped => _itemSpec;

            public string ProjectDirectory
            {
                get
                {
                    ProjectDirectoryAccessCount++;
                    return _projectDirectory;
                }
            }

            public int ProjectDirectoryAccessCount { get; private set; }

            public int DefiningProjectAccessCount { get; private set; }

            public string GetMetadataValue(string name)
                => GetMetadataValueEscaped(name);

            public string GetMetadataValueEscaped(string name)
            {
                if (name.Equals(ItemSpecModifiers.DefiningProjectFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    DefiningProjectAccessCount++;
                    return _definingProject;
                }

                return string.Empty;
            }
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with a complex set of data.
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringComplex()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            XmlAttribute xmlattribute = (new XmlDocument()).CreateAttribute("dummy");
            xmlattribute.Value = "@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ; $(NonExistent) ; %(NonExistent) ; " +
                "$(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)";

            Assert.Equal(
                @"string$(p);dialogs%3b ; splash.bmp ;  ;  ;  ; \jk ; l\mno%3bpqr\stu ; subdir1" + Path.DirectorySeparatorChar + ";subdir2" +
                Path.DirectorySeparatorChar + " ; english_abc%3bdef;ghi",
                expander.ExpandIntoStringAndUnescape(xmlattribute.Value, ExpanderOptions.ExpandAll, MockElementLocation.Instance));
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with a complex set of data.
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringLeaveEscapedComplex()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            XmlAttribute xmlattribute = (new XmlDocument()).CreateAttribute("dummy");
            xmlattribute.Value = "@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ; $(NonExistent) ; %(NonExistent) ; " +
                "$(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)";

            Assert.Equal(
                @"string$(p);dialogs%253b ; splash.bmp ;  ;  ;  ; \jk ; l\mno%253bpqr\stu ; subdir1" + Path.DirectorySeparatorChar + ";subdir2" + Path.DirectorySeparatorChar + " ; english_abc%253bdef;ghi",
                expander.ExpandIntoStringLeaveEscaped(xmlattribute.Value, ExpanderOptions.ExpandAll, MockElementLocation.Instance));
        }

        /// <summary>
        /// Exercises ExpandIntoStringAndUnescape and ExpanderOptions.Truncate
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringTruncated()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            var manySpaces = "".PadLeft(2000);
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("ManySpacesProperty", manySpaces));
            var itemMetadataTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "ManySpacesMetadata", manySpaces }
            };
            var itemMetadata = new StringMetadataTable(itemMetadataTable);
            var projectItemGroups = new ItemDictionary<ProjectItemInstance>();
            var itemGroup = new List<ProjectItemInstance>();
            for (int i = 0; i < 50; i++)
            {
                var item = new ProjectItemInstance(project, "ManyItems", $"ThisIsAFairlyLongFileName_{i}.bmp", project.FullPath);
                item.SetMetadata("Foo", $"ThisIsAFairlyLongMetadataValue_{i}");
                itemGroup.Add(item);
            }
            var lookup = new Lookup(projectItemGroups, pg);
            lookup.EnterScope("x");
            lookup.PopulateWithItems("ManySpacesItem", new[]
            {
                new ProjectItemInstance (project, "ManySpacesItem", "Foo", project.FullPath),
                new ProjectItemInstance (project, "ManySpacesItem", manySpaces, project.FullPath),
                new ProjectItemInstance (project, "ManySpacesItem", "Bar", project.FullPath),
            });
            lookup.PopulateWithItems("Exactly1024", new[]
            {
                new ProjectItemInstance (project, "Exactly1024", "".PadLeft(1024), project.FullPath),
                new ProjectItemInstance (project, "Exactly1024", "Foo", project.FullPath),
            });
            lookup.PopulateWithItems("ManyItems", itemGroup);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            XmlAttribute xmlattribute = (new XmlDocument()).CreateAttribute("dummy");
            xmlattribute.Value = "'%(ManySpacesMetadata)' != '' and '$(ManySpacesProperty)' != '' and '@(ManySpacesItem)' != '' and '@(Exactly1024)' != '' and '@(ManyItems)' != '' and '@(ManyItems->'%(Foo)')' != '' and '@(ManyItems->'%(Nonexistent)')' != ''";

            var expected =
                $"'{"",1021}...' != '' and " +
                $"'{"",1021}...' != '' and " +
                $"'Foo;{"",1017}...' != '' and " +
                $"'{"",1024};...' != '' and " +
                "'ThisIsAFairlyLongFileName_0.bmp;ThisIsAFairlyLongFileName_1.bmp;ThisIsAFairlyLongFileName_2.bmp;...' != '' and " +
                "'ThisIsAFairlyLongMetadataValue_0;ThisIsAFairlyLongMetadataValue_1;ThisIsAFairlyLongMetadataValue_2;...' != '' and " +
                $"';;;...' != ''";
            // NOTE: semicolons in the last part are *weird* because they don't actually mean anything and you get logging like
            //     Target "Build" skipped, due to false condition; ( '@(I->'%(nonexistent)')' == '' ) was evaluated as ( ';' == '' ).
            // but that goes back to MSBuild 4.something so I'm codifying it in this test. If you're here because you cleaned it up
            // and want to fix the test my current opinion is that's fine.

            Assert.Equal(expected, expander.ExpandIntoStringAndUnescape(xmlattribute.Value, ExpanderOptions.ExpandAll | ExpanderOptions.Truncate, MockElementLocation.Instance));
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with a string that does not need expanding.
        /// In this case the expanded string should be reference identical to the passed in string.
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringExpectIdenticalReference()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            XmlAttribute xmlattribute = (new XmlDocument()).CreateAttribute("dummy");

            // Create a *non-literal* string. If we used a literal string, the CLR might (would) intern
            // it, which would mean that Expander would inevitably return a reference to the same string.
            // In real builds, the strings will never be literals, and we want to test the behavior in
            // that situation.
            xmlattribute.Value = "abc123" + new Random().Next();
            string expandedString = expander.ExpandIntoStringLeaveEscaped(xmlattribute.Value, ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            // Verify neither string got interned, so that this test is meaningful
            Assert.Null(string.IsInterned(xmlattribute.Value));
            Assert.Null(string.IsInterned(expandedString));

            // Finally verify Expander indeed didn't create a new string.
            Assert.True(Object.ReferenceEquals(xmlattribute.Value, expandedString));
        }

        /// <summary>
        /// Exercises ExpandAllIntoString with a complex set of data and various expander options
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringExpanderOptions()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            string value = @"@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ; $(NonExistent) ; %(NonExistent) ; $(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)";

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            Assert.Equal(@"@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ;  ; %(NonExistent) ; \jk ; l\mno%3bpqr\stu ; @(IntermediateAssembly->'%(RelativeDir)') ; %(Language)_%(Culture)", expander.ExpandIntoStringAndUnescape(value, ExpanderOptions.ExpandProperties, MockElementLocation.Instance));

            Assert.Equal(@"@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ;  ;  ; \jk ; l\mno%3bpqr\stu ; @(IntermediateAssembly->'%(RelativeDir)') ; english_abc%3bdef;ghi", expander.ExpandIntoStringAndUnescape(value, ExpanderOptions.ExpandPropertiesAndMetadata, MockElementLocation.Instance));

            Assert.Equal(@"string$(p);dialogs%3b ; splash.bmp ;  ;  ;  ; \jk ; l\mno%3bpqr\stu ; subdir1" + Path.DirectorySeparatorChar + ";subdir2" + Path.DirectorySeparatorChar + " ; english_abc%3bdef;ghi", expander.ExpandIntoStringAndUnescape(value, ExpanderOptions.ExpandAll, MockElementLocation.Instance));

            Assert.Equal(@"string$(p);dialogs%3b ; splash.bmp ;  ; $(NonExistent) ; %(NonExistent) ; $(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)", expander.ExpandIntoStringAndUnescape(value, ExpanderOptions.ExpandItems, MockElementLocation.Instance));
        }

        /// <summary>
        ///  Builds an <see cref="Expander{P, I}"/> backed by a fixed metadata table for exercising the
        ///  hand-written metadata scanner. Metadata values intentionally contain no path separators so
        ///  that <c>MaybeAdjustFilePath</c> does not perturb the asserted results.
        /// </summary>
        private static Expander<ProjectPropertyInstance, ProjectItemInstance> CreateMetadataExpander()
        {
            Dictionary<string, string> metadata = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Culture"] = "en-US",
                ["Foo"] = "Bar",
                ["Compile.Link"] = "Link.cs",
                ["Filename"] = "App",
            };

            return new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                new PropertyDictionary<ProjectPropertyInstance>(),
                new ItemDictionary<ProjectItemInstance>(),
                new StringMetadataTable(metadata),
                FileSystems.Default);
        }

        /// <summary>
        ///  Parity tests for the hand-written metadata scanner. These pin the exact expanded result for
        ///  whitespace handling, malformed references, nested references, qualified vs. unqualified
        ///  names, and missing metadata so future edits to the scanner cannot silently regress them.
        /// </summary>
        [Theory]
        // Simple expansion, unqualified and qualified.
        [InlineData("%(Culture)", "en-US")]
        [InlineData("%(Foo)", "Bar")]
        [InlineData("%(Compile.Link)", "Link.cs")]
        // Whitespace around the parentheses and the dot separator is allowed.
        [InlineData("%( Culture )", "en-US")]
        [InlineData("%( Compile . Link )", "Link.cs")]
        // Missing metadata expands to empty; a missing qualifier does not fall back to the unqualified key.
        [InlineData("%(DoesNotExist)", "")]
        [InlineData("%(Other.Foo)", "")]
        // Malformed references are emitted verbatim.
        [InlineData("%(", "%(")]
        [InlineData("%()", "%()")]
        [InlineData("%( )", "%( )")]
        [InlineData("%(.x)", "%(.x)")]
        // The outer reference is not closed by ')', so only the inner reference expands.
        [InlineData("%(Culture%(Foo))", "%(CultureBar)")]
        // Mixed with surrounding literal text and adjacent references.
        [InlineData("prefix_%(Culture)_suffix", "prefix_en-US_suffix")]
        [InlineData("%(Culture)%(Foo)", "en-USBar")]
        public void ExpandMetadata_ScannerEdgeCases(string input, string expected)
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateMetadataExpander();

            expander.ExpandIntoStringLeaveEscaped(input, ExpanderOptions.ExpandMetadata, MockElementLocation.Instance)
                .ShouldBe(expected);
        }

        [Theory]
        [InlineData("%(", ExpanderOptions.ExpandMetadata)]
        [InlineData("%(Culture)", ExpanderOptions.ExpandBuiltInMetadata)]
        [InlineData("%(Filename)", ExpanderOptions.ExpandCustomMetadata)]
        internal void ExpandMetadata_NoExpansionReturnsOriginalString(string input, ExpanderOptions options)
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateMetadataExpander();
            string expression = new(input.ToCharArray());

            expander.ExpandIntoStringLeaveEscaped(expression, options, MockElementLocation.Instance)
                .ShouldBeSameAs(expression);
        }

        /// <summary>
        ///  Parity tests for metadata expansion in the gaps between (and within the separators of) item
        ///  vector expressions. Items are intentionally left unexpanded (ExpandMetadata only) so the
        ///  assertions isolate the gap/separator boundary handling in ScanAndExpandMetadataInGaps,
        ///  including the case where "@(" appears but does not form a well-formed item vector.
        /// </summary>
        [Theory]
        // Metadata after, before, and between item vectors.
        [InlineData("@(Compile)%(Culture)", "@(Compile)en-US")]
        [InlineData("%(Culture)@(Compile)", "en-US@(Compile)")]
        [InlineData("@(A)%(Culture)@(B)", "@(A)en-US@(B)")]
        // A lone item vector has no gaps and is returned unchanged, even with embedded metadata in a transform.
        [InlineData("@(Compile)", "@(Compile)")]
        [InlineData("@(Compile->'%(Filename)')", "@(Compile->'%(Filename)')")]
        // Metadata embedded in an item vector's separator is expanded in place.
        [InlineData("@(Compile, '%(Culture)')", "@(Compile, 'en-US')")]
        // "@(" that does not form a valid item vector still has its surrounding metadata expanded.
        [InlineData("%(Culture)@(", "en-US@(")]
        public void ExpandMetadata_ItemVectorGapsAndSeparators(string input, string expected)
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateMetadataExpander();

            expander.ExpandIntoStringLeaveEscaped(input, ExpanderOptions.ExpandMetadata, MockElementLocation.Instance)
                .ShouldBe(expected);
        }

        /// <summary>
        ///  Verifies the built-in vs. custom metadata gating in the scanner: a reference is expanded only
        ///  when the matching <see cref="ExpanderOptions"/> flag is set; otherwise it is emitted verbatim.
        /// </summary>
        /// <remarks>
        ///  Declared <c>internal</c> because <see cref="ExpanderOptions"/> is internal; this assembly is
        ///  configured to discover non-public test methods.
        /// </remarks>
        [Theory]
        // Custom metadata (Culture) only expands with ExpandCustomMetadata.
        [InlineData("%(Culture)", ExpanderOptions.ExpandCustomMetadata, "en-US")]
        [InlineData("%(Culture)", ExpanderOptions.ExpandBuiltInMetadata, "%(Culture)")]
        // Built-in metadata (Filename) only expands with ExpandBuiltInMetadata.
        [InlineData("%(Filename)", ExpanderOptions.ExpandBuiltInMetadata, "App")]
        [InlineData("%(Filename)", ExpanderOptions.ExpandCustomMetadata, "%(Filename)")]
        internal void ExpandMetadata_BuiltInVsCustomGating(string input, ExpanderOptions options, string expected)
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateMetadataExpander();

            expander.ExpandIntoStringLeaveEscaped(input, options, MockElementLocation.Instance)
                .ShouldBe(expected);
        }

        /// <summary>
        ///  Parity test for the rewritten transform scanner (<c>GetQuotedExpressionMatches</c>): metadata
        ///  references inside a transform must not be qualified with an item name. This pins the error path
        ///  (and its message arguments) so the de-regexed scanner keeps rejecting qualified references,
        ///  including when surrounded by internal whitespace.
        /// </summary>
        [Theory]
        [InlineData("@(i->'%(i.Meta0)')", "%(i.Meta0)")]
        [InlineData("@(i->'%( i . Meta0 )')", "%( i . Meta0 )")]
        public void Transform_QualifiedMetadataThrows(string input, string qualifiedReference)
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = CreateItemFunctionExpander();

            InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(() =>
                expander.ExpandIntoStringLeaveEscaped(input, ExpanderOptions.ExpandItems, MockElementLocation.Instance));

            // The error reports the offending qualified reference and suggests the unqualified form.
            exception.Message.ShouldContain(qualifiedReference);
            exception.Message.ShouldContain("%(Meta0)");
        }

        /// <summary>
        /// Exercises ExpandAllIntoStringListLeaveEscaped with a complex set of data.
        /// </summary>
        [Fact]
        public void ExpandAllIntoStringListLeaveEscapedComplex()
        {
            Lookup lookup;
            StringMetadataTable itemMetadata;
            CreateComplexPropertiesItemsMetadata(out lookup, out itemMetadata);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(lookup, lookup, itemMetadata, FileSystems.Default);

            string value = "@(Resource->'%(Filename)') ; @(Content) ; @(NonExistent) ; $(NonExistent) ; %(NonExistent) ; " +
                "$(OutputPath) ; $(TargetPath) ; %(Language)_%(Culture)";

            IList<string> expanded = expander.ExpandIntoStringListLeaveEscaped(value, ExpanderOptions.ExpandAll, MockElementLocation.Instance).ToList();

            Assert.Equal(9, expanded.Count);
            Assert.Equal(@"string$(p)", expanded[0]);
            Assert.Equal(@"dialogs%253b", expanded[1]);
            Assert.Equal(@"splash.bmp", expanded[2]);
            Assert.Equal(@"\jk", expanded[3]);
            Assert.Equal(@"l\mno%253bpqr\stu", expanded[4]);
            Assert.Equal("subdir1" + Path.DirectorySeparatorChar, expanded[5]);
            Assert.Equal("subdir2" + Path.DirectorySeparatorChar, expanded[6]);
            Assert.Equal(@"english_abc%253bdef", expanded[7]);
            Assert.Equal(@"ghi", expanded[8]);
        }

        internal ITaskItem[] GetTaskArrayFromItemList(IList<TaskItem> list)
        {
            ITaskItem[] items = new ITaskItem[list.Count];
            for (int i = 0; i < list.Count; ++i)
            {
                items[i] = list[i];
            }

            return items;
        }

        /// <summary>
        /// v10.0\TeamData\Microsoft.Data.Schema.Common.targets shipped with bad syntax:
        /// $(HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\9.0\VSTSDB@VSTSDBDirectory)
        /// this was evaluating to blank before, now it errors; we have to special case it to
        /// evaluate to blank.
        /// Note that this still works whether or not the key exists and has a value.
        /// </summary>
        [Fact]
        public void RegistryPropertyInvalidPrefixSpecialCase()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$(HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\9.0\VSTSDB@VSTSDBDirectory)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(String.Empty, result);
        }

        // Compat hack: WebProjects may have an import with a condition like:
        //       Condition=" '$(Solutions.VSVersion)' == '8.0'"
        // These would have been '' in prior versions of msbuild but would be treated as a possible string function in current versions.
        // Be compatible by returning an empty string here.
        [Fact]
        public void Regress692569()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$(Solutions.VSVersion)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(String.Empty, result);
        }

        /// <summary>
        /// In the general case, we should still error for properties that incorrectly miss the Registry: prefix.
        /// Note that this still fails whether or not the key exists.
        /// </summary>
        [Fact]
        public void RegistryPropertyInvalidPrefixError()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped(@"$(HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\9.0\VSTSDB@XXXXDBDirectory)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// In the general case, we should still error for properties that incorrectly miss the Registry: prefix, like
        /// the special case, but with extra char on the end.
        /// Note that this still fails whether or not the key exists.
        /// </summary>
        [Fact]
        public void RegistryPropertyInvalidPrefixError2()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped(@"$(HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\VisualStudio\9.0\VSTSDB@VSTSDBDirectoryX)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyString()
        {
            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", "String", RegistryValueKind.String);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("String", result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyBinary()
        {
            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                UTF8Encoding enc = new UTF8Encoding();
                byte[] utfText = enc.GetBytes("String".ToCharArray());

                key.SetValue("Value", utfText, RegistryValueKind.Binary);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("83;116;114;105;110;103", result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyDWord()
        {
            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", 123456, RegistryValueKind.DWord);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("123456", result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyExpandString()
        {
            try
            {
                string envVar = NativeMethodsShared.IsWindows ? "TEMP" : "USER";
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", "%" + envVar + "%", RegistryValueKind.ExpandString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(Environment.GetEnvironmentVariable(envVar), result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyQWord()
        {
            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", (long)123456789123456789, RegistryValueKind.QWord);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("123456789123456789", result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void RegistryPropertyMultiString()
        {
            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", new string[] { "A", "B", "C", "D" }, RegistryValueKind.MultiString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$(Registry:HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test@Value)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("A;B;C;D", result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [Fact]
        public void TestItemSpecModiferEscaping()
        {
            string content = @"
 <Project DefaultTargets=""Build"">

        <Target Name=""Build"">
            <WriteLinesToFile Overwrite=""true"" File=""unittest.%28msbuild%29.file"" Lines=""Nothing much here""/>

            <ItemGroup>
                <TestFile Include=""unittest.%28msbuild%29.file"" />
            </ItemGroup>

            <Message Text=""@(TestFile->FullPath())"" />
            <Message Text=""@(TestFile->'%(FullPath)'->Distinct())"" />
            <Delete Files=""unittest.%28msbuild%29.file"" />
        </Target>
</Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogDoesntContain("%28");
            log.AssertLogDoesntContain("%29");
        }

        [Fact]
        public void TestGetPathToReferenceAssembliesAsFunction()
        {
            if (ToolLocationHelper.GetPathToDotNetFrameworkReferenceAssemblies(TargetDotNetFrameworkVersion.Version48) == null)
            {
                // if there aren't any reference assemblies installed on the machine in the first place, of course
                // we're not going to find them. :)
                return;
            }

            string content = $@"
                <Project ToolsVersion=""msbuilddefaulttoolsversion"">

                    <PropertyGroup>
                        <TargetFrameworkIdentifier>.NETFramework</TargetFrameworkIdentifier>
                        <TargetFrameworkVersion>{MSBuildConstants.StandardTestTargetFrameworkVersion}</TargetFrameworkVersion>
                        <TargetFrameworkProfile></TargetFrameworkProfile>
                        <TargetFrameworkMoniker>$(TargetFrameworkIdentifier),Version=$(TargetFrameworkVersion)</TargetFrameworkMoniker>
                    </PropertyGroup>

                    <Target Name=""Build"">
                        <GetReferenceAssemblyPaths
                            Condition="" '$(TargetFrameworkDirectory)' == '' and '$(TargetFrameworkMoniker)' !=''""
                            TargetFrameworkMoniker=""$(TargetFrameworkMoniker)""
                            RootPath=""$(TargetFrameworkRootPath)""
                        >
                            <Output TaskParameter=""ReferenceAssemblyPaths"" PropertyName=""ReferenceAssemblyPathsFromTask""/>
                        </GetReferenceAssemblyPaths>

                        <PropertyGroup>
                            <ReferenceAssemblyPathsFromFunction>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPathToStandardLibraries($(TargetFrameworkIdentifier), $(TargetFrameworkVersion), $(TargetFrameworkProfile)))\</ReferenceAssemblyPathsFromFunction>
                        </PropertyGroup>

                        <Message Text=""Task:     $(ReferenceAssemblyPathsFromTask)"" Importance=""High"" />
                        <Message Text=""Function: $(ReferenceAssemblyPathsFromFunction)"" Importance=""High"" />

                        <Warning Text=""Reference assembly paths do not match!"" Condition=""'$(ReferenceAssemblyPathsFromFunction)' != '$(ReferenceAssemblyPathsFromTask)'"" />
                    </Target>

                </Project>
                ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            log.AssertLogDoesntContain("Reference assembly paths do not match");
        }

        /// <summary>
        /// Expand property function that takes a null argument
        /// </summary>
        [Fact]
        public void PropertyFunctionNullArgument()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([System.Convert]::ChangeType('null',$(SomeStuff.GetTypeCode())))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("null", result);
        }

        /// <summary>
        /// Expand property function that returns a null
        /// </summary>
        [Fact]
        public void PropertyFunctionNullReturn()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            // The null-returning function is the only thing in the expression.
            string result = expander.ExpandIntoStringLeaveEscaped("$([System.Environment]::GetEnvironmentVariable(`_NonExistentVar`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal("", result);

            // The result of the null-returning function is concatenated with a non-empty string.
            result = expander.ExpandIntoStringLeaveEscaped("prefix_$([System.Environment]::GetEnvironmentVariable(`_NonExistentVar`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal("prefix_", result);
        }

        /// <summary>
        /// Expand property function that takes no arguments and returns a string
        /// </summary>
        [Fact]
        public void PropertyFunctionNoArguments()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.ToUpperInvariant())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("THIS IS SOME STUFF", result);
        }

        /// <summary>
        /// Expand property function that takes no arguments and returns a string (trimmed)
        /// </summary>
        [Fact]
        public void PropertyFunctionNoArgumentsTrim()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("FileName", "    foo.ext   "));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(FileName.Trim())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("foo.ext", result);
        }

        /// <summary>
        /// Expand property function that is a get property accessor
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyGet()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.Length)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("18", result);
        }

        /// <summary>
        /// Expand property function which is a manual get property accessor
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyManualGet()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.get_Length())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("18", result);
        }

        /// <summary>
        /// Expand property function which is a manual get property accessor and a concatenation of a constant
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyNoArgumentsConcat()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.ToLowerInvariant())_goop", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("this is some stuff_goop", result);
        }

        /// <summary>
        /// Expand property function with a constant argument
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgument()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.SubString(13))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("STUff", result);
        }

        /// <summary>
        /// Expand property function with a constant argument that contains spaces
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentWithSpaces()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.SubString(8))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("SOME STUff", result);
        }

        /// <summary>
        /// Expand property function with a constant argument
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyPathRootSubtraction()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("RootPath", Path.Combine(s_rootPathPrefix, "this", "is", "the", "root")));
            pg.Set(ProjectPropertyInstance.Create("MyPath", Path.Combine(s_rootPathPrefix, "this", "is", "the", "root", "my", "project", "is", "here.proj")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(MyPath.SubString($(RootPath.Length)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(Path.DirectorySeparatorChar.ToString(), "my", "project", "is", "here.proj"), result);
        }

        /// <summary>
        /// Expand property function with an argument that is a property
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentExpandedProperty()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Value", "3"));
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.SubString(1$(Value)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("STUff", result);
        }

        /// <summary>
        /// Expand property function that has a boolean return value
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentBooleanReturn()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("PathRoot", Path.Combine(s_rootPathPrefix, "goo")));
            pg.Set(ProjectPropertyInstance.Create("PathRoot2", Path.Combine(s_rootPathPrefix, "goop") + Path.DirectorySeparatorChar));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$(PathRoot2.Endswith(" + Path.DirectorySeparatorChar + "))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal("True", result);
            result = expander.ExpandIntoStringLeaveEscaped(@"$(PathRoot.Endswith(" + Path.DirectorySeparatorChar + "))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal("False", result);
        }

        /// <summary>
        /// Expand property function with an argument that is expanded, and a chaining of other functions.
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentNestedAndChainedFunction()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Value", "3"));
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.SubString(1$(Value)).ToLowerInvariant().SubString($(Value)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("ff", result);
        }


        /// <summary>
        /// Expand property function with chained functions on its results
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentChained()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Value", "3"));
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.ToUpperInvariant().ToLowerInvariant())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal("this is some stuff", result);
        }

        /// <summary>
        /// Expand property function with an argument that is a function
        /// </summary>
        [Fact]
        public void PropertyFunctionPropertyWithArgumentNested()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Value", "12345"));
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "1234567890"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.SubString($(Value.get_Length())))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("67890", result);
        }

        /// <summary>
        /// Expand property function that returns an generic list
        /// </summary>
        [Fact]
        public void PropertyFunctionGenericListReturn()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([MSBuild]::__GetListTest())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("A;B;C;D", result);
        }

        /// <summary>
        ///  Verifies conversion of property-function results across scalar, collection, and nested collection values.
        /// </summary>
        /// <param name="scenario">The property-value conversion scenario to exercise.</param>
        /// <param name="expected">The expected escaped string representation.</param>
        [Theory]
        [InlineData("Null", "")]
        [InlineData("EmptyString", "")]
        [InlineData("String", "a%3bb")]
        [InlineData("Scalar", "42")]
        [InlineData("EmptyDictionary", "")]
        [InlineData("EmptyArray", "")]
        [InlineData("EmptyEnumerable", "")]
        [InlineData("Dictionary", "a%3bb=c%25d")]
        [InlineData("EnumerableWithEmptyElements", "a;;b%3bc")]
        [InlineData("NonzeroLowerBoundArray", "a;b")]
        [InlineData("MultidimensionalArray", "a;b;c;d")]
        [InlineData("NestedEnumerable", "a%25253bb%253bc")]
        [InlineData("NestedDictionary", "key=a%253bb%3bc")]
        public void PropertyFunctionConvertsComplexValues(string scenario, string expected)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());

            PropertyDictionary<ProjectPropertyInstance> properties = new();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(properties, FileSystems.Default);
            string typeName = typeof(PropertyValueConversionTestData).AssemblyQualifiedName;

            string result = expander.ExpandIntoStringLeaveEscaped(
                $"$([{typeName}]::GetValue(`{scenario}`))",
                ExpanderOptions.ExpandProperties,
                MockElementLocation.Instance);

            result.ShouldBe(expected);
        }

        /// <summary>
        /// Expand property function that returns an array
        /// </summary>
        [Fact]
        public void PropertyFunctionArrayReturn()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("List", "A-B-C-D"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(List.Split(-))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("A;B;C;D", result);
        }

        /// <summary>
        /// Expand property function that returns a Dictionary
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void PropertyFunctionDictionaryReturn()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([System.Environment]::GetEnvironmentVariables())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ToUpperInvariant();
            string expected = ("OS=" + Environment.GetEnvironmentVariable("OS")).ToUpperInvariant();

            Assert.Contains(expected, result);
        }

        /// <summary>
        /// Expand property function that returns an array
        /// </summary>
        [Fact]
        public void PropertyFunctionArrayReturnManualSplitter()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("List", "A-B-C-D"));
            pg.Set(ProjectPropertyInstance.Create("Splitter", "-"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(List.Split($(Splitter.ToCharArray())))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("A;B;C;D", result);
        }

        /// <summary>
        /// Expand property function that returns an array
        /// </summary>
        [Fact]
        public void PropertyFunctionInCondition()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("PathRoot", Path.Combine(s_rootPathPrefix, "goo")));
            pg.Set(ProjectPropertyInstance.Create("PathRoot2", Path.Combine(s_rootPathPrefix, "goop") + Path.DirectorySeparatorChar));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            Assert.True(
                ConditionEvaluator.EvaluateCondition(
                    @"'$(PathRoot2.Endswith(`" + Path.DirectorySeparatorChar + "`))' == 'true'",
                    ParserOptions.AllowAll,
                    expander,
                    ExpanderOptions.ExpandProperties,
                    Directory.GetCurrentDirectory(),
                    MockElementLocation.Instance,
                    FileSystems.Default,
                    new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4))));
            Assert.True(
                ConditionEvaluator.EvaluateCondition(
                    @"'$(PathRoot.EndsWith(" + Path.DirectorySeparatorChar + "))' == 'false'",
                    ParserOptions.AllowAll,
                    expander,
                    ExpanderOptions.ExpandProperties,
                    Directory.GetCurrentDirectory(),
                    MockElementLocation.Instance,
                    FileSystems.Default,
                    new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4))));
        }

        /// <summary>
        /// Expand property function that is invalid - properties don't take arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid1()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("Value", "3"));
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("[$(SomeStuff($(Value)))]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }

        /// <summary>
        /// Expand property function - invalid since properties don't have properties
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid2()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("Value", "3"));
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("[$(SomeStuff.Lgg)]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function - invalid since properties don't have properties and don't support '.' in them
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid3()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("Value", "3"));
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.ToUpperInvariant().Foo)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function - properties don't take arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid4()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("Value", "3"));
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("[$(SomeStuff($(System.DateTime.Now)))]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }

        /// <summary>
        /// Expand property function - invalid expression
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid5()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("$(SomeStuff.ToLowerInvariant()_goop)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function - functions with invalid arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid6()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("[$(SomeStuff.Substring(HELLO!))]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function - functions with invalid arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid7()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("[$(SomeStuff.Substring(-10))]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function that calls a static method with quoted arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalid8()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped("$(([System.DateTime]::Now).ToString(\"MM.dd.yyyy\"))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });
        }
        /// <summary>
        /// Expand property function - we don't handle metadata functions
        /// </summary>
        [Fact]
        public void PropertyFunctionInvalidNoMetadataFunctions()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("[%(LowerLetterList.Identity.ToUpper())]", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("[%(LowerLetterList.Identity.ToUpper())]", result);
        }

        /// <summary>
        /// Expand property function - properties won't get confused with a type or namespace
        /// </summary>
        [Fact]
        public void PropertyFunctionNoCollisionsOnType()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("System", "The System Namespace"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$(System)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("The System Namespace", result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void PropertyFunctionStaticMethodMakeRelative()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("ParentPath", Path.Combine(s_rootPathPrefix, "abc", "def")));
            pg.Set(ProjectPropertyInstance.Create("FilePath", Path.Combine(s_rootPathPrefix, "abc", "def", "foo.cpp")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::MakeRelative($(ParentPath), `$(FilePath)`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(@"foo.cpp", result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethod1()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("Drive", s_rootPathPrefix));
            pg.Set(ProjectPropertyInstance.Create("File", Path.Combine("foo", "file.txt")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine($(Drive), `$(File)`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo", "file.txt"), result);
        }

        /// <summary>
        /// Expand a typed property-function result as an argument to another property function.
        /// </summary>
        [Fact]
        public void PropertyFunctionConstructorResultIsPreservedAsTypedArgument()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("ver1", @"1.2.3.4"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(
                @"$([System.Version]::new($(ver1)).Equals($([System.Version]::new($(ver1)))))",
                ExpanderOptions.ExpandProperties,
                MockElementLocation.Instance);

            result.ShouldBe(bool.TrueString);
        }

        /// <summary>
        /// Expand property function that creates an instance of a type
        /// </summary>
        [Fact]
        public void PropertyFunctionConstructor2()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("ver1", @"1.2.3.4"));
            pg.Set(ProjectPropertyInstance.Create("ver2", @"2.2.3.4"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Version]::new($(ver1)).CompareTo($([System.Version]::new($(ver2)))))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(@"-1", result);
        }

        /// <summary>
        /// Expand property function that is only available when MSBUILDENABLEALLPROPERTYFUNCTIONS=1
        /// </summary>
        [WindowsFullFrameworkOnlyFact(additionalMessage: "https://github.com/dotnet/coreclr/issues/15662")]
        public void PropertyStaticFunctionAllEnabled()
        {
            using (var env = TestEnvironment.Create())
            {
                env.WithTransientTestState(new TransientEnableAllPropertyFunctions());

                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                try
                {
                    string result = expander.ExpandIntoStringLeaveEscaped("$([System.Type]::GetType(`System.Type`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                    Assert.Equal("System.Type", result);
                }
                finally
                {
                    AvailableStaticMethods.Reset_ForUnitTestsOnly();
                }
            }
        }

        /// <summary>
        /// Expand property function that is defined (on CoreFX) in an assembly named after its full namespace.
        /// </summary>
        [Fact]
        public void PropertyStaticFunctionLocatedFromAssemblyWithNamespaceName()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AppContext.TryGetSwitch("Microsoft.Build.EnableAllPropertyFunctions", out bool originalSwitch);

            try
            {
                AppContext.SetSwitch("Microsoft.Build.EnableAllPropertyFunctions", true);

                string result = expander.ExpandIntoStringLeaveEscaped("$([System.Diagnostics.Process]::GetCurrentProcess().Id)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                int pid;
                Assert.True(int.TryParse(result, out pid));
                Assert.Equal(System.Diagnostics.Process.GetCurrentProcess().Id, pid);
            }
            finally
            {
                AppContext.SetSwitch("Microsoft.Build.EnableAllPropertyFunctions", originalSwitch);
                AvailableStaticMethods.Reset_ForUnitTestsOnly();
            }
        }

        /// <summary>
        /// Expand property function that is only available when MSBUILDENABLEALLPROPERTYFUNCTIONS=1, but cannot be found
        /// </summary>
        [Fact]
        public void PropertyStaticFunctionUsingNamespaceNotFound()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string env = Environment.GetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS");

            try
            {
                Environment.SetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS", "1");

                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([Microsoft.FOO.FileIO.FileSystem]::CurrentDirectory)", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([Foo.Baz]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([Foo]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([Foo.]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([.Foo]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([.]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
                Assert.Throws<InvalidProjectFileException>(() => expander.ExpandIntoStringLeaveEscaped("$([]::new())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
            }
            finally
            {
                Environment.SetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS", env);
                AvailableStaticMethods.Reset_ForUnitTestsOnly();
            }
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void PropertyFunctionStaticMethodQuoted1()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", Path.Combine("foo", "file.txt")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine(`" + s_rootPathPrefix + "`, `$(File)`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo", "file.txt"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted1Spaces()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", "foo goo" + Path.DirectorySeparatorChar + "file.txt"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine(`" +
                Path.Combine(s_rootPathPrefix, "foo goo") + "`, `$(File)`))",
                ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo goo", "foo goo", "file.txt"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted1Spaces2()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", Path.Combine("foo bar", "baz.txt")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine(`" +
                Path.Combine(s_rootPathPrefix, "foo baz") + @"`, `$(File)`))",
                ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo baz", "foo bar", "baz.txt"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted1Spaces3()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", Path.Combine("foo bar", "baz.txt")));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine(`" +
                Path.Combine(s_rootPathPrefix, "foo baz") + @" `, `$(File)`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo baz ", "foo bar", "baz.txt"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method with quoted arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted2()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string dateTime = "'" + _dateToParse + "'";
            string result = expander.ExpandIntoStringLeaveEscaped("$([System.DateTime]::Parse(" + dateTime + ").ToString(\"yyyy/MM/dd HH:mm:ss\"))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(System.DateTime.Parse(_dateToParse).ToString("yyyy/MM/dd HH:mm:ss"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method with quoted arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted3()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            string dateTime = "'" + _dateToParse + "'";
            string result = expander.ExpandIntoStringLeaveEscaped("$([System.DateTime]::Parse(" + dateTime + ").ToString(\"MM.dd.yyyy\"))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(System.DateTime.Parse(_dateToParse).ToString("MM.dd.yyyy"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method with quoted arguments
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodQuoted4()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([System.DateTime]::Now.ToString(\"MM.dd.yyyy\"))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(DateTime.Now.ToString("MM.dd.yyyy"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodNested()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", "foo" + Path.DirectorySeparatorChar + "file.txt"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine(`" +
                s_rootPathPrefix +
                @"`, $([System.IO.Path]::Combine(`foo`,`file.txt`))))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "foo", "file.txt"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method regex
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodRegex1()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", "foo" + Path.DirectorySeparatorChar + "file.txt"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            // Support enum combines as Enum.Parse expects them
            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Text.RegularExpressions.Regex]::IsMatch(`-42`, `^-?\d+(\.\d{2})?$`, `RegexOptions.IgnoreCase,RegexOptions.Singleline`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(@"True", result);

            // We support the C# style enum combining syntax too
            result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Text.RegularExpressions.Regex]::IsMatch(`-42`, `^-?\d+(\.\d{2})?$`, System.Text.RegularExpressions.RegexOptions.IgnoreCase|RegexOptions.Singleline))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(@"True", result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Text.RegularExpressions.Regex]::IsMatch(`100 GBP`, `^-?\d+(\.\d{2})?$`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(@"False", result);
        }

        /// <summary>
        /// Expand property function that calls a static method  with an instance method chained
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodChained()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            string dateTime = "'" + _dateToParse + "'";
            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.DateTime]::Parse(" + dateTime + ").ToString(`yyyy/MM/dd HH:mm:ss`))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(DateTime.Parse(_dateToParse).ToString("yyyy/MM/dd HH:mm:ss"), result);
        }

        /// <summary>
        /// Expand property function that calls a static method available only on net46 (Environment.GetFolderPath)
        /// </summary>
        [Fact]
        public void PropertyFunctionGetFolderPath()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Environment]::GetFolderPath(SpecialFolder.System))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(System.Environment.GetFolderPath(Environment.SpecialFolder.System), result);
        }

        /// <summary>
        /// The test exercises: RuntimeInformation / OSPlatform usage, static method invocation, static property invocation, method invocation expression as argument, call chain expression as argument
        /// </summary>
        [Theory]
        [InlineData(
            "$([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform($([System.Runtime.InteropServices.OSPlatform]::Create($([System.Runtime.InteropServices.OSPlatform]::$$platform$$.ToString())))))",
            "True")]
        [InlineData(
            @"$([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform($([System.Runtime.InteropServices.OSPlatform]::$$platform$$)))",
            "True")]
        [InlineData(
            "$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)",
            "$$architecture$$")]
        [InlineData(
            "$([MSBuild]::IsOSPlatform($$platform$$))",
            "True")]
        public void PropertyFunctionRuntimeInformation(string propertyFunction, string expectedExpansion)
        {
            Func<string, string, string, string> formatString = (aString, platform, architecture) => aString
                .Replace("$$platform$$", platform)
                .Replace("$$architecture$$", architecture);

            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string currentPlatformString = Helpers.GetOSPlatformAsString();

            var currentArchitectureString = RuntimeInformation.OSArchitecture.ToString();

            propertyFunction = formatString(propertyFunction, currentPlatformString, currentArchitectureString);
            expectedExpansion = formatString(expectedExpansion, currentPlatformString, currentArchitectureString);

            var result = expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(expectedExpansion, result);
        }

        [Theory]
        [InlineData("windows")]
        [InlineData("linux")]
        [InlineData("macos")]
        [InlineData("osx")]
        public void IsOSPlatform(string platform)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsOSPlatform('{platform}'))";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsOSPlatform(platform);
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsOSPlatform(platform);
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData("windows", 4, 0, 0, 0)]
        [InlineData("windows", 999, 0, 0, 0)]
        [InlineData("linux", 0, 0, 0, 0)]
        [InlineData("macos", 10, 15, 0, 0)]
        [InlineData("macos", 999, 0, 0, 0)]
        [InlineData("osx", 0, 0, 0, 0)]
        public void IsOSPlatformVersionAtLeast(string platform, int major, int minor, int build, int revision)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsOSPlatformVersionAtLeast('{platform}', {major}, {minor}, {build}, {revision}))";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsOSPlatformVersionAtLeast(platform, major, minor, build, revision);
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsOSPlatformVersionAtLeast(platform, major, minor, build, revision);
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsLinux()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsLinux())";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsLinux();
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsLinux();
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsFreeBSD()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsFreeBSD())";
            bool result = false;
#if NET5_0_OR_GREATER
            result = System.OperatingSystem.IsFreeBSD();
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsFreeBSD();
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0, 0)]
        [InlineData(999, 0, 0, 0)]
        public void IsFreeBSDVersionAtLeast(int major, int minor, int build, int revision)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsFreeBSDVersionAtLeast({major}, {minor}, {build}, {revision}))";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsFreeBSDVersionAtLeast(major, minor, build, revision);
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsFreeBSDVersionAtLeast(major, minor, build, revision);
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsMacOS()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsMacOS())";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsMacOS();
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsMacOS();
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(10, 15, 0)]
        [InlineData(999, 0, 0)]
        public void IsMacOSVersionAtLeast(int major, int minor, int build)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsMacOSVersionAtLeast({major}, {minor}, {build}))";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsMacOSVersionAtLeast(major, minor, build);
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsMacOSVersionAtLeast(major, minor, build);
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsWindows()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsWindows())";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsWindows();
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsWindows();
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0, 0)]
        [InlineData(4, 0, 0, 0)]
        [InlineData(999, 0, 0, 0)]
        public void IsWindowsVersionAtLeast(int major, int minor, int build, int revision)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsWindowsVersionAtLeast({major}, {minor}, {build}, {revision}))";
            bool result = false;
#if NET5_0_OR_GREATER
            result = OperatingSystem.IsWindowsVersionAtLeast(major, minor, build, revision);
#else
            result = Microsoft.Build.Framework.OperatingSystem.IsWindowsVersionAtLeast(major, minor, build, revision);
#endif
            string expected = result ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

#if NET5_0_OR_GREATER

        [Fact]
        public void IsAndroid()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsAndroid())";

            string expected = OperatingSystem.IsAndroid() ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0, 0)]
        [InlineData(999, 0, 0, 0)]
        public void IsAndroidVersionAtLeast(int major, int minor, int build, int revision)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsAndroidVersionAtLeast({major}, {minor}, {build}, {revision}))";
            string expected = OperatingSystem.IsAndroidVersionAtLeast(major, minor, build, revision) ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsIOS()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsIOS())";

            string expected = OperatingSystem.IsIOS() ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(16, 5, 1)]
        [InlineData(999, 0, 0)]
        public void IsIOSVersionAtLeast(int major, int minor, int build)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsIOSVersionAtLeast({major}, {minor}, {build}))";
            string expected = OperatingSystem.IsIOSVersionAtLeast(major, minor, build) ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsMacCatalyst()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsMacCatalyst())";

            string expected = OperatingSystem.IsMacCatalyst() ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(999, 0, 0)]
        public void IsMacCatalystVersionAtLeast(int major, int minor, int build)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsMacCatalystVersionAtLeast({major}, {minor}, {build}))";
            string expected = OperatingSystem.IsMacCatalystVersionAtLeast(major, minor, build) ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsTvOS()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsTvOS())";

            string expected = OperatingSystem.IsTvOS() ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(16, 5, 0)]
        [InlineData(999, 0, 0)]
        public void IsTvOSVersionAtLeast(int major, int minor, int build)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsTvOSVersionAtLeast({major}, {minor}, {build}))";
            string expected = OperatingSystem.IsTvOSVersionAtLeast(major, minor, build) ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Fact]
        public void IsWatchOS()
        {
            const string propertyFunction = "$([System.OperatingSystem]::IsWatchOS())";

            string expected = OperatingSystem.IsWatchOS() ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

        [Theory]
        [InlineData(0, 0, 0)]
        [InlineData(9, 5, 2)]
        [InlineData(999, 0, 0)]
        public void IsWatchOSVersionAtLeast(int major, int minor, int build)
        {
            string propertyFunction = $"$([System.OperatingSystem]::IsWatchOSVersionAtLeast({major}, {minor}, {build}))";
            string expected = OperatingSystem.IsWatchOSVersionAtLeast(major, minor, build) ? "True" : "False";
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expected);
        }

#endif

        [Theory]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('x', 1))", "3")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('x45', 1))", "3")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('x', 1, 4))", "3")]
        // 9 is not a valid StringComparison enum value
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('x', 9))", "10")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('X', 'StringComparison.Ordinal'))", "-1")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('X', 'StringComparison.OrdinalIgnoreCase'))", "0")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('X4', 'StringComparison.OrdinalIgnoreCase'))", "3")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('X4', 1, 'StringComparison.OrdinalIgnoreCase'))", "3")]
        [InlineData("AString", "x12x456789x11", "$(AString.IndexOf('X', 1, 3, 'StringComparison.OrdinalIgnoreCase'))", "3")]
        public void StringIndexOfTests(string propertyName, string properyValue, string propertyFunction, string expectedExpansion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>
            { [propertyName] = ProjectPropertyInstance.Create(propertyName, properyValue) };

            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expectedExpansion);
        }

        [Theory]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('World'))", "True")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('world'))", "False")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('WORLD', 'StringComparison.Ordinal'))", "False")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('WORLD', 'StringComparison.OrdinalIgnoreCase'))", "True")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('world', 'StringComparison.OrdinalIgnoreCase'))", "True")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('Hello', 'StringComparison.Ordinal'))", "False")]
        [InlineData("AString", "HelloWorld", "$(AString.EndsWith('', 'StringComparison.Ordinal'))", "True")]
        [InlineData("AString", "C:\\Path\\File.txt", "$(AString.EndsWith('.TXT', 'StringComparison.OrdinalIgnoreCase'))", "True")]
        [InlineData("AString", "C:\\Path\\File.txt", "$(AString.EndsWith('.TXT', 'StringComparison.Ordinal'))", "False")]
        public void StringEndsWithTests(string propertyName, string propertyValue, string propertyFunction, string expectedExpansion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>
            { [propertyName] = ProjectPropertyInstance.Create(propertyName, propertyValue) };

            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expectedExpansion);
        }

        [Theory]
        [InlineData("AString", "linux", "$(AString.Equals($(AString.ToLower()), 'StringComparison.InvariantCulture'))", "True")]
        [InlineData("AString", "Linux", "$(AString.Equals($(AString.ToLower()), 'StringComparison.InvariantCulture'))", "False")]
        [InlineData("AString", "hello", "$(AString.Equals('hello', 'StringComparison.OrdinalIgnoreCase'))", "True")]
        [InlineData("AString", "hello", "$(AString.Equals('HELLO', 'StringComparison.OrdinalIgnoreCase'))", "True")]
        [InlineData("AString", "hello", "$(AString.Equals('HELLO', 'StringComparison.Ordinal'))", "False")]
        public void StringEqualsWithStringComparisonTests(string propertyName, string propertyValue, string propertyFunction, string expectedExpansion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>
            { [propertyName] = ProjectPropertyInstance.Create(propertyName, propertyValue) };

            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe(expectedExpansion);
        }

        [Fact]
        public void IsOsPlatformShouldBeCaseInsensitiveToParameter()
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            var osPlatformLowerCase = Helpers.GetOSPlatformAsString().ToLower();

            var result = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::IsOsPlatform({osPlatformLowerCase}))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("True", result);
        }

        [Theory]
        [InlineData("NotAVersion")]
        [InlineData("1.2.3.4.5")]
        [InlineData("1,2,3,4")]
        public void PropertyFunctionVersionComparisonsFailsWithInvalidArguments(string badVersion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            string expectedMessage = ResourceUtilities.GetResourceString("InvalidVersionFormat");

            AssertThrows(expander, $"$([MSBuild]::VersionGreaterThan('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionGreaterThan('1.0.0', '{badVersion}'))", expectedMessage);

            AssertThrows(expander, $"$([MSBuild]::VersionGreaterThanOrEquals('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionGreaterThanOrEquals('1.0.0', '{badVersion}'))", expectedMessage);

            AssertThrows(expander, $"$([MSBuild]::VersionLessThan('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionLessThan('1.0.0', '{badVersion}'))", expectedMessage);

            AssertThrows(expander, $"$([MSBuild]::VersionLessThanOrEquals('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionLessThanOrEquals('1.0.0', '{badVersion}'))", expectedMessage);

            AssertThrows(expander, $"$([MSBuild]::VersionEquals('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionEquals('1.0.0', '{badVersion}'))", expectedMessage);

            AssertThrows(expander, $"$([MSBuild]::VersionNotEquals('{badVersion}', '1.0.0'))", expectedMessage);
            AssertThrows(expander, $"$([MSBuild]::VersionNotEquals('1.0.0', '{badVersion}'))", expectedMessage);
        }

        [Theory]
        [InlineData("v1.0", "2.1", -1)]
        [InlineData("3.2", "3.14-pre", -1)]
        [InlineData("3+metadata", "3.0", 0)]
        [InlineData("2.1", "2.1.0", 0)]
        [InlineData("v1.2.3-pre+metadata", "1.2.3.0", 0)]
        [InlineData("3.14", "3.2", 1)]
        [InlineData("42.43.44.45", "42.43.44.5", 1)]
        public void PropertyFunctionVersionComparisons(string a, string b, int expectedSign)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedSign > 0, $"$([MSBuild]::VersionGreaterThan('{a}', '{b}'))");
            AssertSuccess(expander, expectedSign >= 0, $"$([MSBuild]::VersionGreaterThanOrEquals('{a}', '{b}'))");
            AssertSuccess(expander, expectedSign < 0, $"$([MSBuild]::VersionLessThan('{a}', '{b}'))");
            AssertSuccess(expander, expectedSign <= 0, $"$([MSBuild]::VersionLessThanOrEquals('{a}', '{b}'))");
            AssertSuccess(expander, expectedSign == 0, $"$([MSBuild]::VersionEquals('{a}', '{b}'))");
            AssertSuccess(expander, expectedSign != 0, $"$([MSBuild]::VersionNotEquals('{a}', '{b}'))");
        }

        [Theory]
        [InlineData("net45", ".NETFramework", "4.5")]
        [InlineData("netcoreapp3.1", ".NETCoreApp", "3.1")]
        [InlineData("netstandard2.1", ".NETStandard", "2.1")]
        [InlineData("net5.0-ios12.0", ".NETCoreApp", "5.0")]
        [InlineData("foo", "Unsupported", "0.0")]
        public void PropertyFunctionTargetFrameworkParsing(string tfm, string expectedIdentifier, string expectedVersion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedIdentifier, $"$([MSBuild]::GetTargetFrameworkIdentifier('{tfm}'))");
            AssertSuccess(expander, expectedVersion, $"$([MSBuild]::GetTargetFrameworkVersion('{tfm}'))");
        }

        [Theory]
        [InlineData("net45", 2, "4.5")]
        [InlineData("net45", 3, "4.5.0")]
        [InlineData("net472", 3, "4.7.2")]
        [InlineData("net472", 2, "4.7.2")]
        public void PropertyFunctionTargetFrameworkVersionMultipartParsing(string tfm, int versionPartCount, string expectedVersion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedVersion, $"$([MSBuild]::GetTargetFrameworkVersion('{tfm}', {versionPartCount}))");
        }

        [Theory]
        [InlineData("net5.0-windows10.1.2.3", 4, "10.1.2.3")]
        [InlineData("net5.0-windows10.1.2.3", 2, "10.1.2.3")]
        [InlineData("net5.0-windows10.0.0.3", 2, "10.0.0.3")]
        [InlineData("net5.0-windows0.0.0.3", 2, "0.0.0.3")]
        public void PropertyFunctionTargetPlatformVersionMultipartParsing(string tfm, int versionPartCount, string expectedVersion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedVersion, $"$([MSBuild]::GetTargetPlatformVersion('{tfm}', {versionPartCount}))");
        }

        [Theory]
        [InlineData("net5.0-ios12.0", "ios", "12.0")]
        [InlineData("net5.1-android1.1", "android", "1.1")]
        [InlineData("net6.0-windows99.99", "windows", "99.99")]
        [InlineData("net5.0-ios", "ios", "0.0")]
        [InlineData("foo", "", "0.0")]
        public void PropertyFunctionTargetPlatformParsing(string tfm, string expectedIdentifier, string expectedVersion)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedIdentifier, $"$([MSBuild]::GetTargetPlatformIdentifier('{tfm}'))");
            AssertSuccess(expander, expectedVersion, $"$([MSBuild]::GetTargetPlatformVersion('{tfm}'))");
        }

        [Theory]
        [InlineData("net5.0", "net5.0", true)]
        [InlineData("net5.0-windows10.0", "net5.0-windows10.0", true)]
        [InlineData("net5.0-ios", "net5.0-andriod", false)]
        [InlineData("net5.0-ios12.0", "net5.0-ios11.0", true)]
        [InlineData("net5.0-ios11.0", "net5.0-ios12.0", false)]
        [InlineData("net45", "net46", false)]
        [InlineData("net46", "net45", true)]
        [InlineData("netcoreapp3.1", "netcoreapp1.0", true)]
        [InlineData("netstandard1.6", "netstandard2.1", false)]
        [InlineData("netcoreapp3.0", "netstandard2.1", true)]
        [InlineData("net461", "netstandard1.0", true)]
        [InlineData("foo", "netstandard1.0", false)]
        public void PropertyFunctionTargetFrameworkComparisons(string tfm1, string tfm2, bool expectedFrameworkCompatible)
        {
            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            AssertSuccess(expander, expectedFrameworkCompatible, $"$([MSBuild]::IsTargetFrameworkCompatible('{tfm1}', '{tfm2}'))");
        }

        private void AssertThrows(Expander<ProjectPropertyInstance, ProjectItemInstance> expander, string expression, string expectedMessage)
        {
            InvalidProjectFileException ex = Should.Throw<InvalidProjectFileException>(
                () => expander.ExpandIntoStringLeaveEscaped(
                    expression,
                    ExpanderOptions.ExpandProperties,
                    MockElementLocation.Instance));

            ex.Message.ShouldContain(expectedMessage);
        }

        private void AssertSuccess(Expander<ProjectPropertyInstance, ProjectItemInstance> expander, object expected, string expression)
        {
            string actual = expander.ExpandIntoStringLeaveEscaped(
                expression,
                ExpanderOptions.ExpandProperties,
                MockElementLocation.Instance);

            actual.ShouldBe(expected.ToString());
        }

        /// <summary>
        /// Expand property function that calls a method with an enum parameter
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodEnumArgument()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([System.String]::Equals(`a`, `A`, StringComparison.OrdinalIgnoreCase))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            Assert.Equal(true.ToString(), result);
        }

        /// <summary>
        /// Expand intrinsic property function to locate the directory of a file above
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodDirectoryNameOfFileAbove()
        {
            string tempPath = FileUtilities.TempFileDirectory;
            string tempFile = Path.GetFileName(FileUtilities.GetTemporaryFile());

            try
            {
                string directoryStart = Path.Combine(tempPath, "one\\two\\three\\four\\five");

                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("StartingDirectory", directoryStart));
                pg.Set(ProjectPropertyInstance.Create("FileToFind", tempFile));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                string result = expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::GetDirectoryNameOfFileAbove($(StartingDirectory), $(FileToFind)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(FileUtilities.EnsureTrailingSlash(tempPath), FileUtilities.EnsureTrailingSlash(result));

                result = expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::GetDirectoryNameOfFileAbove($(StartingDirectory), Hobbits))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(String.Empty, result);
            }
            finally
            {
                File.Delete(tempFile);
            }
        }

        /// <summary>
        /// Verifies that <see cref="IntrinsicFunctions.GetPathOfFileAbove"/> returns the correct path if a file exists
        /// or an empty string if it doesn't.
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodGetPathOfFileAbove()
        {
            // Set element location to a file deep in the directory structure.  This is where the function should start looking
            //
            MockElementLocation mockElementLocation = new MockElementLocation(Path.Combine(ObjectModelHelpers.TempProjectDir, "one", "two", "three", "four", "five", Path.GetRandomFileName()));

            string fileToFind = FileUtilities.GetTemporaryFile(ObjectModelHelpers.TempProjectDir, null, ".tmp");

            try
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("FileToFind", Path.GetFileName(fileToFind)));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                string result = expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::GetPathOfFileAbove($(FileToFind)))", ExpanderOptions.ExpandProperties, mockElementLocation);

                Assert.Equal(fileToFind, result);

                result = expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::GetPathOfFileAbove('Hobbits'))", ExpanderOptions.ExpandProperties, mockElementLocation);

                Assert.Equal(String.Empty, result);
            }
            finally
            {
                ObjectModelHelpers.DeleteTempProjectDirectory();
            }
        }

        /// <summary>
        /// Verifies that the usage of GetPathOfFileAbove() within an in-memory project throws an exception.
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodGetPathOfFileAboveInMemoryProject()
        {
            InvalidProjectFileException exception = Assert.Throws<InvalidProjectFileException>(() =>
            {
                ObjectModelHelpers.CreateInMemoryProject("<Project><PropertyGroup><foo>$([MSBuild]::GetPathOfFileAbove('foo'))</foo></PropertyGroup></Project>");
            });

            Assert.StartsWith("The expression \"[MSBuild]::GetPathOfFileAbove(foo, \'\')\" cannot be evaluated.", exception.Message);
        }

        /// <summary>
        /// Verifies that <see cref="IntrinsicFunctions.GetPathOfFileAbove"/> only accepts a file name.
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodGetPathOfFileAboveFileNameOnly()
        {
            string fileWithPath = Path.Combine("foo", "bar", "file.txt");

            InvalidProjectFileException exception = Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("FileWithPath", fileWithPath));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::GetPathOfFileAbove($(FileWithPath)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            });

            Assert.Contains(ResourceUtilities.FormatResourceStringStripCodeAndKeyword("InvalidGetPathOfFileAboveParameter", fileWithPath), exception.Message);
        }

        /// <summary>
        /// Expand property function that calls GetCultureInfo
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodGetCultureInfo()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.Globalization.CultureInfo]::GetCultureInfo(`en-US`).ToString())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(new CultureInfo("en-US").ToString(), result);
        }

        /// <summary>
        /// Expand property function that calls a static arithmetic method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodArithmeticAddInt32()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Add(40, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((40 + 2).ToString(), result);
        }

        /// <summary>
        /// Expand property function that calls a static arithmetic method
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodArithmeticAddDouble()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Add(39.9, 2.1))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((39.9 + 2.1).ToString(), result);
        }

        /// <summary>
        /// Expand property function choosing either the value (if not empty) or the default specified
        /// </summary>
        [Fact]
        public void PropertyFunctionValueOrDefault()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::ValueOrDefault('', '42'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("42", result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::ValueOrDefault('42', '43'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("42", result);
        }

        /// <summary>
        /// Expand property function choosing either the value (from the environment) or the default specified
        /// </summary>
        [Fact]
        public void PropertyFunctionValueOrDefaultFromEnvironment()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            pg["DifferentTargetsPath"] = ProjectPropertyInstance.Create("DifferentTargetsPath", "Different");

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::ValueOrDefault('$(DifferentTargetsPath)', '42'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("Different", result);

            pg["DifferentTargetsPath"] = ProjectPropertyInstance.Create("DifferentTargetsPath", String.Empty);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::ValueOrDefault('$(DifferentTargetsPath)', '43'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal("43", result);
        }

#if FEATURE_APPDOMAIN
        /// <summary>
        /// Expand property function that tests for existence of the task host
        /// </summary>
        [Fact]
        public void PropertyFunctionDoesTaskHostExist()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::DoesTaskHostExist('CurrentRuntime', 'CurrentArchitecture'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            // This is the current, so it had better be true!
            Assert.Equal("true", result, true);
        }

        /// <summary>
        /// Expand property function that tests for existence of the task host
        /// </summary>
        [Fact]
        public void PropertyFunctionDoesTaskHostExist_Whitespace()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::DoesTaskHostExist('   CurrentRuntime    ', 'CurrentArchitecture'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            // This is the current, so it had better be true!
            Assert.Equal("true", result, true);
        }
#endif

        [Fact]
        public void PropertyFunctionNormalizeDirectory()
        {
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(new PropertyDictionary<ProjectPropertyInstance>(new[]
            {
                ProjectPropertyInstance.Create("MyPath", "one"),
                ProjectPropertyInstance.Create("MySecondPath", "two"),
            }), FileSystems.Default);

            Assert.Equal(
                $"{Path.GetFullPath("one")}{Path.DirectorySeparatorChar}",
                expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::NormalizeDirectory($(MyPath)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));

            Assert.Equal(
                $"{Path.GetFullPath(Path.Combine("one", "two"))}{Path.DirectorySeparatorChar}",
                expander.ExpandIntoStringAndUnescape(@"$([MSBuild]::NormalizeDirectory($(MyPath), $(MySecondPath)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance));
        }

        /// <summary>
        /// Expand property function that tests for existence of the task host
        /// </summary>
        [Fact]
        public void PropertyFunctionDoesTaskHostExist_Error()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::DoesTaskHostExist('ASDF', 'CurrentArchitecture'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                // We should have failed before now
                Assert.Fail();
            });
        }

#if FEATURE_APPDOMAIN
        /// <summary>
        /// Expand property function that tests for existence of the task host
        /// </summary>
        [Fact]
        public void PropertyFunctionDoesTaskHostExist_Evaluated()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            pg["Runtime"] = ProjectPropertyInstance.Create("Runtime", "CurrentRuntime");
            pg["Architecture"] = ProjectPropertyInstance.Create("Architecture", "CurrentArchitecture");

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::DoesTaskHostExist('$(Runtime)', '$(Architecture)'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            // This is the current, so it had better be true!
            Assert.Equal("true", result, true);
        }
#endif

#if FEATURE_APPDOMAIN
        /// <summary>
        /// Expand property function that tests for existence of the task host
        /// </summary>
        [Fact]
        public void PropertyFunctionDoesTaskHostExist_NonexistentTaskHost()
        {
            string taskHostName = Environment.GetEnvironmentVariable("MSBUILDTASKHOST_EXE_NAME");
            try
            {
                Environment.SetEnvironmentVariable("MSBUILDTASKHOST_EXE_NAME", "asdfghjkl.exe");
                NodeProviderOutOfProcTaskHost.ClearCachedTaskHostPaths();

                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::DoesTaskHostExist('CLR2', 'CurrentArchitecture'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                // CLR has been forced to pretend not to exist, whether it actually does or not
                Assert.Equal("false", result, true);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MSBUILDTASKHOST_EXE_NAME", taskHostName);
                NodeProviderOutOfProcTaskHost.ClearCachedTaskHostPaths();
            }
        }
#endif

        /// <summary>
        /// Expand property function that calls a static bitwise method to retrieve file attribute
        /// </summary>
        [Fact]
        [Trait("Category", "netcore-osx-failing")]
        [Trait("Category", "netcore-linux-failing")]
        public void PropertyFunctionStaticMethodFileAttributes()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string tempFile = FileUtilities.GetTemporaryFile();
            try
            {
                File.SetAttributes(tempFile, FileAttributes.ReadOnly | FileAttributes.Archive);

                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::BitwiseAnd(32,$([System.IO.File]::GetAttributes(" + tempFile + "))))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal("32", result);
            }
            finally
            {
                File.SetAttributes(tempFile, FileAttributes.Normal);
                File.Delete(tempFile);
            }
        }

        /// <summary>
        /// FileInfo and DirectoryInfo constructors are available without MSBUILDENABLEALLPROPERTYFUNCTIONS,
        /// and their path argument is unescaped before the constructor is called.
        /// </summary>
        [Fact]
        public void PropertyFunctionFileSystemInfoConstructors()
        {
            using var env = TestEnvironment.Create(_output);
            var folder = env.CreateFolder(createFolder: true);
            var emptyFile = folder.CreateFile("empty;file.txt", contents: string.Empty);
            var file = folder.CreateFile("data.txt", "content");

            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("EmptyFile", EscapingUtilities.Escape(emptyFile.Path)));
            pg.Set(ProjectPropertyInstance.Create("File", file.Path));
            pg.Set(ProjectPropertyInstance.Create("Folder", folder.Path));
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string Expand(string expression) => expander.ExpandIntoStringLeaveEscaped(expression, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Expand("$([System.IO.FileInfo]::new('$(EmptyFile)').Length)").ShouldBe("0");
            Expand("$([System.IO.FileInfo]::NEW('$(File)').Length)").ShouldBe("7");
            Expand("$([System.IO.DirectoryInfo]::new('$(Folder)').Exists)").ShouldBe("True");
            Expand("$([System.IO.FileInfo]::new('$(File)').Directory.FullName)").ShouldBe(folder.Path);
        }

        /// <summary>
        /// Expand intrinsic property function calls a static arithmetic method
        /// </summary>
        [Fact]
        [UseInvariantCulture]
        public void PropertyFunctionStaticMethodIntrinsicMaths()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Add(39.9, 2.1))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((39.9 + 2.1).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Add(40, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((40 + 2).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Subtract(44, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((44 - 2).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Subtract(42.9, 0.9))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((42.9 - 0.9).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Multiply(21, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((21 * 2).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Multiply(84.0, 0.5))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((84.0 * 0.5).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Divide(84, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((84 / 2).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Divide(84.4, 2.0))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((84.4 / 2.0).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Modulo(85, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((85 % 2).ToString(), result);

            result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::Modulo(2345.5, 43))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal((2345.5 % 43).ToString(), result);
        }

        /// <summary>
        /// Expand intrinsic property functions that call a bit operator
        /// </summary>
        [Fact]
        public void PropertyFunctionStaticMethodIntrinsicBitOperations()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::BitwiseOr(40, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((40 | 2).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::BitwiseAnd(42, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((42 & 2).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::BitwiseXor(213, 255))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((213 ^ 255).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::BitwiseNot(-43))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((~-43).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::LeftShift(1, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((1 << 2).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::RightShift(-8, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((-8 >> 2).ToString());
            expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::RightShiftUnsigned(-8, 2))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance).ShouldBe((-8 >>> 2).ToString());
        }

        /// <summary>
        /// Expand a property reference that has whitespace around the property name (should result in empty)
        /// </summary>
        [Fact]
        public void PropertySimpleSpaced()
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomeStuff", "This IS SOME STUff"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$( SomeStuff )", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(String.Empty, result);
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void PropertyFunctionGetRegitryValue()
        {
            try
            {
                string envVar = NativeMethodsShared.IsWindows ? "TEMP" : "USER";
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeProperty", "Value"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue("Value", "%" + envVar + "%", RegistryValueKind.ExpandString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::GetRegistryValue('HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test', '$(SomeProperty)'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(Environment.GetEnvironmentVariable(envVar), result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void PropertyFunctionGetRegitryValueDefault()
        {
            try
            {
                string envVar = NativeMethodsShared.IsWindows ? "TEMP" : "USER";
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeProperty", "Value"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue(String.Empty, "%" + envVar + "%", RegistryValueKind.ExpandString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::GetRegistryValue('HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test', null))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(Environment.GetEnvironmentVariable(envVar), result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void PropertyFunctionGetRegistryValueFromView1()
        {
            try
            {
                string envVar = NativeMethodsShared.IsWindows ? "TEMP" : "USER";
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeProperty", "Value"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue(String.Empty, "%" + envVar + "%", RegistryValueKind.ExpandString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::GetRegistryValueFromView('HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test', null, null, RegistryView.Default, RegistryView.Default))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(Environment.GetEnvironmentVariable(envVar), result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        [WindowsOnlyFact]
        [SupportedOSPlatform("windows")]
        public void PropertyFunctionGetRegistryValueFromView2()
        {
            try
            {
                string envVar = NativeMethodsShared.IsWindows ? "TEMP" : "USER";
                PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
                pg.Set(ProjectPropertyInstance.Create("SomeProperty", "Value"));

                Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
                RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\MSBuild_test");

                key.SetValue(String.Empty, "%" + envVar + "%", RegistryValueKind.ExpandString);
                string result = expander.ExpandIntoStringLeaveEscaped(@"$([MSBuild]::GetRegistryValueFromView('HKEY_CURRENT_USER\Software\Microsoft\MSBuild_test', null, null, Microsoft.Win32.RegistryView.Default))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                Assert.Equal(Environment.GetEnvironmentVariable(envVar), result);
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKey(@"Software\Microsoft\MSBuild_test");
            }
        }

        /// <summary>
        /// Expand a property function that references item metadata
        /// </summary>
        [Fact]
        public void PropertyFunctionConsumingItemMetadata()
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            Dictionary<string, string> itemMetadataTable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            itemMetadataTable["Compile.Identity"] = "fOo.Cs";
            StringMetadataTable itemMetadata = new StringMetadataTable(itemMetadataTable);

            List<ProjectItemInstance> ig = new List<ProjectItemInstance>();
            pg.Set(ProjectPropertyInstance.Create("SomePath", Path.Combine(s_rootPathPrefix, "some", "path")));
            ig.Add(new ProjectItemInstance(project, "Compile", "fOo.Cs", project.FullPath));

            ItemDictionary<ProjectItemInstance> itemsByType = new ItemDictionary<ProjectItemInstance>();
            itemsByType.ImportItems(ig);

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, itemsByType, itemMetadata, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(@"$([System.IO.Path]::Combine($(SomePath),%(Compile.Identity)))", ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            Assert.Equal(Path.Combine(s_rootPathPrefix, "some", "path", "fOo.Cs"), result);
        }

        /// <summary>
        /// Expand a property function which is a string constructor referencing item metadata.
        /// </summary>
        /// <remarks>
        /// Note that referencing a non-existent metadatum results in binding to a parameter-less String constructor. This constructor
        /// does not exist in BCL but it is special-cased in the expander logic and handled to return an empty string.
        /// </remarks>
        [Theory]
        [InlineData("language", "english")]
        [InlineData("nonexistent", "")]
        public void PropertyStringConstructorConsumingItemMetadata(string metadatumName, string metadatumValue)
        {
            ProjectHelpers.CreateEmptyProjectInstance();
            var expander = CreateItemFunctionExpander();

            string result = expander.ExpandIntoStringLeaveEscaped($"$([System.String]::new(%({metadatumName})))", ExpanderOptions.ExpandAll, MockElementLocation.Instance);

            result.ShouldBe(metadatumValue);
        }

        public static IEnumerable<object[]> GetHashAlgoTypes()
            => Enum.GetNames(typeof(IntrinsicFunctions.StringHashingAlgorithm))
                .Append(null)
                .Select(t => new object[] { t });

        [Theory]
        [MemberData(nameof(GetHashAlgoTypes))]
        public void PropertyFunctionHashCodeSameOnlyIfStringSame(string hashType)
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            string[] stringsToHash = {
                "cat1s",
                "cat1z",
                "bat1s",
                "cut1s",
                "cat1so",
                "cats1",
                "acat1s",
                "cat12s",
                "cat1s"
            };
            string hashTypeString = hashType == null ? "" : $", '{hashType}'";
            string[] hashes = stringsToHash.Select(toHash =>
                expander.ExpandIntoStringLeaveEscaped(
                    $"$([MSBuild]::StableStringHash('{toHash}'{hashTypeString}))",
                    ExpanderOptions.ExpandProperties,
                    MockElementLocation.Instance))
                .ToArray();
            for (int a = 0; a < hashes.Length; a++)
            {
                for (int b = a; b < hashes.Length; b++)
                {
                    if (stringsToHash[a].Equals(stringsToHash[b]))
                    {
                        hashes[a].ShouldBe(hashes[b], "Identical strings should hash to the same value.");
                    }
                    else
                    {
                        hashes[a].ShouldNotBe(hashes[b], "Different strings should not hash to the same value.");
                    }
                }
            }
        }

        [Theory]
        [MemberData(nameof(GetHashAlgoTypes))]
        public void StableStringHashReturnsExpectedType(string hashType)
        {
            Type expectedType = hashType switch
            {
                null => typeof(int),
                "Legacy" => typeof(int),
                "Fnv1a32bit" => typeof(int),
                "Fnv1a32bitFast" => typeof(int),
                "Fnv1a64bit" => typeof(long),
                "Fnv1a64bitFast" => typeof(long),
                "Sha256" => typeof(string),

                _ => Assumed.Unreachable<Type>(),
            };

            object hashValue = hashType is null
                ? IntrinsicFunctions.StableStringHash("FooBar")
                : IntrinsicFunctions.StableStringHash("FooBar", ParseHashType(hashType));

            hashValue.ShouldBeOfType(expectedType);

            static IntrinsicFunctions.StringHashingAlgorithm ParseHashType(string hashType)
                => (IntrinsicFunctions.StringHashingAlgorithm)Enum.Parse(typeof(IntrinsicFunctions.StringHashingAlgorithm), hashType);
        }

        [Theory]
        [InlineData("easycase")]
        [InlineData("")]
        [InlineData("\"\n()\tsdfIR$%#*;==")]
        public void TestBase64Conversion(string testCase)
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new(pg, FileSystems.Default);
            string intermediate = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::ConvertToBase64('{testCase}'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            intermediate.Trim('=').All(c => char.IsLetterOrDigit(c) || c == '+' || c == '/').ShouldBeTrue();
            string original = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::ConvertFromBase64('{intermediate}'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            original.ShouldBe(testCase);
        }

        [Theory]
        [InlineData("easycase", "ZWFzeWNhc2U=")]
        [InlineData("", "")]
        [InlineData("\"\n()\tsdfIR$%#*;==", "IgooKQlzZGZJUiQlIyo7PT0=")]
        public void TestExplicitToBase64Conversion(string plaintext, string base64)
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new(pg, FileSystems.Default);
            string intermediate = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::ConvertToBase64('{plaintext}'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            intermediate.ShouldBe(base64);
        }

        [Theory]
        [InlineData("easycase", "ZWFzeWNhc2U=")]
        [InlineData("", "")]
        [InlineData("\"\n()\tsdfIR$%#*;==", "IgooKQlzZGZJUiQlIyo7PT0=")]
        public void TestExplicitFromBase64Conversion(string plaintext, string base64)
        {
            PropertyDictionary<ProjectPropertyInstance> pg = new();
            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new(pg, FileSystems.Default);
            string original = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::ConvertFromBase64('{base64}'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            original.ShouldBe(plaintext);
        }

        /// <summary>
        /// A whole bunch error check tests
        /// </summary>
        [Fact]
        public void Medley()
        {
            // Make absolutely sure that the static method cache hasn't been polluted by the other tests.
            AvailableStaticMethods.Reset_ForUnitTestsOnly();

            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();
            pg.Set(ProjectPropertyInstance.Create("File", @"foo\file.txt"));

            pg.Set(ProjectPropertyInstance.Create("a", "no"));
            pg.Set(ProjectPropertyInstance.Create("b", "true"));
            pg.Set(ProjectPropertyInstance.Create("c", "1"));
            pg.Set(ProjectPropertyInstance.Create("position", "4"));
            pg.Set(ProjectPropertyInstance.Create("d", "xxx"));
            pg.Set(ProjectPropertyInstance.Create("e", "xxx"));
            pg.Set(ProjectPropertyInstance.Create("and", "and"));
            pg.Set(ProjectPropertyInstance.Create("a_semi_b", "a;b"));
            pg.Set(ProjectPropertyInstance.Create("a_apos_b", "a'b"));
            pg.Set(ProjectPropertyInstance.Create("foo_apos_foo", "foo'foo"));
            pg.Set(ProjectPropertyInstance.Create("a_escapedsemi_b", "a%3bb"));
            pg.Set(ProjectPropertyInstance.Create("a_escapedapos_b", "a%27b"));
            pg.Set(ProjectPropertyInstance.Create("has_trailing_slash", @"foo\"));
            pg.Set(ProjectPropertyInstance.Create("emptystring", @""));
            pg.Set(ProjectPropertyInstance.Create("space", @" "));
            pg.Set(ProjectPropertyInstance.Create("listofthings", @"a;b;c;d;e;f;g;h;i;j;k;l"));
            pg.Set(ProjectPropertyInstance.Create("input", @"EXPORT a"));
            pg.Set(ProjectPropertyInstance.Create("propertycontainingnullasastring", @"null"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            var validTests = new List<string[]> {
                new string[] {"$(input.ToString()[1])", "X"},
                new string[] {"$(input[1])", "X"},
                new string[] {"$(listofthings.Split(';')[$(position)])","e"},
                new string[] {@"$([System.Text.RegularExpressions.Regex]::Match($(Input), `EXPORT\s+(.+)`).Groups[1].Value)","a"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo(3))", "0"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo(3))", "0"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo(3.0))", "0"},
                new string[] {"$([MSBuild]::Add(1,2.0).CompareTo(3.0))", "0"},
                new string[] {"$([System.Convert]::ToDouble($([MSBuild]::Add(1,2))).CompareTo(3.0))", "0"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo('3'))", "0"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo(3.1))", "-1"},
                new string[] {"$([MSBuild]::Add(1,2.0).CompareTo(3.1))", "-1"},
                new string[] {"$([System.Convert]::ToDouble($([MSBuild]::Add(1,2))).CompareTo(3.1))", "-1"},
                new string[] {"$([MSBuild]::Add(1,2).CompareTo(2))", "1"},
                new string[] {"$([MSBuild]::Add(1,2).Equals(3))", "True"},
                new string[] {"$([MSBuild]::Add(1,2).Equals(3.0))", "True"},
                new string[] {"$([MSBuild]::Add(1,2.0).Equals(3.0))", "True"},
                new string[] {"$([System.Convert]::ToDouble($([MSBuild]::Add(1,2))).Equals(3.0))", "True"},
                new string[] {"$([MSBuild]::Add(1,2).Equals('3'))", "True"},
                new string[] {"$([MSBuild]::Add(1,2).Equals(3.1))", "False"},
                new string[] {"$([MSBuild]::Add(1,2.0).Equals(3.1))", "False"},
                new string[] {"$([System.Convert]::ToDouble($([MSBuild]::Add(1,2))).Equals(3.1))", "False"},
                new string[] {"$(a.Insert(0,'%28'))", "%28no"},
                new string[] {"$(a.Insert(0,'\"'))", "\"no"},
                new string[] {"$(a.Insert(0,'(('))", "%28%28no"},
                new string[] {"$(a.Insert(0,'))'))", "%29%29no"},
                new string[] {"A$(Reg:A)A", "AA"},
                new string[] {"A$(Reg:AA)", "A"},
                new string[] {"$(Reg:AA)", ""},
                new string[] {"$(Reg:AAAA)", ""},
                new string[] {"$(Reg:AAA)", ""},
                new string[] {"$([MSBuild]::Add(2,$([System.Convert]::ToInt64('28', 16))))", "42"},
                new string[] {"$([MSBuild]::Add(2,$([System.Convert]::ToInt64('28', $([System.Convert]::ToInt32(16))))))", "42"},
                new string[] {"$(e.Length.ToString())", "3"},
                new string[] {"$(e.get_Length().ToString())", "3"},
                new string[] {"$(emptystring.Length)", "0" },
                new string[] {"$(space.Length)", "1" },
                new string[] {"$([System.TimeSpan]::Equals(null, null))", "True"}, // constant, unquoted null is a special value
                new string[] {"$([MSBuild]::Add(40,null))", "40"},
                new string[] {"$([MSBuild]::Add( 40 , null ))", "40"},
                new string[] {"$([MSBuild]::Add(null,40))", "40"},
                new string[] {"$([MSBuild]::Escape(';'))", "%3b"},
                new string[] {"$([MSBuild]::UnEscape('%3b'))", ";"},
                new string[] {"$(e.Substring($(e.Length)))", ""},
                new string[] {"$([System.Int32]::MaxValue)", System.Int32.MaxValue.ToString() },
                new string[] {"x$()", "x"},
                new string[] {"A$(Reg:A)A", "AA"},
                new string[] {"A$(Reg:AA)", "A"},
                new string[] {"$(Reg:AA)", ""},
                new string[] {"$(Reg:AAAA)", ""},
                new string[] {"$(Reg:AAA)", ""},
                // Following two are comparison between non-numeric and numeric properties. More details: #10583
                new string[] {"$(a.Equals($(c)))","False"},
                new string[] {"$(a.CompareTo($(c)))","1"},
                                   };

            var errorTests = new List<string> {
            "$(input[)",
            "$(input.ToString()])",
            "$(input.ToString()[)",
            "$(input.ToString()[12])",
            "$(input[])",
            "$(input[-1])",
            "$(listofthings.Split(';')[)",
            "$(listofthings.Split(';')['goo'])",
            "$(listofthings.Split(';')[])",
            "$(listofthings.Split(';')[-1])",
            "$([]::())",
                                                      @"

$(

$(

[System.IO]::Path.GetDirectory('c:\foo\bar\baz.txt')

).Substring(

'$([System.IO]::Path.GetPathRoot(

'$([System.IO]::Path.GetDirectory('c:\foo\bar\baz.txt'))'

).Length)'



)

",
                "$([Microsoft.VisualBasic.FileIO.FileSystem]::CurrentDirectory)", // not allowed
                "$(e.Length..ToString())",
                "$(SomeStuff.get_Length(null))",
                "$(SomeStuff.Substring((1)))",
                "$(b.Substring(-10, $(c)))",
                "$(b.Substring(-10, $(emptystring)))",
                "$(b.Substring(-10, $(space)))",
                "$([MSBuild]::Add.Sub(null,40))",
                "$([MSBuild]::Add( ,40))", // empty parameter is empty string
                "$([MSBuild]::Add('',40))", // empty quoted parameter is empty string
                "$([MSBuild]::Add(40,,,))",
                "$([MSBuild]::Add(40, ,,))",
                "$([MSBuild]::Add(40,)",
                "$([MSBuild]::Add(40,X)",
                "$([MSBuild]::Add(40,",
                "$([MSBuild]::Add(40",
                "$([MSBuild]::Add(,))", // gives "Late bound operations cannot be performed on types or methods for which ContainsGenericParameters is true."
                "$([System.TimeSpan]::Equals(,))", // empty parameter is interpreted as empty string
                "$([System.TimeSpan]::Equals($(space),$(emptystring)))", // empty parameter is interpreted as empty string
                "$([System.TimeSpan]::Equals($(emptystring),$(emptystring)))", // empty parameter is interpreted as empty string
                "$([MSBuild]::Add($(PropertyContainingNullAsAString),40))", // a property containing the word null is a string "null"
                "$([MSBuild]::Add('null',40))", // the word null is a string "null"
                "$(SomeStuff.Substring(-10))",
                "$(.Length)",
                "$(.Substring(1))",
                "$(.get_Length())",
                "$(e.)",
                "$(e..)",
                "$(e..Length)",
                "$(e$(d).Length)",
                "$($(d).Length)",
                "$(e`.Length)",
                "$([System.IO.Path]Combine::Combine(`a`,`b`))",
                "$([System.IO.Path]::Combine((`a`,`b`))",
                "$([System.IO.Path]Combine(::Combine(`a`,`b`))",
                "$([System.IO.Path]Combine(`::Combine(`a`,`b`)`, `b`)`)",
                "$([System.IO.Path]::`Combine(`a`, `b`)`)",
                "$([System.IO.Path]::(`Combine(`a`, `b`)`))",
                "$([System.DateTime]foofoo::Now)",
                "$([System.DateTime].Now)",
                "$([].Now)",
                "$([ ].Now)",
                "$([ .Now)",
                "$([])",
                "$([ )",
                "$([ ])",
                "$([System.Diagnostics.Process]::Start(`NOTEPAD.EXE`))",
                "$([[]]::Start(`NOTEPAD.EXE`))",
                "$([(::Start(`NOTEPAD.EXE`))",
                "$([Goop]::Start(`NOTEPAD.EXE`))",
                "$([System.Threading.Thread]::CurrentThread)",
                "$",
                "$(",
                "$((",
                "@",
                "@(",
                "@()",
                "%",
                "%(",
                "%()",
                "exists",
                "exists(",
                "exists()",
                "exists( )",
                "exists(,)",
                "@(x->'",
                "@(x->''",
                "@(x-",
                "@(x->'x','",
                "@(x->'x',''",
                "@(x->'x','')",
                "-1>x",
                "\n",
                "\t",
                "+-1",
                "$(SomeStuff.)",
                "$(SomeStuff.!)",
                "$(SomeStuff.`)",
                "$(SomeStuff.GetType)",
                "$(goop.baz`)",
                "$(SomeStuff.Substring(HELLO!))",
                "$(SomeStuff.ToLowerInvariant()_goop)",
                "$(SomeStuff($(System.DateTime.Now)))",
                "$(System.Foo.Bar.Lgg)",
                "$(SomeStuff.Lgg)",
                "$(SomeStuff($(Value)))",
                "$(e.$(e.Length))",
                "$(e.Substring($(e.Substring(,)))",
                "$(e.Substring($(e.Substring(a)))",
                "$(e.Substring($([System.IO.Path]::Combine(`a`, `b`))))",
                "$([]::())",
                "$((((",
                "$($())",
                "$",
                "()"
            };

#if !RUNTIME_TYPE_NETCORE
            if (NativeMethodsShared.IsWindows)
            {
                // '|' is only an invalid character in Windows filesystems
                errorTests.Add("$([System.IO.Path]::Combine(`|`,`b`))");
            }
#endif

            if (NativeMethodsShared.IsWindows)
            {
                errorTests.Add("$(Registry:X)");
            }

            if (!NativeMethodsShared.IsWindows)
            {
                // If no registry or not running on windows, this gets expanded to the empty string
                // example: xplat build running on OSX
                validTests.Add(new string[] { "$(Registry:X)", "" });
            }

            string result;
            for (int i = 0; i < validTests.Count; i++)
            {
                result = expander.ExpandIntoStringLeaveEscaped(validTests[i][0], ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                if (!String.Equals(result, validTests[i][1]))
                {
                    string message = "FAILURE: " + validTests[i][0] + " expanded to '" + result + "' instead of '" + validTests[i][1] + "'";
                    Console.WriteLine(message);
                    Assert.Fail(message);
                }
                else
                {
                    Console.WriteLine(validTests[i][0] + " expanded to '" + result + "'");
                }
            }

            for (int i = 0; i < errorTests.Count; i++)
            {
                // If an expression is invalid,
                //      - Expansion may throw InvalidProjectFileException, or
                //      - return the original unexpanded expression
                bool success = true;
                bool caughtException = false;
                result = String.Empty;
                try
                {
                    result = expander.ExpandIntoStringLeaveEscaped(errorTests[i], ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
                    if (String.Compare(result, errorTests[i], StringComparison.Ordinal) == 0)
                    {
                        Console.WriteLine(errorTests[i] + " did not expand.");
                        success = false;
                    }
                }
                catch (InvalidProjectFileException ex)
                {
                    Console.WriteLine(errorTests[i] + " caused '" + ex.Message + "'");
                    caughtException = true;
                }
                Assert.True(
                        !success || caughtException,
                        "FAILURE: Expected '" + errorTests[i] + "' to not parse or not be evaluated but it evaluated to '" + result + "'");
            }
        }

        [Fact]
        public void PropertyFunctionEnsureTrailingSlash()
        {
            string path = Path.Combine("foo", "bar");

            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            pg.Set(ProjectPropertyInstance.Create("SomeProperty", path));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            // Verify a constant expands properly
            string result = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::EnsureTrailingSlash('{path}'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(path + Path.DirectorySeparatorChar, result);

            // Verify that a property expands properly
            result = expander.ExpandIntoStringLeaveEscaped("$([MSBuild]::EnsureTrailingSlash($(SomeProperty)))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(path + Path.DirectorySeparatorChar, result);
        }

        [Fact]
        public void PropertyFunctionWithNewLines()
        {
            const string propertyFunction = @"$(SomeProperty
 .Substring(0, 10)
  .ToString()
   .Substring(0, 5)
     .ToString())";

            PropertyDictionary<ProjectPropertyInstance> pg = new PropertyDictionary<ProjectPropertyInstance>();

            pg.Set(ProjectPropertyInstance.Create("SomeProperty", "6C8546D5297C424F962201B0E0E9F142"));

            Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped(propertyFunction, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            result.ShouldBe("6C854");
        }

        [Fact]
        public void PropertyFunctionStringIndexOfAny()
        {
            TestPropertyFunction("$(prop.IndexOfAny('y'))", "prop", "x-y-z", "2");
        }

        [Fact]
        public void PropertyFunctionStringLastIndexOf()
        {
            TestPropertyFunction("$(prop.LastIndexOf('y'))", "prop", "x-x-y-y-y-z", "8");

            TestPropertyFunction("$(prop.LastIndexOf('y', 7))", "prop", "x-x-y-y-y-z", "6");
        }

        [Fact]
        public void PropertyFunctionStringLastIndexOfAny()
        {
            TestPropertyFunction("$(prop.LastIndexOfAny('xy'))", "prop", "x-x-y-y-y-z", "8");
        }

        [Fact]
        public void PropertyFunctionStringCopy()
        {
            string propertyFunction = @"$([System.String]::Copy($(X)).LastIndexOf(
                                                '.designer.cs',
                                                System.StringComparison.OrdinalIgnoreCase))";
            TestPropertyFunction(propertyFunction,
                                "X", "test.designer.cs", "4");
        }

        [Fact]
        public void PropertyFunctionVersionParse()
        {
            TestPropertyFunction(@"$([System.Version]::Parse('$(X)').ToString(1))", "X", "4.0", "4");
        }

        [Fact]
        public void PropertyFunctionGuidNewGuid()
        {
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(new PropertyDictionary<ProjectPropertyInstance>(), FileSystems.Default);

            string result = expander.ExpandIntoStringLeaveEscaped("$([System.Guid]::NewGuid())", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.True(Guid.TryParse(result, out Guid guid));
        }

        [Theory]
        [InlineData("NonExistingFeature", "Undefined")]
        [InlineData("EvaluationContext_SharedSDKCachePolicy", "Available")]
        public void PropertyFunctionCheckFeatureAvailability(string featureName, string availability)
        {
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(new PropertyDictionary<ProjectPropertyInstance>(), FileSystems.Default);

            var result = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::CheckFeatureAvailability({featureName}))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(availability, result);
        }

        [Theory]
        [InlineData("\u0074\u0068\u0069\u0073\u002a\u3407\ud840\udc60\ud86a\ude30\ud86e\udc0a\ud86e\udda0\ud879\udeae\u2fd5\u0023", 2, 10, "is________")]
        [InlineData("\ud83d\udc68\u200d\ud83d\udc68\u200d\ud83d\udc66\u200d\ud83d\udc66\ud83d\udc68\u200d\ud83d\udc68\u200d\ud83d\udc66\u200d\ud83d\udc66\u002e\u0070\u0072\u006f\u006a", 0, 8, "________")]
        public void SubstringByAsciiChars(string featureName, int start, int length, string expected)
        {
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(new PropertyDictionary<ProjectPropertyInstance>(), FileSystems.Default);

            var result = expander.ExpandIntoStringLeaveEscaped($"$([MSBuild]::SubstringByAsciiChars({featureName}, {start}, {length}))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            Assert.Equal(expected, result);
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetCurrentToolsDirectory()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetCurrentToolsDirectory())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetCurrentToolsDirectory()));
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetToolsDirectory32()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetToolsDirectory32())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetToolsDirectory32()));
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetToolsDirectory64()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetToolsDirectory64())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetToolsDirectory64()));
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetMSBuildSDKsPath()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetMSBuildSDKsPath())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetMSBuildSDKsPath()));
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetVsInstallRoot()
        {
            string vsInstallRoot = EscapingUtilities.Escape(IntrinsicFunctions.GetVsInstallRoot());

            vsInstallRoot ??= "";

            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetVsInstallRoot())", "X", "_", vsInstallRoot);
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetMSBuildExtensionsPath()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetMSBuildExtensionsPath())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetMSBuildExtensionsPath()));
        }

        [Fact]
        public void PropertyFunctionIntrinsicFunctionGetProgramFiles32()
        {
            TestPropertyFunction("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::GetProgramFiles32())", "X", "_", EscapingUtilities.Escape(IntrinsicFunctions.GetProgramFiles32()));
        }

        [Fact]
        public void PropertyFunctionStringArrayIndexerGetter()
        {
            TestPropertyFunction("$(prop.Split('-')[0])", "prop", "x-y-z", "x");
        }

        [Fact]
        public void PropertyFunctionSubstring1()
        {
            TestPropertyFunction("$(prop.Substring(2))", "prop", "abcdef", "cdef");
        }

        [Fact]
        public void PropertyFunctionSubstring2()
        {
            TestPropertyFunction("$(prop.Substring(2, 3))", "prop", "abcdef", "cde");
        }

        [Fact]
        public void PropertyFunctionStringGetChars()
        {
            TestPropertyFunction("$(prop[0])", "prop", "461", "4");
        }

        [Fact]
        public void PropertyFunctionStringGetCharsError()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                TestPropertyFunction("$(prop[5])", "prop", "461", "4");
            });
        }

        [Fact]
        public void PropertyFunctionStringPadLeft1()
        {
            TestPropertyFunction("$(prop.PadLeft(2))", "prop", "x", " x");
        }

        [Fact]
        public void PropertyFunctionStringPadLeft2()
        {
            TestPropertyFunction("$(prop.PadLeft(2, '0'))", "prop", "x", "0x");
        }

        [Fact]
        public void PropertyFunctionStringPadLeftComplex()
        {
            TestPropertyFunction("$(prop.PadLeft($([MSBuild]::Multiply(1, 2)), '0'))", "prop", "x", "0x");
        }

        [Fact]
        public void PropertyFunctionStringPadLeftChar()
        {
            TestPropertyFunction("$(VersionSuffixBuildOfTheDay.PadLeft(3, $([System.Convert]::ToChar(`0`))))", "VersionSuffixBuildOfTheDay", "4", "004");
        }

        [Fact]
        public void PropertyFunctionStringPadRight1()
        {
            TestPropertyFunction("$(prop.PadRight(2))", "prop", "x", "x ");
        }

        [Fact]
        public void PropertyFunctionStringPadRight2()
        {
            TestPropertyFunction("$(prop.PadRight(2, '0'))", "prop", "x", "x0");
        }

        [Fact]
        public void PropertyFunctionStringTrimEndCharArray()
        {
            TestPropertyFunction("$(prop.TrimEnd('.0123456789'))", "prop", "net461", "net");
        }

        [Fact]
        public void PropertyFunctionStringTrimStart()
        {
            TestPropertyFunction("$(X.TrimStart('vV'))", "X", "v40", "40");
        }

        [Fact]
        public void PropertyFunctionStringTrimStartNoQuotes()
        {
            TestPropertyFunction("$(X.TrimStart(vV))", "X", "v40", "40");
        }

        [Fact]
        public void PropertyFunctionStringTrimEnd1()
        {
            TestPropertyFunction("$(prop.TrimEnd('a'))", "prop", "netaa", "net");
        }

        // https://github.com/dotnet/msbuild/issues/2882
        [Fact]
        public void PropertyFunctionMathMaxOverflow()
        {
            TestPropertyFunction("$([System.Math]::Max($(X), 0))", "X", "-2010", "0");
        }

        [Fact]
        public void PropertyFunctionStringTrimEnd2()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                TestPropertyFunction("$(prop.TrimEnd('a', 'b'))", "prop", "stringab", "string");
            });
        }

        [Fact]
        public void PropertyFunctionMathMin()
        {
            TestPropertyFunction("$([System.Math]::Min($(X), 20))", "X", "30", "20");
        }

        [Fact]
        public void PropertyFunctionMSBuildAddIntegerLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Add($(X), 5))", "X", "7", "12");
        }

        [Fact]
        public void PropertyFunctionMSBuildAddRealLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Add($(X), 0.5))", "X", "7", "7.5");
        }

        [Fact]
        public void PropertyFunctionMSBuildAddIntegerOverflow()
        {
            // Overflow wrapping - result exceeds size of long
            string expected = "-9223372036854775808";
            TestPropertyFunction("$([MSBuild]::Add($(X), 1))", "X", long.MaxValue.ToString(), expected);
        }

        [Fact]
        [UseInvariantCulture]
        public void PropertyFunctionMSBuildAddRealArgument()
        {
            // string argument is an integer that exceeds the size of long.
            double value = long.MaxValue + 1.0;
            double expected = value + 1.0;
            TestPropertyFunction("$([MSBuild]::Add($(X), 1))", "X", value.ToString(), expected.ToString());
        }

        [Fact]
        public void PropertyFunctionMSBuildAddComplex()
        {
            TestPropertyFunction("$([MSBuild]::Add($(X), $([MSBuild]::Add(2, 3))))", "X", "7", "12");
        }

        [Fact]
        public void PropertyFunctionMSBuildSubtractIntegerLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Subtract($(X), 20100000))", "X", "20100042", "42");
        }

        [Fact]
        public void PropertyFunctionMSBuildSubtractRealLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Subtract($(X), 20100000.0))", "X", "20100042", "42");
        }

        [Fact]
        public void PropertyFunctionMSBuildSubtractIntegerMaxValue()
        {
            // If the double overload is used, there will be a rounding error.
            string expected = "1";
            TestPropertyFunction("$([MSBuild]::Subtract($(X), 9223372036854775806))", "X", long.MaxValue.ToString(), expected);
        }

        [Fact]
        public void PropertyFunctionMSBuildMultiplyIntegerLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Multiply($(X), 8800))", "X", "2", "17600");
        }

        [Fact]
        public void PropertyFunctionMSBuildMultiplyRealLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Multiply($(X), 1.5))", "X", "2", "3");
        }

        [Fact]
        public void PropertyFunctionMSBuildMultiplyIntegerOverflow()
        {
            // Overflow - result exceeds size of long
            string expected = "-2";
            TestPropertyFunction("$([MSBuild]::Multiply($(X), 2))", "X", long.MaxValue.ToString(), expected);
        }

        [Fact]
        public void PropertyFunctionMSBuildMultiplyComplex()
        {
            TestPropertyFunction("$([MSBuild]::Multiply($(X), $([MSBuild]::Multiply(1, 8800))))", "X", "2", "17600");
        }

        [Fact]
        public void PropertyFunctionMSBuildDivideIntegerLiteral()
        {
            string expected = "6";
            TestPropertyFunction("$([MSBuild]::Divide($(X), 10000))", "X", "65536", expected);
        }

        [Fact]
        public void PropertyFunctionMSBuildDivideRealLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Divide($(X), 10000.0))", "X", "65536", "6.5536");
        }

        [Fact]
        public void PropertyFunctionMSBuildModuloIntegerLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Modulo($(X), 3))", "X", "10", "1");
        }

        [Fact]
        public void PropertyFunctionMSBuildModuloRealLiteral()
        {
            TestPropertyFunction("$([MSBuild]::Modulo($(X), 3.0))", "X", "10", "1");
        }

        [Fact]
        public void PropertyFunctionConvertToString()
        {
            TestPropertyFunction("$([System.Convert]::ToString(`.`))", "_", "_", ".");
        }

        [Fact]
        public void PropertyFunctionConvertToInt32()
        {
            TestPropertyFunction("$([System.Convert]::ToInt32(42))", "_", "_", "42");
        }

        [Fact]
        public void PropertyFunctionToCharArray()
        {
            TestPropertyFunction("$([System.Convert]::ToString(`.`).ToCharArray())", "_", "_", ".");
        }

        [Fact]
        public void PropertyFunctionStringArrayGetValue()
        {
            TestPropertyFunction("$(X.Split($([System.Convert]::ToString(`.`).ToCharArray())).GetValue($([System.Convert]::ToInt32(0))))", "X", "ab.cd", "ab");
        }

        /// <summary>
        /// Test that Char.IsDigit fast-path works correctly
        /// </summary>
        [Theory]
        // Test with digit characters - single char version
        [InlineData("$([System.Char]::IsDigit('0'))", "True")]
        [InlineData("$([System.Char]::IsDigit('5'))", "True")]
        [InlineData("$([System.Char]::IsDigit('9'))", "True")]
        // Test with non-digit characters - single char version
        [InlineData("$([System.Char]::IsDigit('a'))", "False")]
        [InlineData("$([System.Char]::IsDigit(' '))", "False")]
        [InlineData("$([System.Char]::IsDigit('/'))", "False")]
        [InlineData("$([System.Char]::IsDigit(':'))", "False")]
        // Test with string and index version
        [InlineData("$([System.Char]::IsDigit('abc123def', 3))", "True")]
        [InlineData("$([System.Char]::IsDigit('abc123def', 4))", "True")]
        [InlineData("$([System.Char]::IsDigit('abc123def', 5))", "True")]
        [InlineData("$([System.Char]::IsDigit('abc123def', 0))", "False")]
        [InlineData("$([System.Char]::IsDigit('abc123def', 2))", "False")]
        [InlineData("$([System.Char]::IsDigit('hello789', 5))", "True")]
        public void PropertyFunctionCharIsDigit(string expression, string expected)
        {
            TestPropertyFunction(expression, "dummy", "", expected);
        }

        [Fact]
        public void PropertyFunction_ReplaceDoesNotCallRegexReplace()
        {
            // Regression test for https://github.com/dotnet/msbuild/issues/12923

            var properties = new PropertyDictionary<ProjectProperty>();
            var expander = new Expander<ProjectProperty, ProjectItem>(properties, FileSystems.Default);

            Should.Throw<InvalidProjectFileException>(() =>
            {
                string result = expander.ExpandIntoStringLeaveEscaped(
                    "$([System.TimeSpan]::Replace('abc_123_ghi', '\\d+', 'def'))",
                    ExpanderOptions.ExpandProperties,
                    MockElementLocation.Instance);

                result.ShouldNotBe("abc_def_ghi");
            });
        }

        private void TestPropertyFunction(string expression, string propertyName, string propertyValue, string expected)
        {
            var properties = new PropertyDictionary<ProjectPropertyInstance>();
            properties.Set(ProjectPropertyInstance.Create(propertyName, propertyValue));
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(properties, FileSystems.Default);
            string result = expander.ExpandIntoStringLeaveEscaped(expression, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
            result.ShouldBe(expected);
        }

        [Theory]
        [InlineData("net6.0", "netstandard2.0", "")]
        [InlineData("net6.0-windows", "netstandard2.0", "")]
        [InlineData("net6.0-windows", "net6.0", "net6.0-windows")]
        [InlineData("netstandard2.0;net6.0", "net6.0", "net6.0")]
        [InlineData("netstandard2.0;net6.0-windows", "net6.0", "net6.0-windows")]
        [InlineData("netstandard2.0;net6.0-windows", "net6.0;netstandard2.0;net472", "netstandard2.0%3bnet6.0-windows")]
        [InlineData("netstandard2.0;net472", "net6.0;netstandard2.0;net472", "netstandard2.0%3bnet472")]
        public void PropertyFunctionFilterTargetFrameworks(string incoming, string filter, string expected)
        {
            TestPropertyFunction($"$([MSBuild]::FilterTargetFrameworks('{incoming}', '{filter}'))", "_", "_", expected);
        }

        [Fact]
        public void ExpandItemVectorFunctions_GetPathsOfAllDirectoriesAbove()
        {
            // Directory structure:
            // <temp>\
            //    alpha\
            //        .proj
            //        One.cs
            //        beta\
            //            Two.cs
            //            Three.cs
            //        gamma\
            using (var env = TestEnvironment.Create())
            {
                var root = env.CreateFolder();

                var alpha = root.CreateDirectory("alpha");
                var projectFile = env.CreateFile(alpha, ".proj",
                    @"<Project>
  <ItemGroup>
    <Compile Include=""One.cs"" />
    <Compile Include=""beta\Two.cs"" />
    <Compile Include=""beta\Three.cs"" />
  </ItemGroup>
  <ItemGroup>
    <MyDirectories Include=""@(Compile->GetPathsOfAllDirectoriesAbove())"" />
  </ItemGroup>
</Project>");

                var beta = alpha.CreateDirectory("beta");
                var gamma = alpha.CreateDirectory("gamma");

                ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                ICollection<ProjectItemInstance> myDirectories = projectInstance.GetItems("MyDirectories");

                var includes = myDirectories.Select(i => i.EvaluatedInclude);
                includes.ShouldBeUnique();
                includes.ShouldContain(root.Path);
                includes.ShouldContain(alpha.Path);
                includes.ShouldContain(beta.Path);
                includes.ShouldNotContain(gamma.Path);
            }
        }

        [Fact]
        public void ExpandItemVectorFunctions_GetPathsOfAllDirectoriesAbove_ReturnCanonicalPaths()
        {
            // Directory structure:
            // <temp>\
            //    alpha\
            //        .proj
            //        One.cs
            //        beta\
            //            Two.cs
            //    gamma\
            //        Three.cs
            using (var env = TestEnvironment.Create())
            {
                var root = env.CreateFolder();

                var alpha = root.CreateDirectory("alpha");
                var projectFile = env.CreateFile(alpha, ".proj",
                    @"<Project>
  <ItemGroup>
    <Compile Include=""One.cs"" />
    <Compile Include=""beta\Two.cs"" />
    <Compile Include=""..\gamma\Three.cs"" />
  </ItemGroup>
  <ItemGroup>
    <MyDirectories Include=""@(Compile->GetPathsOfAllDirectoriesAbove())"" />
  </ItemGroup>
</Project>");

                var beta = alpha.CreateDirectory("beta");
                var gamma = root.CreateDirectory("gamma");

                ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                ICollection<ProjectItemInstance> myDirectories = projectInstance.GetItems("MyDirectories");

                var includes = myDirectories.Select(i => i.EvaluatedInclude);
                includes.ShouldBeUnique();
                includes.ShouldContain(root.Path);
                includes.ShouldContain(alpha.Path);
                includes.ShouldContain(beta.Path);
                includes.ShouldContain(gamma.Path);
            }
        }

        [Fact]
        public void ExpandItemVectorFunctions_Combine()
        {
            using (var env = TestEnvironment.Create())
            {
                var root = env.CreateFolder();

                var projectFile = env.CreateFile(root, ".proj",
                    @"<Project>
  <ItemGroup>
    <MyDirectory Include=""Alpha;Beta;Alpha\Gamma"" />
  </ItemGroup>
  <ItemGroup>
    <Squiggle Include=""@(MyDirectory->Combine('.squiggle'))"" />
  </ItemGroup>
</Project>");

                ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                ICollection<ProjectItemInstance> squiggles = projectInstance.GetItems("Squiggle");

                var expectedAlphaSquigglePath = Path.Combine("Alpha", ".squiggle");
                var expectedBetaSquigglePath = Path.Combine("Beta", ".squiggle");
                var expectedAlphaGammaSquigglePath = Path.Combine("Alpha", "Gamma", ".squiggle");
                squiggles.Select(i => i.EvaluatedInclude).ShouldBe(new[]
                {
                    expectedAlphaSquigglePath,
                    expectedBetaSquigglePath,
                    expectedAlphaGammaSquigglePath
                }, Case.Insensitive);
            }
        }

        [Fact]
        public void ExpandItemVectorFunctions_Exists_Files()
        {
            // Directory structure:
            // <temp>\
            //    .proj
            //    alpha\
            //        One.cs   // exists
            //        Two.cs   // does not exist
            //        Three.cs // exists
            //        Four.cs  // does not exist
            using (var env = TestEnvironment.Create())
            {
                var root = env.CreateFolder();

                var projectFile = env.CreateFile(root, ".proj",
                    @"<Project>
  <ItemGroup>
    <PotentialCompile Include=""alpha\One.cs"" />
    <PotentialCompile Include=""alpha\Two.cs"" />
    <PotentialCompile Include=""alpha\Three.cs"" />
    <PotentialCompile Include=""alpha\Four.cs"" />
  </ItemGroup>
  <ItemGroup>
    <Compile Include=""@(PotentialCompile->Exists())"" />
  </ItemGroup>
</Project>");

                var alpha = root.CreateDirectory("alpha");
                var one = alpha.CreateFile("One.cs");
                var three = alpha.CreateFile("Three.cs");

                ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                ICollection<ProjectItemInstance> squiggleItems = projectInstance.GetItems("Compile");

                var alphaOnePath = Path.Combine("alpha", "One.cs");
                var alphaThreePath = Path.Combine("alpha", "Three.cs");
                squiggleItems.Select(i => i.EvaluatedInclude).ShouldBe(new[] { alphaOnePath, alphaThreePath }, Case.Insensitive);
            }
        }

        [Fact]
        public void ExpandItemVectorFunctions_Exists_Directories()
        {
            // Directory structure:
            // <temp>\
            //    .proj
            //    alpha\
            //        beta\    // exists
            //        gamma\   // does not exist
            //        delta\   // exists
            //        epsilon\ // does not exist
            using (var env = TestEnvironment.Create())
            {
                var root = env.CreateFolder();

                var projectFile = env.CreateFile(root, ".proj",
                    @"<Project>
  <ItemGroup>
    <PotentialDirectory Include=""alpha\beta"" />
    <PotentialDirectory Include=""alpha\gamma"" />
    <PotentialDirectory Include=""alpha\delta"" />
    <PotentialDirectory Include=""alpha\epsilon"" />
  </ItemGroup>
  <ItemGroup>
    <MyDirectory Include=""@(PotentialDirectory->Exists())"" />
  </ItemGroup>
</Project>");

                var alpha = root.CreateDirectory("alpha");
                var beta = alpha.CreateDirectory("beta");
                var delta = alpha.CreateDirectory("delta");

                ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                ICollection<ProjectItemInstance> squiggleItems = projectInstance.GetItems("MyDirectory");

                var alphaBetaPath = Path.Combine("alpha", "beta");
                var alphaDeltaPath = Path.Combine("alpha", "delta");
                squiggleItems.Select(i => i.EvaluatedInclude).ShouldBe(new[] { alphaBetaPath, alphaDeltaPath }, Case.Insensitive);
            }
        }

        [Fact]
        public void ExpandItem_ConvertToStringUsingInvariantCultureForNumberData()
        {
            var currentThread = Thread.CurrentThread;
            var originalCulture = currentThread.CurrentCulture;
            var originalUICulture = currentThread.CurrentUICulture;

            try
            {
                var svSECultureInfo = new CultureInfo("sv-SE");
                using (var env = TestEnvironment.Create())
                {
                    currentThread.CurrentCulture = svSECultureInfo;
                    currentThread.CurrentUICulture = svSECultureInfo;
                    var root = env.CreateFolder();

                    var projectFile = env.CreateFile(root, ".proj",
                        @"<Project>

  <PropertyGroup>
    <_value>$([MSBuild]::Subtract(0, 1))</_value>
    <_otherValue Condition=""'$(_value)' &gt;= -1"">test-value</_otherValue>
  </PropertyGroup>
  <Target Name=""Build"" />
</Project>");
                    ProjectInstance projectInstance = new ProjectInstance(projectFile.Path);
                    projectInstance.GetPropertyValue("_value").ShouldBe("-1");
                    projectInstance.GetPropertyValue("_otherValue").ShouldBe("test-value");
                }
            }
            finally
            {
                currentThread.CurrentCulture = originalCulture;
                currentThread.CurrentUICulture = originalUICulture;
            }
        }

        [Theory]
        [InlineData("getType")]
        [InlineData("GetType")]
        [InlineData("gettype")]
        public void GetTypeMethod_ShouldNotBeAllowed(string methodName)
        {
            var currentThread = Thread.CurrentThread;
            var originalCulture = currentThread.CurrentCulture;
            var originalUICulture = currentThread.CurrentUICulture;
            var enCultureInfo = new CultureInfo("en");

            try
            {
                currentThread.CurrentCulture = enCultureInfo;
                currentThread.CurrentUICulture = enCultureInfo;

                using (var env = TestEnvironment.Create())
                {
                    var root = env.CreateFolder();

                    var projectFile = env.CreateFile(root, ".proj",
                        @$"<Project>
            <PropertyGroup>
                <foo>aa</foo>
                <typeval>$(foo.{methodName}().FullName)</typeval>
            </PropertyGroup>
        </Project>");
                    var exception = Should.Throw<InvalidProjectFileException>(() =>
                    {
                        new ProjectInstance(projectFile.Path);
                    });
                    exception.BaseMessage.ShouldContain($"The function \"{methodName}\" on type \"System.String\" is not available for execution as an MSBuild property function.");
                }
            }
            finally
            {
                currentThread.CurrentCulture = originalCulture;
                currentThread.CurrentUICulture = originalUICulture;
            }
        }

        [Theory]
        [InlineData("getType")]
        [InlineData("GetType")]
        [InlineData("gettype")]
        public void GetTypeMethod_ShouldBeAllowed_EnabledByEnvVariable(string methodName)
        {
            using (var env = TestEnvironment.Create())
            {
                // This is the one test that vets the environment-variable opt-in actually flows through
                // to the feature check. Mimic a prior test having set the AppContext switch (which cannot
                // be returned to "unset" via the public API), then clear it reflectively so FeatureSwitches
                // falls back to the variable. Doing both makes the test deterministic regardless of test
                // ordering and self-validates the reflective unset on every runtime (.NET Core and .NET
                // Framework store the switch in different internal fields).
                AppContext.SetSwitch("Microsoft.Build.EnableAllPropertyFunctions", false);
                UnsetAppContextSwitch("Microsoft.Build.EnableAllPropertyFunctions");
                env.SetEnvironmentVariable("MSBUILDENABLEALLPROPERTYFUNCTIONS", "1");
                var root = env.CreateFolder();

                var projectFile = env.CreateFile(root, ".proj",
                    @$"<Project>
    <PropertyGroup>
        <foo>aa</foo>
        <typeval>$(foo.{methodName}().FullName)</typeval>
    </PropertyGroup>
</Project>");
                Should.NotThrow(() =>
                {
                    new ProjectInstance(projectFile.Path);
                });
            }
        }

        [Theory]
        [InlineData("$([System.Version]::Parse('17.12.11.10').ToString(2))")]
        [InlineData("$([System.Text.RegularExpressions.Regex]::Replace('abc123def', 'abc', ''))")]
        [InlineData("$([System.String]::new('Hi').Equals('Hello'))")]
        [InlineData("$([System.IO.Path]::GetFileNameWithoutExtension('C:\\folder\\file.txt'))")]
        [InlineData("$([System.Int32]::new(123).ToString('mm')")]
        [InlineData("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::NormalizeDirectory('C:/folder1/./folder2/'))")]
        [InlineData("$([Microsoft.Build.Evaluation.IntrinsicFunctions]::IsOSPlatform('Windows'))")]
        public void FastPathValidationTest(string methodInvocationMetadata)
        {
            using (var env = TestEnvironment.Create())
            {
                // Setting this env variable allows to track if expander was using reflection for a function invocation.
                env.SetEnvironmentVariable("MSBuildLogPropertyFunctionsRequiringReflection", "1");

                var logger = new MockLogger();
                ILoggingService loggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
                loggingService.RegisterLogger(logger);
                var loggingContext = new MockLoggingContext(
                    loggingService,
                    new BuildEventContext(0, 0, BuildEventContext.InvalidProjectContextId, 0, 0));

                _ = new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                    new PropertyDictionary<ProjectPropertyInstance>(),
                    FileSystems.Default,
                    loggingContext)
                    .ExpandIntoStringLeaveEscaped(methodInvocationMetadata, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                string reflectionInfoPath = Path.Combine(Directory.GetCurrentDirectory(), "PropertyFunctionsRequiringReflection");

                // the fast path was successfully resolved without reflection.
                File.Exists(reflectionInfoPath).ShouldBeFalse();
            }
        }

        [Fact]
        public void PropertyFunctionRegisterBuildCheck()
        {
            using (var env = TestEnvironment.Create())
            {
                var logger = new MockLogger();
                ILoggingService loggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
                loggingService.RegisterLogger(logger);
                var loggingContext = new MockLoggingContext(
                    loggingService,
                    new BuildEventContext(0, 0, BuildEventContext.InvalidProjectContextId, 0, 0));
                var dummyAssemblyFile = env.CreateFile(env.CreateFolder(), "test.dll");

                var result = new Expander<ProjectPropertyInstance, ProjectItemInstance>(new PropertyDictionary<ProjectPropertyInstance>(), FileSystems.Default, loggingContext)
                    .ExpandIntoStringLeaveEscaped($"$([MSBuild]::RegisterBuildCheck({dummyAssemblyFile.Path}))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

                result.ShouldBe(Boolean.TrueString);
                _ = logger.AllBuildEvents.Select(be => be.ShouldBeOfType<BuildCheckAcquisitionEventArgs>());
                logger.AllBuildEvents.Count.ShouldBe(1);
            }
        }

        /// <summary>
        /// Test for issue where chained item functions with empty results incorrectly evaluate as non-empty in conditions
        /// </summary>
        [Fact]
        public void ChainedItemFunctionEmptyResultInCondition()
        {
            string content = @"
<Project>
  <Target Name='Test'>
    <ItemGroup>
      <TestItem Include='Test1' Foo='Bar' />
      <TestItem Include='Test2' />
    </ItemGroup>

    <!-- This should be empty because Test1 has Foo='Bar', not 'Baz' -->
    <PropertyGroup Condition=""'@(TestItem->WithMetadataValue('Identity', 'Test1')->WithMetadataValue('Foo', 'Baz'))' == ''"">
      <EmptyResult>TRUE</EmptyResult>
    </PropertyGroup>

    <Message Text='EmptyResult=$(EmptyResult)' Importance='high' />
  </Target>
</Project>
            ";

            MockLogger log = Helpers.BuildProjectWithNewOMExpectSuccess(content);

            // The chained WithMetadataValue should return empty, so the condition should be true and EmptyResult should be set
            log.AssertLogContains("EmptyResult=TRUE");
        }

        #region System.IO.File/Directory relative path resolution in -mt mode

        /// <summary>
        /// TransientTestState that saves/restores <see cref="FileUtilities.CurrentThreadWorkingDirectory"/>.
        /// </summary>
        private sealed class TransientThreadWorkingDirectory : TransientTestState
        {
            private readonly string _originalValue;

            public TransientThreadWorkingDirectory(string newWorkingDirectory)
            {
                _originalValue = FileUtilities.CurrentThreadWorkingDirectory;
                FileUtilities.CurrentThreadWorkingDirectory = newWorkingDirectory;
            }

            public override void Revert()
            {
                FileUtilities.CurrentThreadWorkingDirectory = _originalValue;
            }
        }

        /// <summary>
        /// TransientTestState that flips the EnableAllPropertyFunctions AppContext switch on and restores
        /// its original value on revert (deterministic; does not stick across tests).
        /// </summary>
        private sealed class TransientEnableAllPropertyFunctions : TransientTestState
        {
            private readonly bool _original;

            public TransientEnableAllPropertyFunctions()
            {
                AppContext.TryGetSwitch("Microsoft.Build.EnableAllPropertyFunctions", out _original);
                AppContext.SetSwitch("Microsoft.Build.EnableAllPropertyFunctions", true);
            }

            public override void Revert() => AppContext.SetSwitch("Microsoft.Build.EnableAllPropertyFunctions", _original);
        }

        /// <summary>
        /// Returns an AppContext switch to the "unset" state so that the FeatureSwitches check falls
        /// back to the environment variable. AppContext can only set a switch true or false (never
        /// unset), so the entry is removed reflectively from the runtime's private switch table. The
        /// backing field differs by runtime (.NET Core uses `s_switches`, .NET Framework uses
        /// `s_switchMap`), so this scans the non-public static dictionaries and clears the key from
        /// whichever one holds it rather than hard-coding a field name.
        /// </summary>
        private static void UnsetAppContextSwitch(string switchName)
        {
            foreach (FieldInfo field in typeof(AppContext).GetFields(BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (field.GetValue(null) is IDictionary switches)
                {
                    lock (switches)
                    {
                        if (switches.Contains(switchName))
                        {
                            switches.Remove(switchName);
                            return;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Helper: expand a property function expression with CurrentThreadWorkingDirectory set,
        /// simulating -mt mode where Environment.CurrentDirectory may point elsewhere.
        /// </summary>
        private string ExpandWithThreadWorkingDirectory(TestEnvironment env, string expression, string workingDir, string wrongDir = null)
        {
            env.WithTransientTestState(new TransientThreadWorkingDirectory(workingDir));
            if (wrongDir != null)
            {
                env.SetCurrentDirectory(wrongDir);
            }

            var pg = new PropertyDictionary<ProjectPropertyInstance>();
            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(pg, FileSystems.Default);
            return expander.ExpandIntoStringLeaveEscaped(expression, ExpanderOptions.ExpandProperties, MockElementLocation.Instance);
        }

        /// <summary>
        /// Helper: set the process current directory and return it as the OS reports it. On macOS the test
        /// temp folder is reached through a symlink (/var -> /private/var), and only the reported form matches
        /// what resolution against the process current directory produces, so tests that compare -mt output
        /// against non-mt output must build both sides from this rather than from the TestEnvironment path.
        /// </summary>
        private static string SetCurrentDirectoryCanonical(TestEnvironment env, string path)
        {
            env.SetCurrentDirectory(path);
            return Directory.GetCurrentDirectory();
        }

        // =====================================================================
        // Category A: -mt mode tests for default-allowed File methods
        // =====================================================================

        [Fact]
        public void NormalizePath_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::NormalizePath('obj', 'file.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "obj", "file.txt"));
        }

        [Fact]
        public void NormalizePath_ParentSegment_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::NormalizePath('obj', '..', 'file.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "file.txt"));
        }

        [UnixOnlyFact]
        public void NormalizePath_BackslashRootedPath_MatchesNonMultithreadedResult()
        {
            using var env = TestEnvironment.Create(_output);
            var projectDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            // Baseline: non-mt mode, where the process current directory is the project directory.
            string projectDirPath = SetCurrentDirectoryCanonical(env, projectDir.Path);
            string expected = IntrinsicFunctions.NormalizePath(@"\tmp\file.txt");

            // -mt mode must agree: on Unix a backslash is an ordinary filename character, so resolution
            // must not normalize separators or it would silently point at a different file.
            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([MSBuild]::NormalizePath('\tmp\file.txt'))", projectDirPath, wrongDir.Path);

            result.ShouldBe(expected);
        }

        [Fact]
        public void NormalizePath_BackslashSeparatedPath_MatchesNonMultithreadedResult()
        {
            using var env = TestEnvironment.Create(_output);
            var projectDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string projectDirPath = SetCurrentDirectoryCanonical(env, projectDir.Path);
            string expected = IntrinsicFunctions.NormalizePath(@"obj\..\file.txt");

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([MSBuild]::NormalizePath('obj\..\file.txt'))", projectDirPath, wrongDir.Path);

            result.ShouldBe(expected);
        }

        [Fact]
        public void MSBuildFileExists_BackslashSeparatedPath_MatchesNonMultithreadedResult()
        {
            using var env = TestEnvironment.Create(_output);
            var projectDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(projectDir.Path, "sub"));
            File.WriteAllText(Path.Combine(projectDir.Path, "sub", "marker.txt"), "x");

            // FileExistsNoThrow normalizes separators internally, so both non-mt and -mt must agree.
            env.SetCurrentDirectory(projectDir.Path);
            string expected = IntrinsicFunctions.FileExists(@"sub\marker.txt").ToString();

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([MSBuild]::FileExists('sub\marker.txt'))", projectDir.Path, wrongDir.Path);

            result.ShouldBe(expected);
        }

        [WindowsOnlyFact]
        public void NormalizePath_DriveRelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            string drive = Path.GetPathRoot(correctDir.Path).Substring(0, 2);

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([MSBuild]::NormalizePath('{drive}obj', 'file.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "obj", "file.txt"));
        }

        [Fact]
        public void NormalizePath_AbsolutePath_IgnoresThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var absoluteDir = env.CreateFolder(createFolder: true);

            string absolutePath = Path.Combine(absoluteDir.Path, "file.txt");
            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([MSBuild]::NormalizePath('{absolutePath}'))", correctDir.Path);

            result.ShouldBe(absolutePath);
        }

        [Fact]
        public void NormalizePath_WithoutThreadWorkingDirectory_UsesProcessWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var processDir = env.CreateFolder(createFolder: true);
            string processDirPath = SetCurrentDirectoryCanonical(env, processDir.Path);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::NormalizePath('obj', 'file.txt'))", null);

            result.ShouldBe(Path.Combine(processDirPath, "obj", "file.txt"));
        }

        [Fact]
        public void NormalizePath_EmptyPath_ThrowsArgumentException()
        {
            Should.Throw<ArgumentException>(() => IntrinsicFunctions.NormalizePath([]));
        }

        [Fact]
        public void NormalizePath_NullPathArray_ThrowsArgumentNullException()
        {
            Should.Throw<ArgumentNullException>(() => IntrinsicFunctions.NormalizePath((string[])null));
        }

        [Fact]
        public void NormalizePath_IllegalPath_ThrowsArgumentException()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            env.WithTransientTestState(new TransientThreadWorkingDirectory(correctDir.Path));

            // Resolution against the thread working directory intentionally swallows the invalid-path
            // exception (so that non-throwing intrinsics such as FileExists keep working); NormalizePath
            // is still expected to surface it, matching non-mt behavior.
            Should.Throw<ArgumentException>(() => IntrinsicFunctions.NormalizePath("bad\0path"));
        }

        [Fact]
        public void NormalizeDirectory_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::NormalizeDirectory('obj'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "obj") + Path.DirectorySeparatorChar);
        }

        [Fact]
        public void MSBuildFileExists_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "marker.txt"), "x");

            ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::FileExists('marker.txt'))", correctDir.Path, wrongDir.Path)
                .ShouldBe("True");
            ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::FileExists('absent.txt'))", correctDir.Path, wrongDir.Path)
                .ShouldBe("False");
        }

        [UnixOnlyFact]
        public void MSBuildFileExists_BackslashRootedPath_MatchesNonMultithreadedResult()
        {
            using var env = TestEnvironment.Create(_output);
            var projectDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            // FileExistsNoThrow normalizes separators internally, so on Unix '\tmp\x' is rooted by the
            // time the probe happens. Resolution must not treat it as relative to the project directory.
            Directory.CreateDirectory(Path.Combine(projectDir.Path, "tmp"));
            File.WriteAllText(Path.Combine(projectDir.Path, "tmp", "decoy.txt"), "x");

            env.SetCurrentDirectory(projectDir.Path);
            string expected = IntrinsicFunctions.FileExists(@"\tmp\decoy.txt").ToString();

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([MSBuild]::FileExists('\tmp\decoy.txt'))", projectDir.Path, wrongDir.Path);

            result.ShouldBe(expected);
        }

        [Fact]
        public void MSBuildDirectoryExists_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "obj"));

            ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::DirectoryExists('obj'))", correctDir.Path, wrongDir.Path)
                .ShouldBe("True");
            ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::DirectoryExists('absent'))", correctDir.Path, wrongDir.Path)
                .ShouldBe("False");
        }

        [Fact]
        public void GetDirectoryNameOfFileAbove_RelativeStartingDirectory_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "marker.txt"), "x");

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::GetDirectoryNameOfFileAbove('.', 'marker.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(correctDir.Path);
        }

        [Fact]
        public void GetPathOfFileAbove_RelativeStartingDirectory_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "marker.txt"), "x");

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([MSBuild]::GetPathOfFileAbove('marker.txt', '.'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "marker.txt"));
        }

        [Fact]
        public void RegisterBuildCheck_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            File.WriteAllText(Path.Combine(correctDir.Path, "check.dll"), string.Empty);

            var logger = new MockLogger();
            ILoggingService loggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            loggingService.RegisterLogger(logger);
            var loggingContext = new MockLoggingContext(
                loggingService,
                new BuildEventContext(0, 0, BuildEventContext.InvalidProjectContextId, 0, 0));

            env.WithTransientTestState(new TransientThreadWorkingDirectory(correctDir.Path));
            env.SetCurrentDirectory(wrongDir.Path);

            string result = new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                    new PropertyDictionary<ProjectPropertyInstance>(), FileSystems.Default, loggingContext)
                .ExpandIntoStringLeaveEscaped("$([MSBuild]::RegisterBuildCheck('check.dll'))", ExpanderOptions.ExpandProperties, MockElementLocation.Instance);

            result.ShouldBe(bool.TrueString);
            var acquisition = logger.AllBuildEvents.ShouldHaveSingleItem().ShouldBeOfType<BuildCheckAcquisitionEventArgs>();
            acquisition.AcquisitionPath.ShouldBe(Path.Combine(correctDir.Path, "check.dll"));
        }

        [Fact]
        public void MakeRelative_RelativeBaseDirectory_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            Directory.CreateDirectory(Path.Combine(correctDir.Path, "obj"));

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([MSBuild]::MakeRelative('obj', '{Path.Combine(correctDir.Path, "obj", "sub", "file.txt")}'))",
                correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine("sub", "file.txt"));
        }

        [Fact]
        public void MakeRelative_RelativeTarget_RemainsRelative()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([MSBuild]::MakeRelative('{wrongDir.Path}', 'sub/file.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe("sub/file.txt");
        }

        [Fact]
        public void PathGetFullPath_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            Directory.CreateDirectory(Path.Combine(correctDir.Path, "obj"));

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Path]::GetFullPath('obj'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "obj"));
        }

        [Fact]
        public void PathGetFullPath_EmptyPath_Throws()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();

            var expected = Should.Throw<ArgumentException>(() => Path.GetFullPath(string.Empty));
            var actual = Should.Throw<InvalidProjectFileException>(() => ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Path]::GetFullPath('$(UndefinedProperty)'))", correctDir.Path, wrongDir.Path));

            actual.BaseMessage.ShouldContain(expected.Message.Replace("\r\n", " "));
        }

        [Fact]
        public void PathGetFullPath_EmptyPath_ReturnsThreadWorkingDirectoryWhenWaveDisabled()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_15.ToString());
            ChangeWaves.ResetStateForTests();

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Path]::GetFullPath('$(UndefinedProperty)'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.GetFullPath(correctDir.Path));
        }

#if NET
        [Fact]
        public void PathGetRelativePath_RelativeBasePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.Path]::GetRelativePath('obj', '{Path.Combine(correctDir.Path, "bin", "file.txt")}'))",
                correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine("..", "bin", "file.txt"));
        }

        [Fact]
        public void PathGetRelativePath_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.Path]::GetRelativePath('{correctDir.Path}', 'bin/file.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine("bin", "file.txt"));
        }

        [Fact]
        public void PathExists_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            Directory.CreateDirectory(Path.Combine(correctDir.Path, "obj"));

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Path]::Exists('obj'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(bool.TrueString);
        }
#endif

        [WindowsOnlyFact]
        public void PathGetFullPath_DriveRelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            string drive = Path.GetPathRoot(correctDir.Path).Substring(0, 2);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", null);
            ChangeWaves.ResetStateForTests();

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.Path]::GetFullPath('{drive}obj'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(correctDir.Path, "obj"));
        }

        [WindowsOnlyFact]
        public void PathGetFullPath_DriveRelativePath_UsesProcessWorkingDirectoryWhenWaveDisabled()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            string drive = Path.GetPathRoot(correctDir.Path).Substring(0, 2);
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", ChangeWaves.Wave18_15.ToString());
            ChangeWaves.ResetStateForTests();

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.Path]::GetFullPath('{drive}obj'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe(Path.Combine(wrongDir.Path, "obj"));
        }

        [Fact]
        public void LogPropertyFunctionsRequiringReflection_WritesToThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);
            env.SetEnvironmentVariable("MSBuildLogPropertyFunctionsRequiringReflection", "1");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.Convert]::ToString(5))", correctDir.Path, wrongDir.Path);

            File.Exists(Path.Combine(correctDir.Path, "PropertyFunctionsRequiringReflection")).ShouldBeTrue();
            File.Exists(Path.Combine(wrongDir.Path, "PropertyFunctionsRequiringReflection")).ShouldBeFalse();
        }

        [Fact]
        public void FileSystemInfoConstructors_RelativePath_ResolveFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            correctDir.CreateFile("notes.txt", "correct");
            wrongDir.CreateFile("notes.txt", "wrong content");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.FileInfo]::new('notes.txt').Length)", correctDir.Path, wrongDir.Path).ShouldBe("7");
            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.DirectoryInfo]::new('.').FullName)", correctDir.Path, wrongDir.Path).ShouldBe(correctDir.Path);
        }

        [Fact]
        public void FileReadAllText_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "notes.txt"), "correct content");
            File.WriteAllText(Path.Combine(wrongDir.Path, "notes.txt"), "wrong content");

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::ReadAllText('notes.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe("correct content");
        }

        [Fact]
        public void FileExists_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "exists.txt"), "data");
            // Do NOT create the file in wrongDir

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::Exists('exists.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe("True");
        }

        [WindowsOnlyFact]
        public void FileGetAttributes_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "attrs.txt");
            File.WriteAllText(filePath, "data");

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([MSBuild]::BitwiseAnd(32,$([System.IO.File]::GetAttributes('attrs.txt'))))",
                correctDir.Path, wrongDir.Path);

            // FileAttributes.Archive = 32 — Windows-specific attribute
            result.ShouldBe("32");
        }

        [Fact]
        public void FileGetCreationTime_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "time.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetCreationTime(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetCreationTime('time.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void FileGetLastWriteTime_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "time.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetLastWriteTime(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetLastWriteTime('time.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void FileGetLastAccessTime_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "time.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetLastAccessTime(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetLastAccessTime('time.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        // =====================================================================
        // Category A: -mt mode tests for default-allowed Directory methods
        // =====================================================================

        [Fact]
        public void DirectoryExists_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "subdir"));
            // Do NOT create subdir in wrongDir

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::Exists('subdir'))", correctDir.Path, wrongDir.Path);

            result.ShouldBe("True");
        }

        [Fact]
        public void DirectoryGetParent_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "parent", "child"));

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([System.IO.Directory]::GetParent('parent\child'))", correctDir.Path, wrongDir.Path);

            result.ShouldNotBeNullOrEmpty();
            Path.GetFileName(result).ShouldBe("parent");
        }

        [Fact]
        public void DirectoryGetFiles_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string subDir = Path.Combine(correctDir.Path, "sub");
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(subDir, "a.txt"), "data");

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::GetFiles('sub'))", correctDir.Path, wrongDir.Path);

            // GetFiles returns string[], which MSBuild converts to a semicolon-separated string
            result.ShouldContain("a.txt");
        }

        [Fact]
        public void DirectoryGetDirectories_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "parent", "child"));

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::GetDirectories('parent'))", correctDir.Path, wrongDir.Path);

            result.ShouldContain("child");
        }

        [Fact]
        public void DirectoryGetLastWriteTime_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string subDir = Path.Combine(correctDir.Path, "sub");
            Directory.CreateDirectory(subDir);
            DateTime expected = Directory.GetLastWriteTime(subDir);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::GetLastWriteTime('sub'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void DirectoryGetLastAccessTime_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string subDir = Path.Combine(correctDir.Path, "sub");
            Directory.CreateDirectory(subDir);
            DateTime expected = Directory.GetLastAccessTime(subDir);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::GetLastAccessTime('sub'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        // =====================================================================
        // Category A+: Extended File methods (MSBUILDENABLEALLPROPERTYFUNCTIONS)
        // =====================================================================

        [Fact]
        public void FileReadAllLines_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "lines.txt"), "line1\nline2");
            File.WriteAllText(Path.Combine(wrongDir.Path, "lines.txt"), "wrong");

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::ReadAllLines('lines.txt'))", correctDir.Path, wrongDir.Path);

            result.ShouldContain("line1");
        }

        [Fact]
        public void FileReadAllBytes_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllBytes(Path.Combine(correctDir.Path, "data.bin"), [0x42]);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::ReadAllBytes('data.bin'))", correctDir.Path, wrongDir.Path);

            result.ShouldNotBeNullOrEmpty();
        }

        [Fact]
        public void FileWriteAllText_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::WriteAllText('output.txt', 'hello'))", correctDir.Path, wrongDir.Path);

            File.Exists(Path.Combine(correctDir.Path, "output.txt")).ShouldBeTrue();
            File.ReadAllText(Path.Combine(correctDir.Path, "output.txt")).ShouldBe("hello");
            File.Exists(Path.Combine(wrongDir.Path, "output.txt")).ShouldBeFalse();
        }

        [Fact]
        public void FileAppendAllText_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "append.txt"), "base");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::AppendAllText('append.txt', ' added'))", correctDir.Path, wrongDir.Path);

            File.ReadAllText(Path.Combine(correctDir.Path, "append.txt")).ShouldBe("base added");
        }

        [Fact]
        public void FileDelete_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string correctFile = Path.Combine(correctDir.Path, "todelete.txt");
            string wrongFile = Path.Combine(wrongDir.Path, "todelete.txt");
            File.WriteAllText(correctFile, "data");
            File.WriteAllText(wrongFile, "data");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::Delete('todelete.txt'))", correctDir.Path, wrongDir.Path);

            File.Exists(correctFile).ShouldBeFalse();
            File.Exists(wrongFile).ShouldBeTrue();
        }

        [Fact]
        public void FileGetCreationTimeUtc_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "utc.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetCreationTimeUtc(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetCreationTimeUtc('utc.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void FileGetLastWriteTimeUtc_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "utc.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetLastWriteTimeUtc(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetLastWriteTimeUtc('utc.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        [Fact]
        public void FileGetLastAccessTimeUtc_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(correctDir.Path, "utc.txt");
            File.WriteAllText(filePath, "data");
            DateTime expected = File.GetLastAccessTimeUtc(filePath);

            string result = ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::GetLastAccessTimeUtc('utc.txt'))", correctDir.Path, wrongDir.Path);

            DateTime.Parse(result).ShouldBe(expected, TimeSpan.FromSeconds(1));
        }

        // =====================================================================
        // Category A+: Extended Directory methods (MSBUILDENABLEALLPROPERTYFUNCTIONS)
        // =====================================================================

        [Fact]
        public void DirectoryCreateDirectory_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::CreateDirectory('newdir'))", correctDir.Path, wrongDir.Path);

            Directory.Exists(Path.Combine(correctDir.Path, "newdir")).ShouldBeTrue();
            Directory.Exists(Path.Combine(wrongDir.Path, "newdir")).ShouldBeFalse();
        }

        [Fact]
        public void DirectoryDelete_RelativePath_ResolvesFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "todel"));
            Directory.CreateDirectory(Path.Combine(wrongDir.Path, "todel"));

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::Delete('todel'))", correctDir.Path, wrongDir.Path);

            Directory.Exists(Path.Combine(correctDir.Path, "todel")).ShouldBeFalse();
            Directory.Exists(Path.Combine(wrongDir.Path, "todel")).ShouldBeTrue();
        }

        // =====================================================================
        // Category B: Regular mode (CurrentThreadWorkingDirectory = null)
        // =====================================================================

        [Fact]
        public void FileReadAllText_AbsolutePath_WorksWithoutThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var dir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(dir.Path, "abs.txt");
            File.WriteAllText(filePath, "absolute content");

            // CurrentThreadWorkingDirectory is null (regular mode)
            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.File]::ReadAllText('{filePath}'))", null);

            result.ShouldBe("absolute content");
        }

        [Fact]
        public void FileExists_AbsolutePath_WorksWithoutThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var dir = env.CreateFolder(createFolder: true);

            string filePath = Path.Combine(dir.Path, "abs.txt");
            File.WriteAllText(filePath, "data");

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.File]::Exists('{filePath}'))", null);

            result.ShouldBe("True");
        }

        [Fact]
        public void DirectoryExists_AbsolutePath_WorksWithoutThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var dir = env.CreateFolder(createFolder: true);

            string subDir = Path.Combine(dir.Path, "subdir");
            Directory.CreateDirectory(subDir);

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.Directory]::Exists('{subDir}'))", null);

            result.ShouldBe("True");
        }

        // =====================================================================
        // Category C: Absolute path passthrough (not mangled by resolution)
        // =====================================================================

        [Fact]
        public void FileReadAllText_AbsolutePath_NotMangledByThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var otherDir = env.CreateFolder(createFolder: true);

            string absFile = Path.Combine(otherDir.Path, "abs.txt");
            File.WriteAllText(absFile, "absolute content");

            // Even though CurrentThreadWorkingDirectory is set, absolute paths should pass through unchanged
            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.File]::ReadAllText('{absFile}'))", correctDir.Path);

            result.ShouldBe("absolute content");
        }

        [Fact]
        public void FileExists_AbsolutePath_NotMangledByThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            var correctDir = env.CreateFolder(createFolder: true);
            var otherDir = env.CreateFolder(createFolder: true);

            string absFile = Path.Combine(otherDir.Path, "abs.txt");
            File.WriteAllText(absFile, "data");

            string result = ExpandWithThreadWorkingDirectory(env,
                $"$([System.IO.File]::Exists('{absFile}'))", correctDir.Path);

            result.ShouldBe("True");
        }

        // =====================================================================
        // Category D: Multi-path method tests (Copy, Move with two relative paths)
        // =====================================================================

        [Fact]
        public void FileCopy_TwoRelativePaths_BothResolveFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "source.txt"), "copy me");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::Copy('source.txt', 'dest.txt'))", correctDir.Path, wrongDir.Path);

            File.Exists(Path.Combine(correctDir.Path, "dest.txt")).ShouldBeTrue();
            File.ReadAllText(Path.Combine(correctDir.Path, "dest.txt")).ShouldBe("copy me");
            File.Exists(Path.Combine(wrongDir.Path, "dest.txt")).ShouldBeFalse();
        }

        [Fact]
        public void FileMove_TwoRelativePaths_BothResolveFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            File.WriteAllText(Path.Combine(correctDir.Path, "movesrc.txt"), "move me");

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.File]::Move('movesrc.txt', 'movedst.txt'))", correctDir.Path, wrongDir.Path);

            File.Exists(Path.Combine(correctDir.Path, "movesrc.txt")).ShouldBeFalse();
            File.Exists(Path.Combine(correctDir.Path, "movedst.txt")).ShouldBeTrue();
            File.ReadAllText(Path.Combine(correctDir.Path, "movedst.txt")).ShouldBe("move me");
        }

        [Fact]
        public void DirectoryMove_TwoRelativePaths_BothResolveFromThreadWorkingDirectory()
        {
            using var env = TestEnvironment.Create(_output);
            env.WithTransientTestState(new TransientEnableAllPropertyFunctions());
            var correctDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            Directory.CreateDirectory(Path.Combine(correctDir.Path, "dirsrc"));

            ExpandWithThreadWorkingDirectory(env,
                "$([System.IO.Directory]::Move('dirsrc', 'dirdst'))", correctDir.Path, wrongDir.Path);

            Directory.Exists(Path.Combine(correctDir.Path, "dirsrc")).ShouldBeFalse();
            Directory.Exists(Path.Combine(correctDir.Path, "dirdst")).ShouldBeTrue();
        }

        // =====================================================================
        // Category E: Parent traversal test (../ relative paths)
        // =====================================================================

        [Fact]
        public void FileReadAllText_ParentTraversal_ResolvesCorrectly()
        {
            using var env = TestEnvironment.Create(_output);
            var rootDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            // Create structure: rootDir/sibling/file.txt, and set working dir to rootDir/subdir
            string siblingDir = Path.Combine(rootDir.Path, "sibling");
            string subDir = Path.Combine(rootDir.Path, "subdir");
            Directory.CreateDirectory(siblingDir);
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(siblingDir, "file.txt"), "traversal works");

            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([System.IO.File]::ReadAllText('../sibling/file.txt'))", subDir, wrongDir.Path);

            result.ShouldBe("traversal works");
        }

        // =====================================================================
        // Category F: FixFilePath ordering test (backslash parent traversal)
        // =====================================================================

        [Fact]
        public void FileReadAllText_BackslashParentTraversal_ResolvesCorrectly()
        {
            using var env = TestEnvironment.Create(_output);
            var rootDir = env.CreateFolder(createFolder: true);
            var wrongDir = env.CreateFolder(createFolder: true);

            string siblingDir = Path.Combine(rootDir.Path, "sibling");
            string subDir = Path.Combine(rootDir.Path, "subdir");
            Directory.CreateDirectory(siblingDir);
            Directory.CreateDirectory(subDir);
            File.WriteAllText(Path.Combine(siblingDir, "file.txt"), "backslash traversal works");

            // Use backslash separators (Windows-style) — FixFilePath must normalize before resolution
            string result = ExpandWithThreadWorkingDirectory(env,
                @"$([System.IO.File]::ReadAllText('..\\sibling\\file.txt'))", subDir, wrongDir.Path);

            result.ShouldBe("backslash traversal works");
        }

        // On non-Windows platforms, paths are adjusted only when they resolve beneath an existing file or directory.
        private static string EmulateUnixPathAdjustment(string value, HashSet<string> existingDirectories)
        {
            int index = value.IndexOf('\\');

            if (index == -1)
            {
                return value;
            }

            return existingDirectories.Contains(value.Substring(0, index)) ? value.Replace('\\', '/') : value;
        }

        // On Windows platforms, file paths are not adjusted.
        private static string WindowsPathAdjustment(string value) => value;

        private static Func<string, string> GetPathAdjuster(bool emulateUnix, HashSet<string> existingDirectories) =>
            emulateUnix ? value => EmulateUnixPathAdjustment(value, existingDirectories) : WindowsPathAdjustment;

        [Theory]
        [InlineData(true, "a/b")]
        [InlineData(false, @"a\b")]
        public void FilePathAdjusterControlsExpansion(bool emulateUnix, string expected)
        {
            ProjectInstance project = ProjectHelpers.CreateEmptyProjectInstance();

            var itemsByType = new ItemDictionary<ProjectItemInstance>();
            itemsByType.ImportItems([
                new ProjectItemInstance(project, "i", "a", project.FullPath),
                new ProjectItemInstance(project, "i", "b", project.FullPath),
            ]);

            var expander = new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                new PropertyDictionary<ProjectPropertyInstance>(),
                itemsByType,
                new StringMetadataTable(new Dictionary<string, string>()),
                FileSystems.Default,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                GetPathAdjuster(emulateUnix, new HashSet<string> { "a" }));

            const string expression = @"@(i, '\')";

            expander.ExpandIntoStringAndUnescape(expression, ExpanderOptions.ExpandAll, MockElementLocation.Instance).ShouldBe(expected);
            expander.ExpandIntoTaskItemsLeaveEscaped(expression, ExpanderOptions.ExpandAll, MockElementLocation.Instance).ShouldHaveSingleItem().ItemSpec.ShouldBe(@"a\b");
        }

        [Fact]
        public void IntermediateExpansionPreservesItemizationBoundaries()
        {
            ExpanderTester tester = new ExpanderTester.Builder()
                .AddItem("i", "a")
                .AddItem("i", "b")
                .Create();

            IntermediateExpansion expansion = tester.ExpandIntoIntermediateExpansion("literal;@(i)");

            tester.ExpandIntoStringAndUnescape(expansion).ShouldBe("literal;a;b");
            tester.ExpandIntoTaskItemsLeaveEscaped(expansion).Select(item => item.ItemSpec).ShouldBe(["literal", "a", "b"]);
            Should.Throw<InvalidProjectFileException>(() => tester.ExpandIntoTaskItemsLeaveEscaped(tester.ExpandIntoIntermediateExpansion("literal@(i)")));
            Should.Throw<InvalidProjectFileException>(() => tester.ExpandIntoTaskItemsLeaveEscaped(tester.ExpandIntoIntermediateExpansion("@(i)@(i)")));
        }

        [Fact]
        public void IntermediateExpansionMatchesDirectExpansion()
        {
            string[] expressions =
            {
                "literal",
                ";a;;b;",
                "@(i)",
                "@(empty)",
                "literal;@(i)",
                "@(i, ',')",
                "@(i->'%(Identity);x')",
                "@(i->'%(Missing)')",
                "a%3Bb",
                "  @(i)  ",
                "$(semi)",
                "%(Culture)",
            };

            ExpanderTester tester = new ExpanderTester.Builder()
                .AddProperty("semi", "a;b")
                .AddMetadata("Culture", "en-US")
                .AddItem("i", "a", ("Marker", "first"))
                .AddItem("i", "b", ("Marker", "second"))
                .AddItem("j", "c")
                .Create();

            foreach (string expression in expressions)
            {
                string directString = tester.ExpandIntoStringAndUnescape(expression);
                IntermediateExpansion intermediate = tester.ExpandIntoIntermediateExpansion(expression);
                IList<TaskItem> directItems = tester.ExpandIntoTaskItemsLeaveEscaped(expression);
                IList<TaskItem> intermediateItems = tester.ExpandIntoTaskItemsLeaveEscaped(intermediate);

                tester.ExpandIntoStringAndUnescape(intermediate).ShouldBe(directString, expression);
                AssertEquivalentTaskItems(directItems, intermediateItems, expression);
            }
        }

        [Fact]
        public void IntermediateExpansionMatchesDirectItemizationErrors()
        {
            string[] expressions = ["prefix@(i)", "@(i)suffix", "@(i)@(j)", "prefix@(empty)"];
            ExpanderTester tester = new ExpanderTester.Builder()
                .AddItem("i", "a")
                .AddItem("i", "b")
                .AddItem("j", "c")
                .Create();

            foreach (string expression in expressions)
            {
                InvalidProjectFileException directException = Should.Throw<InvalidProjectFileException>(() =>
                    tester.ExpandIntoTaskItemsLeaveEscaped(expression), expression);
                IntermediateExpansion intermediate = tester.ExpandIntoIntermediateExpansion(expression);
                InvalidProjectFileException intermediateException = Should.Throw<InvalidProjectFileException>(() =>
                    tester.ExpandIntoTaskItemsLeaveEscaped(intermediate), expression);

                intermediateException.ErrorCode.ShouldBe(directException.ErrorCode, expression);
                intermediateException.Message.ShouldBe(directException.Message, expression);
            }
        }

        private sealed class ExpanderTester
        {
            private ExpanderTester(Expander<ProjectPropertyInstance, ProjectItemInstance> expander)
            {
                Expander = expander;
            }

            public Expander<ProjectPropertyInstance, ProjectItemInstance> Expander { get; }

            internal IntermediateExpansion ExpandIntoIntermediateExpansion(string expression) =>
                Expander.ExpandIntoIntermediateExpansion(expression, MockElementLocation.Instance);

            internal string ExpandIntoStringAndUnescape(string expression, ExpanderOptions options = ExpanderOptions.ExpandAll) =>
                Expander.ExpandIntoStringAndUnescape(expression, options, MockElementLocation.Instance);

            internal string ExpandIntoStringAndUnescape(IntermediateExpansion intermediate) =>
                EscapingUtilities.UnescapeAll(Expander.ExpandIntoStringLeaveEscaped(intermediate));

            internal IList<TaskItem> ExpandIntoTaskItemsLeaveEscaped(string expression, ExpanderOptions options = ExpanderOptions.ExpandAll) =>
                Expander.ExpandIntoTaskItemsLeaveEscaped(expression, options, MockElementLocation.Instance);

            internal IList<TaskItem> ExpandIntoTaskItemsLeaveEscaped(IntermediateExpansion intermediate) =>
                Expander.ExpandIntoTaskItemsLeaveEscaped(intermediate);

            internal sealed class Builder
            {
                private readonly ProjectInstance _project = ProjectHelpers.CreateEmptyProjectInstance();
                private readonly PropertyDictionary<ProjectPropertyInstance> _properties = new();
                private readonly Dictionary<string, string> _metadata = new(StringComparer.OrdinalIgnoreCase);
                private readonly List<ProjectItemInstance> _items = new();

                internal Builder AddProperty(string name, string value)
                {
                    _properties.Set(ProjectPropertyInstance.Create(name, value));
                    return this;
                }

                internal Builder AddMetadata(string name, string value)
                {
                    _metadata.Add(name, value);
                    return this;
                }

                internal Builder AddItem(string itemType, string include, params (string Name, string Value)[] metadata)
                {
                    var item = new ProjectItemInstance(_project, itemType, include, _project.FullPath);
                    foreach ((string name, string value) in metadata)
                    {
                        item.SetMetadata(name, value);
                    }

                    _items.Add(item);
                    return this;
                }

                internal ExpanderTester Create(IFileSystem fileSystem = null, Func<string, string> filePathAdjuster = null)
                {
                    var itemsByType = new ItemDictionary<ProjectItemInstance>();
                    itemsByType.ImportItems(_items);

                    return new ExpanderTester(new Expander<ProjectPropertyInstance, ProjectItemInstance>(
                        _properties,
                        itemsByType,
                        new StringMetadataTable(_metadata),
                        fileSystem ?? FileSystems.Default,
                        new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                        filePathAdjuster));
                }
            }
        }

        private static void AssertEquivalentTaskItems(IList<TaskItem> expected, IList<TaskItem> actual, string expression)
        {
            actual.Count.ShouldBe(expected.Count, expression);
            for (int i = 0; i < expected.Count; i++)
            {
                ((ITaskItem2)actual[i]).EvaluatedIncludeEscaped.ShouldBe(((ITaskItem2)expected[i]).EvaluatedIncludeEscaped, expression);
                GetEscapedMetadata(actual[i]).ShouldBe(GetEscapedMetadata(expected[i]), expression);
            }
        }

        private static Dictionary<string, string> GetEscapedMetadata(ITaskItem item)
        {
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in ((ITaskItem2)item).CloneCustomMetadataEscaped())
            {
                metadata.Add((string)entry.Key, (string)entry.Value);
            }

            return metadata;
        }

        #endregion
    }
}
