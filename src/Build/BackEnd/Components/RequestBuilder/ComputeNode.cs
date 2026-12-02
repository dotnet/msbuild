// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Execution;

namespace Microsoft.Build.BackEnd;

/// <summary>
/// The kind of a compute step. Serialized as a byte; an unknown kind is an error.
/// </summary>
internal enum ComputeStepKind : byte
{
    Property = 1,
    Item = 2,
    Task = 3,
}

/// <summary>
/// The compute work of one target batch: its steps in source order, and the compute-phase values, including temporaries, it reads and writes.
/// </summary>
/// <remarks>
/// A step is the element's existing instance with its attributes replaced by their precompute-phase results. Compute-phase expansion runs it with the
/// normal intrinsic task or task code against a <see cref="Lookup"/> built from the imported compute-phase values.
/// </remarks>
internal sealed class ComputeNode : ITranslatable
{
    private string _definingFile;
    private List<KeyValuePair<ComputeStepKind, ITranslatable>> _steps = [];
    private HashSet<string> _properties = new(MSBuildNameIgnoreCaseComparer.Default);
    private HashSet<string> _itemTypes = new(MSBuildNameIgnoreCaseComparer.Default);
    private HashSet<string> _writtenProperties = new(MSBuildNameIgnoreCaseComparer.Default);
    private HashSet<string> _writtenItemTypes = new(MSBuildNameIgnoreCaseComparer.Default);

    internal ComputeNode(string definingFile) => _definingFile = definingFile;

    private ComputeNode() => _definingFile = string.Empty;

    internal string DefiningFile => _definingFile;

    internal IReadOnlyList<KeyValuePair<ComputeStepKind, ITranslatable>> Steps => _steps;

    /// <summary>
    /// The compute-phase properties the node reads or writes. It imports their full value.
    /// </summary>
    internal IReadOnlyCollection<string> Properties => _properties;

    /// <summary>
    /// The compute-phase item types the node reads or writes. It imports their full value.
    /// </summary>
    internal IReadOnlyCollection<string> ItemTypes => _itemTypes;

    internal IReadOnlyCollection<string> WrittenProperties => _writtenProperties;

    internal IReadOnlyCollection<string> WrittenItemTypes => _writtenItemTypes;

    internal void AddStep(ComputeStepKind kind, ITranslatable step) => _steps.Add(new(kind, step));

    internal void AddRead(string name, bool isItemType) => (isItemType ? _itemTypes : _properties).Add(name);

    internal void AddWrite(string name, bool isItemType)
    {
        (isItemType ? _writtenItemTypes : _writtenProperties).Add(name);
        AddRead(name, isItemType);
    }

    /// <summary>
    /// Compute: runs the node's steps against the imported values, then exports the values it writes.
    /// </summary>
    /// <param name="loggingContext">The target logging context the steps run under.</param>
    /// <param name="values">The compute-phase values; the node imports from and exports to it.</param>
    /// <param name="project">
    /// The project whose item definitions and directory items created during compute use.
    /// PRECOMPUTE SEAM: compute reconstructs it from the node payload in a fresh process.
    /// </param>
    /// <param name="executeTask">
    /// PRECOMPUTE SEAM: runs a compute task step with normal parameter expansion and binding.
    /// </param>
    internal void Execute(ProjectInstance project, TargetLoggingContext loggingContext, ComputeValues values, Action<ProjectTaskInstance, Lookup>? executeTask = null)
    {
        PropertyDictionary<ProjectPropertyInstance> properties = new();
        ItemDictionary<ProjectItemInstance> items = new();

        foreach (string name in _properties)
        {
            if (values.Properties.TryGetValue(name, out ProjectPropertyInstance? value) && value is not null)
            {
                properties.Set(value);
            }
        }

        foreach (string itemType in _itemTypes)
        {
            if (values.Items.TryGetValue(itemType, out List<ProjectItemInstance>? itemValues))
            {
                ImportItems(items, itemValues);
            }
        }

        Lookup lookup = new(items, properties);

        foreach (KeyValuePair<ComputeStepKind, ITranslatable> step in _steps)
        {
            switch (step.Value)
            {
                case ProjectPropertyGroupTaskPropertyInstance property:
                    IntrinsicTask.InstantiateTask(new ProjectPropertyGroupTaskInstance(string.Empty, property.Location, null, [property]), loggingContext, project, false).ExecuteTask(lookup);
                    break;
                case ProjectItemGroupTaskItemInstance item:
                    IntrinsicTask.InstantiateTask(new ProjectItemGroupTaskInstance(string.Empty, item.Location, null, [item]), loggingContext, project, false).ExecuteTask(lookup);
                    break;
                case ProjectTaskInstance task:
                    if (executeTask is null)
                    {
                        throw new InvalidOperationException($"Compute task '{task.Name}' requires a task executor.");
                    }

                    executeTask(task, lookup);
                    break;
            }
        }

        foreach (string name in _writtenProperties)
        {
            values.Properties[name] = lookup.GetProperty(name);
        }

        foreach (string itemType in _writtenItemTypes)
        {
            values.Items[itemType] = [.. lookup.GetItems(itemType)];
        }

        static void ImportItems(ItemDictionary<ProjectItemInstance> items, IEnumerable<ProjectItemInstance> source)
        {
            foreach (ProjectItemInstance item in source)
            {
                items.Add(item.DeepClone());
            }
        }
    }

