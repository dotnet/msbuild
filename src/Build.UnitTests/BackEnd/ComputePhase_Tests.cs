// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared.FileSystem;
using Shouldly;
using Xunit;
using InvalidProjectFileException = Microsoft.Build.Exceptions.InvalidProjectFileException;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd;

/// <summary>
/// Compute work is expanded in two phases: precompute-phase expansion during precompute and compute-phase expansion, the normal code, during compute.
/// The result must match a normal build of the same project.
/// </summary>
public sealed class ComputePhase_Tests
{
    private readonly ITestOutputHelper _output;

    public ComputePhase_Tests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// PFoo, OutDir and the PItems items are precompute values from evaluation.
    /// CP and the C items become compute-phase in the target before the expression under test.
    /// </summary>
    private const string Evaluation = """
        <PropertyGroup>
          <PFoo>pfoo</PFoo>
          <OutDir>bin/</OutDir>
          <PWithItems>@(PItems)</PWithItems>
          <Dollar>$</Dollar>
          <Paren>(PFoo)</Paren>
          <PctTemplate>%(Filename).obj</PctTemplate>
          <Quote>a'b</Quote>
          <Comma>a,b</Comma>
          <PItemsName>PItems</PItemsName>
          <ParenC>(CP)</ParenC>
          <PWithTransform>@(PItems->'%(Filename)')</PWithTransform>
          <PWithCTransform>@(C->'%(Filename)')</PWithCTransform>
          <Spaced>A B</Spaced>
        </PropertyGroup>
        <ItemGroup>
          <PItems Include="a.xsd" M="one" />
          <PItems Include="b.xsd" M="two" />
          <PSpaced Include="s" M="A B" />
        </ItemGroup>
        """;

    private const string ComputeValues = """
        <PropertyGroup>
          <CP MSBuildPhase="Compute">gen/</CP>
        </PropertyGroup>
        <ItemGroup>
          <C MSBuildPhase="Compute" Include="x.cs;y.cs" M="cm" />
        </ItemGroup>
        """;

    [Theory]
    [InlineData("$(PFoo)")]
    [InlineData("$(CP)")]
    [InlineData("$(PFoo.ToUpperInvariant())")]
    [InlineData("$([MSBuild]::NormalizeDirectory($(CP)))")]
    [InlineData("$([System.String]::Concat($(CP), $(PFoo)))")]
    [InlineData("$([System.String]::Concat($(CP), $(Comma)))")]
    [InlineData("$(CP.ToUpperInvariant())")]
    [InlineData("@(PItems)")]
    [InlineData("@(C)")]
    [InlineData("@(PItems);@(C)")]
    [InlineData("@(PItems->'%(Filename).obj')")]
    [InlineData("@(C->'$(PFoo)/%(Filename)')")]
    [InlineData("@(C->'$(PctTemplate)')")]
    [InlineData("@(C->'%(M)')")]
    [InlineData("@(PItems->'%(M)')")]
    [InlineData("@(C->Count())")]
    [InlineData("@(C, ',')")]
    [InlineData("@(C->WithMetadataValue('M', 'cm'), '$(Comma)')")]
    [InlineData("$(PWithItems)")]
    [InlineData("$(OutDir)gen/*.cs")]
    [InlineData("$(Dollar)$(Paren)")]
    [InlineData("cost$$(CP)")]
    [InlineData("$(PctTemplate)")]
    [InlineData("x%24(CP)y")]
    [InlineData("50%$(Paren)")]
    [InlineData("@(PItems->'$(Dollar)%(Filename)')")]
    [InlineData("@(PItems->WithMetadataValue('M', '$(Dollar)'))")]
    [InlineData("@($(PItemsName))")]
    [InlineData("$$(ParenC)")]
    [InlineData("%$(ParenC)")]
    [InlineData("$(PWithTransform)")]
    [InlineData("$(PWithCTransform)")]
    public void PropertyMatchesNormalBuild(string expression)
    {
        string target = $"""
            {ComputeValues}
            <PropertyGroup>
              <Out MSBuildPhase="Compute">{expression}</Out>
            </PropertyGroup>
            """;

        (Lookup retail, ComputeValues compute, _) = Build(target);

        string expected = retail.GetProperty("Out").EvaluatedValue;
        _output.WriteLine($"{expression} => {expected}");
        compute.Properties["Out"].EvaluatedValue.ShouldBe(expected);
    }

