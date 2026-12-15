// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Shouldly;
using Xunit;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    public sealed class PrecomputeTaskParameter_Tests
    {
        [Fact]
        public void SerializationPreservesNullItemEntries()
        {
            ElementLocation location = ElementLocation.Create("test.proj");
            var expansion = new IntermediateExpansion(location);
            expansion.AddItemVector("@(Input)", new List<TaskItem> { null });
            var parameter = new Precompute.TaskParameter(
                expansion,
                location,
                _ => throw new System.InvalidOperationException("Null item should not be captured."));

            ((ITranslatable)parameter).Translate(TranslationHelpers.GetWriteTranslator());
            Precompute.TaskParameter copy = Precompute.TaskParameter.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());
            var configuration = new Precompute.Configuration(0, "test.proj", "Current", new Dictionary<string, string>(), []);

            IntermediateExpansion materialized = copy.Materialize(configuration);

            IntermediateExpansion.Segment.Items items = materialized.Segments.ShouldHaveSingleItem()
                .ShouldBeOfType<IntermediateExpansion.Segment.Items>();
            items.Value.ShouldHaveSingleItem().ShouldBeNull();
        }
    }
}
