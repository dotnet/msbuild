// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using ProjectItemInstanceFactory = Microsoft.Build.Execution.ProjectItemInstance.TaskItem.ProjectItemInstanceFactory;

namespace Microsoft.Build.BackEnd;

/// <summary>
/// Collects the temporaries and compute-phase reads of one compute step. When the step is recorded, its temporaries become
/// compute-phase values of the project that its node produces.
/// </summary>
internal sealed class ComputeStepCapture(ComputePhaseState state, ComputeNode node)
{
    private readonly List<ProjectPropertyInstance> _propertyTemporaries = [];
    private readonly List<KeyValuePair<string, ProjectItemInstance[]>> _itemTemporaries = [];
    private readonly HashSet<string> _nameSet = new(MSBuildNameIgnoreCaseComparer.Default);
    private readonly List<(string Name, bool IsItemType)> _reads = [];

    internal ComputeNode Node => node;

    /// <summary>
    /// True if the name is a temporary this step created.
    /// </summary>
    internal bool IsTemporary(string name) => _nameSet.Contains(name);

    /// <summary>
    /// Adds a temporary holding a precompute property value, reusing one with the same name and value.
    /// </summary>
    internal string AddPropertyTemporary(string name, string escapedValue)
    {
        foreach (ProjectPropertyInstance temporary in _propertyTemporaries)
        {
            if (IsTemporaryFor(temporary.Name, name) && string.Equals(((IProperty)temporary).EvaluatedValueEscaped, escapedValue, System.StringComparison.Ordinal))
            {
                return temporary.Name;
            }
        }

        string temporaryName = Reserve(name);
        _propertyTemporaries.Add(ProjectPropertyInstance.Create(temporaryName, escapedValue));
        return temporaryName;

        static bool IsTemporaryFor(string temporaryName, string name)
            => temporaryName.Length >= name.Length + 3 && string.Compare(temporaryName, 3, name, 0, name.Length, System.StringComparison.OrdinalIgnoreCase) == 0
                && (temporaryName.Length == name.Length + 3 || temporaryName[name.Length + 3] == '_');
    }

    internal string ReserveItemTemporaryName(string itemType) => Reserve(itemType);

    internal void SetItemTemporary(string name, ProjectItemInstance[] items) => _itemTemporaries.Add(new(name, items));

    /// <summary>
    /// Records a compute-phase property or item type that the precompute-phase result reads.
    /// </summary>
    internal void AddRead(string name, bool isItemType) => _reads.Add((name, isItemType));

    /// <summary>
    /// Adds the step and the compute-phase names its precompute-phase result reads to the node, and records its temporaries
    /// as compute-phase values the node produces.
    /// </summary>
    internal void Commit(ComputeStepKind kind, ITranslatable step)
    {
        foreach (ProjectPropertyInstance temporary in _propertyTemporaries)
        {
            state.MarkProperty(temporary.Name, temporary);
            node.AddWrite(temporary.Name, isItemType: false);
        }

        foreach (KeyValuePair<string, ProjectItemInstance[]> temporary in _itemTemporaries)
        {
            state.MarkItemType(temporary.Key, temporary.Value);
            node.AddWrite(temporary.Key, isItemType: true);
        }

        foreach ((string name, bool isItemType) in _reads)
        {
            node.AddRead(name, isItemType);
            if (!isItemType)
            {
                foreach (string itemTemporary in state.GetPropertyItemTemporaries(name))
                {
                    node.AddRead(itemTemporary, isItemType: true);
                }
            }
        }

        node.AddStep(kind, step);
    }

    private string Reserve(string name)
    {
        string temporaryName = state.AllocateTemporaryName(name, _nameSet);
        _nameSet.Add(temporaryName);
        return temporaryName;
    }
}