    [Theory]
    [InlineData("$(PFoo)", "pfoo")]
    [InlineData("$(CP)", "$(CP)")]
    [InlineData("$(PFoo.ToUpperInvariant())", "PFOO")]
    [InlineData("$([MSBuild]::NormalizeDirectory($(CP)))", "$([MSBuild]::NormalizeDirectory($(CP)))")]
    [InlineData("$([System.String]::Concat($(CP), $(PFoo)))", "$([System.String]::Concat($(CP), $(__PPFoo)))")]
    [InlineData("$(CP.Replace($(PFoo), 'x'))", "$(CP.Replace($(__PPFoo), 'x'))")]
    [InlineData("$([System.String]::Concat('$(PFoo)', $(CP)))", "$([System.String]::Concat('$(__PPFoo)', $(CP)))")]
    [InlineData("$(PFoo.Replace('o', $(CP.Trim())))", "$(__PPFoo.Replace('o', $(CP.Trim())))")]
    [InlineData("$(PFoo.Replace('o', $(PFoo.ToUpperInvariant())))", "pfPFOOPFOO")]
    [InlineData("@(PItems)", "@(__PPItems)")]
    [InlineData("@(PItems);@(C)", "@(__PPItems);@(C)")]
    [InlineData("@(PItems->'%(Filename).obj')", "@(__PPItems)")]
    [InlineData("@(C->'$(PFoo)/%(Filename)')", "@(C->'pfoo/%(Filename)')")]
    [InlineData("@(C->'$(PctTemplate)')", "@(C->'$(__PPctTemplate)')")]
    [InlineData("@(C->'%(M)')", "@(C->'%(M)')")]
    [InlineData("@(PItems->'%(M)')", "@(__PPItems)")]
    [InlineData("@(PItems->'$(CP)%(Filename)')", "@(__PPItems->'$(CP)%(Filename)')")]
    [InlineData("@(C->Count())", "@(C->Count())")]
    [InlineData("@(C, ',')", "@(C, ',')")]
    [InlineData("$(PWithItems)", "$(__PPWithItems)")]
    [InlineData("$(OutDir)gen/*.cs", "bin/gen/*.cs")]
    [InlineData("$(Dollar)$(Paren)", "$(__PDollar)$(__PParen)")]
    [InlineData("$(PctTemplate)", "$(__PPctTemplate)")]
    [InlineData("50%$(Paren)", "50%$(__PParen)")]
    public void PrecomputePhaseSubstitutesPrecomputeValuesAndKeepsComputeReferences(string expression, string expected)
    {
        string target = $"""
            {ComputeValues}
            <PropertyGroup>
              <Out MSBuildPhase="Compute">{expression}</Out>
            </PropertyGroup>
            """;

        (_, _, ComputePhaseState state) = Build(target);

        state.Nodes.Single().Steps.Select(s => s.Value).OfType<ProjectPropertyGroupTaskPropertyInstance>().Single(p => p.Name == "Out").Value.ShouldBe(expected);
    }

    [Theory]
    [InlineData("@(PItems)")]
    [InlineData("@(C)")]
    [InlineData("$(CP)a.cs;@(C);@(PItems)")]
    [InlineData("@(C->'$(CP)%(Filename).g.cs')")]
    [InlineData("@(C->'%(M)')")]
    [InlineData("@(C->'%(M)-%(Filename)')")]
    [InlineData("@(PItems->'%(Filename).obj');@(C->Distinct())")]
    [InlineData("$(PWithItems)")]
    public void ItemsMatchNormalBuild(string expression)
    {
        string target = $"""
            {ComputeValues}
            <ItemGroup>
              <Out MSBuildPhase="Compute" Include="{expression}" />
            </ItemGroup>
            """;

        (Lookup retail, ComputeValues compute, _) = Build(target);

        Describe(compute.Items["Out"]).ShouldBe(Describe(retail.GetItems("Out")));
    }