    void ITranslatable.Translate(ITranslator translator)
    {
        translator.Translate(ref _definingFile);

        int count = _steps.Count;
        translator.Translate(ref count);
        for (int i = 0; i < count; i++)
        {
            if (translator.Mode == TranslationDirection.WriteToStream)
            {
                byte kind = (byte)_steps[i].Key;
                translator.Translate(ref kind);
                _steps[i].Value.Translate(translator);
            }
            else
            {
                byte kind = 0;
                translator.Translate(ref kind);
                ITranslatable step = (ComputeStepKind)kind switch
                {
                    ComputeStepKind.Property => ProjectPropertyGroupTaskPropertyInstance.FactoryForDeserialization(translator),
                    ComputeStepKind.Item => ProjectItemGroupTaskItemInstance.FactoryForDeserialization(translator),
                    ComputeStepKind.Task => ProjectTaskInstance.FactoryForDeserialization(translator),
                    _ => Assumed.Unreachable<ITranslatable>($"Unknown compute step kind {kind}."),
                };
                _steps.Add(new((ComputeStepKind)kind, step));
            }
        }

        TranslateSet(translator, ref _properties);
        TranslateSet(translator, ref _itemTypes);
        TranslateSet(translator, ref _writtenProperties);
        TranslateSet(translator, ref _writtenItemTypes);

        static void TranslateSet(ITranslator translator, ref HashSet<string> set)
        {
            List<string> list = [.. set];
            translator.Translate(ref list);
            set = new HashSet<string>(list, MSBuildNameIgnoreCaseComparer.Default);
        }
    }

    internal static ComputeNode FactoryForDeserialization(ITranslator translator)
    {
        ComputeNode node = new();
        ((ITranslatable)node).Translate(translator);
        return node;
    }
}

/// <summary>
/// The compute-phase values that flow between compute nodes, in precompute order.
/// </summary>
/// <remarks>
/// PRECOMPUTE SEAM: in a precompute build, values are exported by producer nodes and imported by consumer nodes across processes.
/// This in-process table starts with the original precompute values, including temporaries, and is updated by each node it runs.
/// </remarks>
internal sealed class ComputeValues
{
    internal Dictionary<string, ProjectPropertyInstance?> Properties { get; } = new(MSBuildNameIgnoreCaseComparer.Default);

    internal Dictionary<string, List<ProjectItemInstance>> Items { get; } = new(MSBuildNameIgnoreCaseComparer.Default);

    internal static ComputeValues FromOriginalValues(ComputePhaseState state)
    {
        ComputeValues values = new();
        foreach (KeyValuePair<string, ProjectPropertyInstance?> property in state.OriginalProperties)
        {
            values.Properties[property.Key] = property.Value;
        }

        foreach (KeyValuePair<string, ProjectItemInstance[]> items in state.OriginalItems)
        {
            values.Items[items.Key] = [.. items.Value];
        }

        return values;
    }
}