/// <summary>
/// Precompute capture of compute steps, shared by the intrinsic tasks and compute tasks.
/// </summary>
internal static class ComputeCapture
{
    /// <summary>
    /// Creates the precompute buckets for a compute element. Batching over precompute items is resolved now and its metadata
    /// is substituted in the precompute phase. Batching over compute-phase items, including the element's own item type, is left for the compute phase.
    /// Batching over both is an error.
    /// </summary>
    internal static List<ItemBucket> PrepareBuckets(
        List<string> batchableValues,
        Lookup lookup,
        string? ownItemType,
        ElementLocation location,
        LoggingContext loggingContext,
        out bool expandMetadata)
    {
        ComputePhaseState state = lookup.ComputePhaseState;

        expandMetadata = true;
        HashSet<string>? batched = GetBatchedItemTypes(batchableValues, ownItemType);
        if (batched is null)
        {
            return BatchingEngine.PrepareBatchingBuckets([], lookup, location, loggingContext);
        }

        List<string> precompute = [];
        List<string> compute = [];
        foreach (string itemType in batched)
        {
            bool isCompute = state.IsComputePhaseItemType(itemType) || MSBuildNameIgnoreCaseComparer.Default.Equals(itemType, ownItemType);
            (isCompute ? compute : precompute).Add(itemType);
        }

        if (compute.Count > 0)
        {
            ProjectErrorUtilities.VerifyThrowInvalidProject(precompute.Count == 0, location, "ComputePhaseMixedBatching", string.Join(";", precompute), string.Join(";", compute));

            expandMetadata = false;
            return BatchingEngine.PrepareBatchingBuckets([], lookup, location, loggingContext);
        }

        return BatchingEngine.PrepareBatchingBuckets(batchableValues, lookup, location, loggingContext);
    }

    /// <summary>
    /// Target batches are graph nodes, so their number must be known during precompute: batching a target over
    /// compute-phase items is an error.
    /// </summary>
    internal static void VerifyTargetBatching(List<string> batchableValues, Lookup lookup, ProjectTargetInstance target)
    {
        if (lookup.ComputePhaseState is not { } state || GetBatchedItemTypes(batchableValues, ownItemType: null) is not { } batched)
        {
            return;
        }

        foreach (string itemType in batched)
        {
            ProjectErrorUtilities.VerifyThrowInvalidProject(!state.IsComputePhaseItemType(itemType), target.Location, "ComputePhaseTargetBatching", target.Name, itemType);
        }
    }

    /// <summary>
    /// The item types the batching engine batches over, as it determines them, or null if there is no batching.
    /// </summary>
    private static HashSet<string>? GetBatchedItemTypes(List<string> batchableValues, string? ownItemType)
    {
        ItemsAndMetadataPair pair = ExpressionShredder.GetReferencedItemNamesAndMetadata(batchableValues);
        if (pair.Metadata is not { Count: > 0 })
        {
            return null;
        }

        HashSet<string> batched = new(MSBuildNameIgnoreCaseComparer.Default);
        bool hasUnqualified = false;
        foreach (MetadataReference reference in pair.Metadata.Values)
        {
            if (reference.ItemName is null)
            {
                hasUnqualified = true;
            }
            else
            {
                batched.Add(reference.ItemName);
            }
        }

        if (hasUnqualified)
        {
            if (pair.Items is not null)
            {
                batched.UnionWith(pair.Items);
            }

            if (ownItemType is not null)
            {
                batched.Add(ownItemType);
            }
        }

        return batched;
    }

    /// <summary>
    /// Runs precompute-phase expansion on an attribute. A condition is always evaluated during compute, so its precompute-phase
    /// expansion only substitutes values.
    /// </summary>
    internal static string Expand(string value, ItemBucket bucket, PrecomputePhaseContext context, IElementLocation location, bool isCondition = false)
        => bucket.Expander.ExpandPrecomputePhase(value, context, isCondition, location);

    /// <summary>
    /// Records that a compute step writes the property. Its first compute write makes it compute-phase.
    /// </summary>
    internal static void MarkPropertyWritten(string name, Lookup lookup, ComputeNode node, ProjectInstance project)
    {
        ComputePhaseState state = lookup.ComputePhaseState;
        if (!state.IsComputePhaseProperty(name))
        {
            state.MarkProperty(name, CreateOriginalValue(lookup.GetProperty(name), lookup, node, project, state));
        }

        node.AddWrite(name, isItemType: false);
    }