    [Theory]
    [InlineData("'$(PFoo)' == 'pfoo'")]
    [InlineData("'$(PFoo)' == 'x'")]
    [InlineData("'$(CP)' == 'gen/'")]
    [InlineData("'$(Quote)' != '' and '$(CP)' != ''")]
    [InlineData("'$(PFoo)' == 'x' and '@(C->WithMetadataValue('M'))' != ''")]
    [InlineData("'$(CP)' == 'nope' and '@(C->WithMetadataValue('M'))' != ''")]
    [InlineData("'$(PWithTransform)' == 'a;b' and '$(CP)' != ''")]
    [InlineData("Exists('$(CP)') or '@(C)' != ''")]
    [InlineData("'@(PItems->'%(Filename)')' == 'a;b'")]
    [InlineData("'$(CP)' == 'nope' and '$([MSBuild]::GetDirectoryNameOfFileAbove($(Missing), init.props))' != ''")]
    [InlineData("$(Spaced) != $(CP)")]
    [InlineData("%(PSpaced.M) != $(CP)")]
    public void ConditionsMatchNormalBuild(string condition)
    {
        string target = $"""
            {ComputeValues}
            <PropertyGroup>
              <Out MSBuildPhase="Compute" Condition="{condition.Replace("'", "&apos;")}">set</Out>
            </PropertyGroup>
            """;

        (Lookup retail, ComputeValues compute, ComputePhaseState state) = Build(target);

        // The condition is always evaluated during compute.
        state.Nodes.SelectMany(n => n.Steps).Select(s => s.Value).OfType<ProjectPropertyGroupTaskPropertyInstance>().Where(p => p.Name == "Out").ShouldHaveSingleItem().Condition.ShouldNotBeEmpty();

        string expected = retail.GetProperty("Out")?.EvaluatedValue ?? string.Empty;
        (compute.Properties.TryGetValue("Out", out var value) ? value?.EvaluatedValue ?? string.Empty : string.Empty).ShouldBe(expected);
    }

    [Fact]
    public void ConditionReadingNoComputeValueIsEvaluatedDuringCompute()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string directory = env.CreateFolder().Path;

        const string target = """
            <PropertyGroup>
              <Out MSBuildPhase="Compute" Condition="Exists('gen.txt')">set</Out>
            </PropertyGroup>
            """;

        ProjectInstance project = CreateProject(target, directory);
        Lookup precompute = CreateLookup(project);
        precompute.ComputePhaseState = new ComputePhaseState();
        ExecuteTarget(project, precompute);

        File.WriteAllText(Path.Combine(directory, "gen.txt"), string.Empty);

