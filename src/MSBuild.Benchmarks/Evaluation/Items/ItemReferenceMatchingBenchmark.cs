// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using BenchmarkDotNet.Attributes;
using Microsoft.Build.Definition;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

namespace MSBuild.Benchmarks;

[BenchmarkCategory("Items", "ItemEvaluation")]
[MemoryDiagnoser]
public class ItemReferenceMatchingBenchmark
{
    private string _projectPath = null!;
    private string _singleCandidateProjectPath = null!;
    private TemporaryDirectory _temporaryDirectory = null!;

    [Params(32, 128, 512)]
    public int ItemCount { get; set; }

    [GlobalSetup]
    public void GlobalSetup()
    {
        _temporaryDirectory = new TemporaryDirectory(nameof(ItemReferenceMatchingBenchmark));

        var includes = new StringBuilder(ItemCount * 16);
        for (int i = 0; i < ItemCount; i++)
        {
            if (i > 0)
            {
                includes.Append(';');
            }

            includes.Append("item");
            includes.Append(i);
            includes.Append(".cs");
        }

        _projectPath = _temporaryDirectory.WriteFile(
            "item-references.proj",
            $"""
            <Project>
              <ItemGroup>
                <Source Include="{includes}" />
                <Candidate Include="{includes}" />
                <Candidate Update="@(Source)">
                  <Matched>true</Matched>
                </Candidate>
              </ItemGroup>
            </Project>
            """);

        _singleCandidateProjectPath = _temporaryDirectory.WriteFile(
            "single-candidate.proj",
            $"""
            <Project>
              <ItemGroup>
                <Source Include="{includes}" />
                <Candidate Include="item0.cs" />
                <Candidate Update="@(Source)">
                  <Matched>true</Matched>
                </Candidate>
              </ItemGroup>
            </Project>
            """);

        int matched = UpdateFromReferencedItems();
        if (matched != ItemCount)
        {
            throw new InvalidOperationException($"Expected {ItemCount} matched items but found {matched}.");
        }

        int singleMatched = UpdateSingleCandidateFromReferencedItems();
        if (singleMatched != 1)
        {
            throw new InvalidOperationException($"Expected one matched item but found {singleMatched}.");
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
        => _temporaryDirectory.Dispose();

    [Benchmark]
    public int UpdateFromReferencedItems()
        => EvaluateItems(_projectPath);

    [Benchmark]
    public int UpdateSingleCandidateFromReferencedItems()
        => EvaluateItems(_singleCandidateProjectPath);

    private static int EvaluateItems(string projectPath)
    {
        using ProjectCollection collection = new();
        ProjectInstance project = ProjectInstance.FromFile(projectPath, new ProjectOptions
        {
            ProjectCollection = collection,
        });

        return project.GetItems("Candidate").Count(item => item.GetMetadataValue("Matched") == "true");
    }
}