    /// <summary>
    /// Records that a compute step writes items of the type. Its first compute write makes it compute-phase.
    /// </summary>
    internal static void MarkItemTypeWritten(string itemType, Lookup lookup, ComputeNode node)
    {
        ComputePhaseState state = lookup.ComputePhaseState;
        if (!state.IsComputePhaseItemType(itemType))
        {
            state.MarkItemType(itemType, lookup.GetItems(itemType));
        }

        node.AddWrite(itemType, isItemType: true);
    }

    /// <summary>
    /// Precompute: runs precompute-phase expansion on a compute task's condition and parameters and records it as a compute step.
    /// Each <c>Output</c> makes its property or item type compute-phase.
    /// </summary>
    /// <remarks>
    /// PRECOMPUTE SEAM: the task builder calls this for a task marked as compute work, instead of running it.
    /// Output names, and attributes other than parameters and <c>Condition</c>, are expanded during precompute,
    /// so a compute-phase value in them is an error.
    /// </remarks>
    internal static void CaptureTask(ProjectTaskInstance task, Lookup lookup, ProjectInstance project, LoggingContext loggingContext)
    {
        ComputePhaseState state = lookup.ComputePhaseState;
        state.CurrentLocation = task.Location;

        List<string> batchableValues = [];
        foreach (KeyValuePair<string, (string Value, ElementLocation Location)> parameter in task.ParametersForBuild)
        {
            batchableValues.Add(parameter.Value.Value);
        }

        batchableValues.Add(task.Condition);

        List<ItemBucket> buckets = PrepareBuckets(batchableValues, lookup, null, task.Location, loggingContext, out bool expandMetadata);
        ComputeNode node = state.GetOrCreateCurrentNode(project.FullPath);

        try
        {
            foreach (ItemBucket bucket in buckets)
            {
                ComputeStepCapture capture = new(state, node);
                PrecomputePhaseContext context = new(state, capture, project, expandMetadata);

                string condition = Expand(task.Condition, bucket, context, task.ConditionLocation, isCondition: true);

                bucket.Expander.ExpandIntoStringLeaveEscaped(task.ContinueOnError, ExpanderOptions.ExpandAll, task.ContinueOnErrorLocation ?? task.Location);

                CopyOnWriteDictionary<(string, ElementLocation)> parameters = new(System.StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, (string Value, ElementLocation Location)> parameter in task.ParametersForBuild)
                {
                    parameters[parameter.Key] = (Expand(parameter.Value.Value, bucket, context, parameter.Value.Location), parameter.Value.Location);
                }

                List<ProjectTaskInstanceChild> outputs = [];
                foreach (ProjectTaskInstanceChild output in task.Outputs)
                {
                    string outputCondition = Expand(output.Condition, bucket, context, output.ConditionLocation ?? output.Location, isCondition: true);

                    switch (output)
                    {
                        case ProjectTaskOutputItemInstance item:
                            string itemType = bucket.Expander.ExpandIntoStringLeaveEscaped(item.ItemType, ExpanderOptions.ExpandAll, item.ItemTypeLocation);
                            MarkItemTypeWritten(itemType, lookup, node);
                            outputs.Add(new ProjectTaskOutputItemInstance(itemType, item.TaskParameter, outputCondition, item.Location, item.ItemTypeLocation, item.TaskParameterLocation, item.ConditionLocation));
                            break;

                        case ProjectTaskOutputPropertyInstance property:
                            string propertyName = bucket.Expander.ExpandIntoStringLeaveEscaped(property.PropertyName, ExpanderOptions.ExpandAll, property.PropertyNameLocation);
                            MarkPropertyWritten(propertyName, lookup, node, project);
                            outputs.Add(new ProjectTaskOutputPropertyInstance(propertyName, property.TaskParameter, outputCondition, property.Location, property.PropertyNameLocation, property.TaskParameterLocation, property.ConditionLocation));
                            break;
                    }
                }

                capture.Commit(ComputeStepKind.Task, new ProjectTaskInstance(
                    task.Name,
                    condition,
                    task.ContinueOnError,
                    task.MSBuildRuntime,
                    task.MSBuildArchitecture,
                    parameters,
                    outputs,
                    task.Location,
                    task.ConditionLocation,
                    task.ContinueOnErrorLocation,
                    task.MSBuildRuntimeLocation,
                    task.MSBuildArchitectureLocation));
            }
        }
        finally
        {
            foreach (ItemBucket bucket in buckets)
            {
                bucket.LeaveScope();
            }

            state.CurrentLocation = null;
        }
    }