        RunCompute(project, precompute.ComputePhaseState).Properties["Out"].EvaluatedValue.ShouldBe("set");
    }

    [Fact]
    public void ItemOperationsAndBatchingOverComputeItemsMatchNormalBuild()
    {
        const string target = """
            <ItemGroup>
              <C MSBuildPhase="Compute" Include="x.cs;y.cs;z.cs" Kind="a" />
              <C MSBuildPhase="Compute" Include="w.cs" Kind="b" />
              <C MSBuildPhase="Compute" Remove="y.cs" />
              <C MSBuildPhase="Compute" Condition="'%(Kind)' == 'a'">
                <Mod>m-$(PFoo)</Mod>
              </C>
              <D MSBuildPhase="Compute" Include="@(C)" KeepMetadata="Kind" />
              <E MSBuildPhase="Compute" Include="%(C.Kind)" />
              <F MSBuildPhase="Compute" Include="@(C);@(C)" KeepDuplicates="false" />
              <G MSBuildPhase="Compute" Include="%(PItems.M)" Source="@(PItems)" />
            </ItemGroup>
            """;

        (Lookup retail, ComputeValues compute, _) = Build(target);

        foreach (string itemType in new[] { "C", "D", "E", "F", "G" })
        {
            Describe(compute.Items[itemType], "Kind", "Mod", "Source").ShouldBe(Describe(retail.GetItems(itemType), "Kind", "Mod", "Source"), itemType);
        }
    }

    [Fact]
    public void WildcardsAreExpandedDuringCompute()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string directory = env.CreateFolder().Path;

        const string target = """
            <PropertyGroup>
              <GenDir>$(OutDir)gen/</GenDir>
            </PropertyGroup>
            <ItemGroup>
              <Gen MSBuildPhase="Compute" Include="$(GenDir)*.cs" Exclude="$(GenDir)skip.cs">
                <Origin>generated</Origin>
              </Gen>
              <GenRefs MSBuildPhase="Compute" Include="@(Gen->'%(Filename).ref')" />
            </ItemGroup>
            """;

        // Precompute runs before the generated files exist.
        ProjectInstance project = CreateProject(target, directory);
        Lookup precompute = CreateLookup(project);
        precompute.ComputePhaseState = new ComputePhaseState();
        ExecuteTarget(project, precompute);

        string genDirectory = Directory.CreateDirectory(Path.Combine(directory, "bin", "gen")).FullName;
        foreach (string file in new[] { "a.cs", "b.cs", "skip.cs" })
        {
            File.WriteAllText(Path.Combine(genDirectory, file), string.Empty);
        }

        ComputeValues compute = RunCompute(project, precompute.ComputePhaseState);

        ProjectInstance retailProject = CreateProject(target, directory);
        Lookup retail = CreateLookup(retailProject);
        ExecuteTarget(retailProject, retail);

        Describe(compute.Items["Gen"], "Origin").ShouldBe(["bin/gen/a.cs|generated", "bin/gen/b.cs|generated"]);
        Describe(compute.Items["Gen"], "Origin").ShouldBe(Describe(retail.GetItems("Gen"), "Origin"));
        Describe(compute.Items["GenRefs"]).ShouldBe(Describe(retail.GetItems("GenRefs")));
    }

    [Fact]
    public void OriginalPrecomputeValueWithItemSyntaxIsExpandedDuringCompute()
    {
        const string target = """
            <PropertyGroup>
              <CP MSBuildPhase="Compute">gen/</CP>
              <PWithItems MSBuildPhase="Compute" Condition="'$(CP)' == 'nope'">changed</PWithItems>
              <Out MSBuildPhase="Compute">$(PWithItems)</Out>
            </PropertyGroup>
            <ItemGroup>
              <PItems Include="late.xsd" />
            </ItemGroup>
            """;

        (Lookup retail, ComputeValues compute, _) = Build(target);

        compute.Properties["Out"].EvaluatedValue.ShouldBe("a.xsd;b.xsd");
        compute.Properties["Out"].EvaluatedValue.ShouldBe(retail.GetProperty("Out").EvaluatedValue);
    }

    [Fact]
    public void OriginalPrecomputeValueWithItemSyntaxFlowsToLaterNode()
    {
        string xml = """
            <Project>
              <PropertyGroup>
                <Refs>@(Reference)</Refs>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="a.dll" Alias="one" />
                <Reference Include="b.dll" Alias="two" />
              </ItemGroup>
              <Target Name="t1">
                <PropertyGroup>
                  <CP MSBuildPhase="Compute">gen/</CP>
                  <Refs MSBuildPhase="Compute" Condition="'$(CP)' == 'nope'">changed</Refs>
                </PropertyGroup>
              </Target>
              <Target Name="t2">
                <Csc References="$(Refs)" Sources="@(Reference->'%(Filename).cs')" />
              </Target>
            </Project>
            """;

        ProjectInstance project = CreateProjectFromXml(xml, Path.GetTempPath());
        Lookup lookup = CreateLookup(project);
        ComputePhaseState state = lookup.ComputePhaseState = new ComputePhaseState();
        foreach (string target in new[] { "t1", "t2" })
        {
            state.BeginNode(target);
            ExecuteTarget(project, lookup, target);
        }

        state.Nodes.Count.ShouldBe(2);
        ProjectTaskInstance csc = state.Nodes[1].Steps.Select(s => s.Value).OfType<ProjectTaskInstance>().Single();
        csc.ParametersForBuild["References"].Item1.ShouldBe("$(Refs)");
        csc.ParametersForBuild["Sources"].Item1.ShouldBe("@(__PReference_1)");

        IList<ProjectItemInstance.TaskItem> references = null;
        RunCompute(project, state, (task, taskLookup) => references = new Expander<ProjectPropertyInstance, ProjectItemInstance>(taskLookup, taskLookup, FileSystems.Default, CreateLoggingContext(project))
            .ExpandIntoTaskItemsLeaveEscaped(task.ParametersForBuild["References"].Item1, ExpanderOptions.ExpandPropertiesAndItems, task.Location));

        references.Select(r => $"{r.ItemSpec}|{r.GetMetadata("Alias")}").ShouldBe(["a.dll|one", "b.dll|two"]);
    }

    [Fact]
    public void PrecomputeItemExpressionsBecomeTemporariesWithMetadata()
    {
        string target = $"""
            {ComputeValues}
            <ItemGroup>
              <Out MSBuildPhase="Compute" Include="@(PItems);@(C)" />
            </ItemGroup>
            """;

        (_, ComputeValues compute, ComputePhaseState state) = Build(target);

        ComputeNode node = state.Nodes.ShouldHaveSingleItem();
        node.Steps.Select(s => s.Value).OfType<ProjectItemGroupTaskItemInstance>().Last().Include.ShouldBe("@(__PPItems);@(C)");
        node.WrittenItemTypes.ShouldBe(["C", "__PPItems", "Out"], ignoreOrder: true);
        state.IsComputePhaseItemType("__PPItems").ShouldBeTrue();
        Describe(compute.Items["Out"], "M").ShouldBe(["a.xsd|one", "b.xsd|two", "x.cs|cm", "y.cs|cm"]);
    }

    [Theory]
    [InlineData("""<Late Include="@(C)" />""", "MSBPC0003")]
    [InlineData("""<C Include="late.cs" />""", "MSBPC0004")]
    [InlineData("""<Late MSBuildPhase="Compute" Include="@($(CP))" />""", "MSBPC0005")]
    [InlineData("""<Late MSBuildPhase="Compute" Include="%(C.M)-%(PItems.M)" />""", "MSBPC0006")]
    [InlineData("""<Late MSBuildPhase="Later" Include="x" />""", "MSBPC0001")]
    public void PrecomputeErrors(string operation, string errorCode)
    {
        string target = $"""
            {ComputeValues}
            <ItemGroup>
              {operation}
            </ItemGroup>
            """;

        ProjectInstance project = CreateProject(target, Path.GetTempPath());
        Lookup lookup = CreateLookup(project);
        lookup.ComputePhaseState = new ComputePhaseState();

        Should.Throw<InvalidProjectFileException>(() => ExecuteTarget(project, lookup)).ErrorCode.ShouldBe(errorCode);
    }

    [Fact]
    public void MSBuildPhaseIsIgnoredWhenPrecomputeIsDisabled()
    {
        MockLogger logger = ObjectModelHelpers.BuildProjectExpectSuccess("""
            <Project>
              <Target Name="t">
                <PropertyGroup>
                  <P MSBuildPhase="Compute">p</P>
                </PropertyGroup>
                <ItemGroup>
                  <I MSBuildPhase="Later" Include="$(P)1;$(P)2" />
                </ItemGroup>
                <Message Text="[@(I)] [@(I->'%(MSBuildPhase)')]" Importance="high" />
              </Target>
            </Project>
            """, _output);

        // MSBuildPhase is reserved: a normal build ignores it, and it does not become metadata.
        logger.AssertLogContains("[p1;p2] [;]");
    }

    [Fact]
    public void ComputeTaskOutputsBecomeComputePhase()
    {
        string target = $"""
            {ComputeValues}
            <GenTask Sources="@(PItems)" OutputDirectory="$(OutDir)gen/" Extra="@(C)" Condition="'$(CP)' != ''">
              <Output TaskParameter="Manifest" PropertyName="GenManifest" />
              <Output TaskParameter="Files" ItemName="GenFiles" />
            </GenTask>
            """;

        ProjectInstance project = CreateProject(target, Path.GetTempPath());
        Lookup lookup = CreateLookup(project);
        ComputePhaseState state = lookup.ComputePhaseState = new ComputePhaseState();
        ExecuteTarget(project, lookup);

        ProjectTaskInstance step = state.Nodes.Single().Steps.Select(s => s.Value).OfType<ProjectTaskInstance>().Single();
        step.ParametersForBuild["Sources"].Item1.ShouldBe("@(__PPItems)");
        step.ParametersForBuild["OutputDirectory"].Item1.ShouldBe("bin/gen/");
        step.ParametersForBuild["Extra"].Item1.ShouldBe("@(C)");
        step.Condition.ShouldBe("'$(CP)' != ''");
        state.IsComputePhaseProperty("GenManifest").ShouldBeTrue();
        state.IsComputePhaseItemType("GenFiles").ShouldBeTrue();
    }

    /// <summary>
    /// Builds target "t" as a normal build, and as precompute followed by compute of the captured nodes.
    /// </summary>
    private (Lookup Retail, ComputeValues Compute, ComputePhaseState State) Build(string target)
    {
        string directory = Path.GetTempPath();

        ProjectInstance retailProject = CreateProject(target, directory);
        Lookup retail = CreateLookup(retailProject);
        ExecuteTarget(retailProject, retail);

        ProjectInstance project = CreateProject(target, directory);
        Lookup precompute = CreateLookup(project);
        precompute.ComputePhaseState = new ComputePhaseState();
        ExecuteTarget(project, precompute);

        foreach (ComputeNode node in precompute.ComputePhaseState.Nodes)
        {
            foreach (KeyValuePair<ComputeStepKind, ITranslatable> step in node.Steps)
            {
                _output.WriteLine(step.Value switch
                {
                    ProjectPropertyGroupTaskPropertyInstance p => $"{p.Name} = {p.Value} [{p.Condition}]",
                    ProjectItemGroupTaskItemInstance i => $"{i.ItemType} += {i.Include} [{i.Condition}]",
                    _ => step.Value.ToString(),
                });
            }
        }

        return (retail, RunCompute(project, precompute.ComputePhaseState), precompute.ComputePhaseState);
    }

    /// <summary>
    /// Runs the captured nodes in order after a serialization round trip, starting from the original precompute values.
    /// </summary>
    private static ComputeValues RunCompute(ProjectInstance project, ComputePhaseState state, System.Action<ProjectTaskInstance, Lookup> executeTask = null)
    {
        ComputeValues values = Microsoft.Build.BackEnd.ComputeValues.FromOriginalValues(state);
        foreach (ComputeNode node in state.Nodes)
        {
            using MemoryStream stream = new();
            ((ITranslatable)node).Translate(BinaryTranslator.GetWriteTranslator(stream));
            stream.Position = 0;
            ComputeNode deserialized = ComputeNode.FactoryForDeserialization(BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.PoolingBuffer));

            deserialized.Execute(project, CreateLoggingContext(project), values, executeTask);
        }

        return values;
    }

    private static ProjectInstance CreateProject(string target, string directory)
        => CreateProjectFromXml($"""
            <Project>
              {Evaluation}
              <Target Name="t">
                {target}
              </Target>
            </Project>
            """, directory);

    private static ProjectInstance CreateProjectFromXml(string xml, string directory)
    {
        using XmlReader reader = XmlReader.Create(new StringReader(xml));
        ProjectRootElement root = ProjectRootElement.Create(reader);
        root.FullPath = Path.Combine(directory, "test.proj");
        return new ProjectInstance(root);
    }

    private static Lookup CreateLookup(ProjectInstance project)
    {
        Lookup lookup = new(new ItemDictionary<ProjectItemInstance>(project.Items), new PropertyDictionary<ProjectPropertyInstance>(project.Properties));
        lookup.EnterScope("test");
        return lookup;
    }

    /// <summary>
    /// Runs the intrinsic tasks of the target in order. During precompute, other tasks are captured as compute tasks.
    /// </summary>
    private static void ExecuteTarget(ProjectInstance project, Lookup lookup, string target = "t")
    {
        TargetLoggingContext context = CreateLoggingContext(project);

        foreach (ProjectTargetInstanceChild child in project.Targets[target].Children)
        {
            if (child is ProjectTaskInstance task)
            {
                if (lookup.ComputePhaseState is not null)
                {
                    ComputeCapture.CaptureTask(task, lookup, project, context);
                }

                continue;
            }

            IntrinsicTask.InstantiateTask(child, context, project, false).ExecuteTask(lookup);
        }
    }

    private static TargetLoggingContext CreateLoggingContext(ProjectInstance project)
    {
        NodeLoggingContext nodeContext = new(new MockLoggingService(), 1, false);
        BuildRequestEntry entry = new(
            new BuildRequest(1, 0, 1, ["t"], null, BuildEventContext.Invalid, null),
            new BuildRequestConfiguration(1, new BuildRequestData("projectFile", new Dictionary<string, string>(), "3.5", [], null), "2.0"),
            TaskEnvironmentHelper.CreateForTest());
        entry.RequestConfiguration.Project = project;
        return nodeContext.LogProjectStarted(entry).LogTargetBatchStarted(project.FullPath, project.Targets.Values.First(), null, TargetBuiltReason.None);
    }

    private static string[] Describe(IEnumerable<ProjectItemInstance> items, params string[] metadata)
        => [.. items.Select(i => string.Join("|", new[] { i.EvaluatedInclude }.Concat(metadata.Select(m => i.GetMetadataValue(m))))).OrderBy(s => s, System.StringComparer.Ordinal)];
}