    /// <summary>
    /// Copies items into a temporary item type, keeping their metadata and item definitions.
    /// </summary>
    internal static ProjectItemInstance[] CopyItems(ICollection<ProjectItemInstance> items, ProjectInstance project, string temporary, string definingFile)
    {
        ProjectItemInstanceFactory factory = new(project, temporary);
        ProjectItemInstance[] result = new ProjectItemInstance[items.Count];
        int i = 0;
        foreach (ProjectItemInstance item in items)
        {
            result[i++] = factory.CreateItem(item, definingFile);
        }

        return result;
    }

    /// <summary>
    /// An original precompute value with item syntax refers to temporaries holding the items, so compute-phase expansion expands it as a
    /// normal build would, even after those item types change. The node that makes the property compute-phase produces the temporaries.
    /// </summary>
    private static ProjectPropertyInstance? CreateOriginalValue(ProjectPropertyInstance? property, Lookup lookup, ComputeNode node, ProjectInstance project, ComputePhaseState state)
    {
        string? value = ((IProperty?)property)?.EvaluatedValueEscaped;
        if (property is null || value is null || !ExpressionShredder.ContainsItemVectorMarker(value))
        {
            return property;
        }

        Dictionary<string, string> temporaries = new(MSBuildNameIgnoreCaseComparer.Default);
        string rewritten = ReplaceItemTypes(value, itemType =>
        {
            if (state.IsComputePhaseItemType(itemType))
            {
                return itemType;
            }

            if (!temporaries.TryGetValue(itemType, out string? temporary))
            {
                temporary = state.AllocateTemporaryName(itemType, []);
                temporaries[itemType] = temporary;
                state.MarkItemType(temporary, CopyItems(lookup.GetItems(itemType), project, temporary, project.FullPath));
                state.AddPropertyItemTemporary(property.Name, temporary);
                node.AddWrite(temporary, isItemType: true);
            }

            return temporary;
        });

        return ProjectPropertyInstance.Create(property.Name, rewritten, mayBeReserved: true);
    }

    /// <summary>
    /// Replaces the item type of each item expression in a value, such as a precompute item type by a snapshot, so compute-phase expansion
    /// expands the value as a normal build would at the point it is read.
    /// </summary>
    internal static string ReplaceItemTypes(string value, System.Func<string, string> replace)
    {
        if (!ExpressionShredder.ContainsItemVectorMarker(value))
        {
            return value;
        }

        System.Text.StringBuilder rewritten = new();
        int position = 0;

        while (ExpressionShredder.TryGetNextItemVectorExpression(value, position, out ExpressionShredder.ItemExpressionCapture capture))
        {
            int nameStart = value.IndexOf(capture.ItemType, capture.Index + 2, System.StringComparison.Ordinal);
            int nameEnd = nameStart + capture.ItemType.Length;

            rewritten.Append(value, position, nameStart - position);
            rewritten.Append(replace(capture.ItemType));
            rewritten.Append(value, nameEnd, capture.Index + capture.Length - nameEnd);

            position = capture.Index + capture.Length;
        }

        return rewritten.Append(value, position, value.Length - position).ToString();
    }
}
