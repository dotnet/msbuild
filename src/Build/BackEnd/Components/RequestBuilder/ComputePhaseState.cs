// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.Collections;
using Microsoft.Build.Shared;
using Microsoft.Build.Construction;
using Microsoft.Build.Execution;
using Microsoft.Build.Internal;

namespace Microsoft.Build.BackEnd;

/// <summary>
/// Precompute-only state attached to a <see cref="Lookup"/>: the property names and item types produced during the
/// compute phase, including temporaries, the original precompute value each had when it became compute-phase, and the compute nodes captured so far.
/// </summary>
/// <remarks>
/// This state exists only during precompute. Outside precompute, <see cref="Lookup.ComputePhaseState"/> is null.
/// PRECOMPUTE SEAM: the precompute build sets this on the lookup of each project it builds.
/// </remarks>
internal sealed class ComputePhaseState
{
    private readonly Dictionary<string, ProjectPropertyInstance?> _properties = new(MSBuildNameIgnoreCaseComparer.Default);
    private readonly Dictionary<string, ProjectItemInstance[]> _itemTypes = new(MSBuildNameIgnoreCaseComparer.Default);
    private readonly Dictionary<string, List<string>> _propertyItemTemporaries = new(MSBuildNameIgnoreCaseComparer.Default);
    private ComputeNode? _currentNode;

    /// <summary>
    /// The compute nodes captured so far, in precompute order.
    /// </summary>
    internal List<ComputeNode> Nodes { get; } = [];

    /// <summary>
    /// Location reported by precompute reference errors raised from <see cref="Lookup"/>.
    /// </summary>
    internal ElementLocation? CurrentLocation { get; set; }

    internal IEnumerable<KeyValuePair<string, ProjectPropertyInstance?>> OriginalProperties => _properties;

    internal IEnumerable<KeyValuePair<string, ProjectItemInstance[]>> OriginalItems => _itemTypes;

    /// <summary>
    /// Returns true if <paramref name="phase"/>, the value of an <c>MSBuildPhase</c> attribute, selects the compute phase.
    /// </summary>
    internal static bool IsComputePhase(string? phase, IElementLocation location)
    {
        if (string.IsNullOrEmpty(phase) || string.Equals(phase, XMakeAttributes.phasePrecompute, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ProjectErrorUtilities.VerifyThrowInvalidProject(string.Equals(phase, XMakeAttributes.phaseCompute, StringComparison.OrdinalIgnoreCase), location, "InvalidPhaseAttributeValue", phase);
        return true;
    }

    internal bool IsComputePhaseProperty(string name) => _properties.Count > 0 && _properties.ContainsKey(name);

    internal bool IsComputePhaseProperty(string name, int startIndex, int length)
        => _properties.Count > 0 && _properties.ContainsKey(startIndex == 0 && length == name.Length ? name : name.Substring(startIndex, length));

    internal bool IsComputePhaseItemType(string itemType) => _itemTypes.Count > 0 && _itemTypes.ContainsKey(itemType);

    /// <summary>
    /// Records that compute work writes the property. The first compute write records its original precompute value.
    /// </summary>
    internal void MarkProperty(string name, ProjectPropertyInstance? originalValue)
    {
        if (!_properties.ContainsKey(name))
        {
            _properties[name] = originalValue;
        }
    }

    /// <summary>
    /// Records that the original precompute value of the property refers to the temporary item type, so a node that reads the property also reads it.
    /// </summary>
    internal void AddPropertyItemTemporary(string name, string itemTemporary)
    {
        if (!_propertyItemTemporaries.TryGetValue(name, out List<string>? itemTemporaries))
        {
            _propertyItemTemporaries[name] = itemTemporaries = [];
        }

        itemTemporaries.Add(itemTemporary);
    }

    /// <summary>
    /// The temporary item types the original precompute value of the property refers to.
    /// </summary>
    internal IReadOnlyList<string> GetPropertyItemTemporaries(string name)
        => _propertyItemTemporaries.Count > 0 && _propertyItemTemporaries.TryGetValue(name, out List<string>? itemTemporaries) ? itemTemporaries : [];

    /// <summary>
    /// Returns a temporary name for <paramref name="name"/> that is unused in the project and not in <paramref name="pending"/>.
    /// </summary>
    internal string AllocateTemporaryName(string name, ICollection<string> pending)
    {
        string candidate = "__P" + name;
        for (int i = 1; _properties.ContainsKey(candidate) || _itemTypes.ContainsKey(candidate) || pending.Contains(candidate); i++)
        {
            candidate = $"__P{name}_{i}";
        }

        return candidate;
    }

    /// <summary>
    /// Records that compute work writes items of the type. The first compute write records its original precompute items.
    /// </summary>
    internal void MarkItemType(string itemType, ICollection<ProjectItemInstance> originalItems)
    {
        if (!_itemTypes.ContainsKey(itemType))
        {
            ProjectItemInstance[] items = new ProjectItemInstance[originalItems.Count];
            originalItems.CopyTo(items, 0);
            _itemTypes[itemType] = items;
        }
    }

    /// <summary>
    /// PRECOMPUTE SEAM: the target builder starts a node for each target batch.
    /// </summary>
    internal void BeginNode(string name) => _currentNode = null;

    /// <summary>
    /// The node for the current target batch, created when its first compute step is captured.
    /// </summary>
    internal ComputeNode GetOrCreateCurrentNode(string definingFile)
    {
        if (_currentNode is null)
        {
            _currentNode = new ComputeNode(definingFile);
            Nodes.Add(_currentNode);
        }

        return _currentNode;
    }

    internal void VerifyCanReadProperty(string name, int startIndex, int length)
    {
        if (IsComputePhaseProperty(name, startIndex, length))
        {
            ProjectErrorUtilities.ThrowInvalidProject(CurrentLocation ?? ElementLocation.EmptyLocation, "ComputePhasePropertyReference", name.Substring(startIndex, length));
        }
    }

    internal void VerifyCanReadItemType(string itemType)
    {
        if (IsComputePhaseItemType(itemType))
        {
            ProjectErrorUtilities.ThrowInvalidProject(CurrentLocation ?? ElementLocation.EmptyLocation, "ComputePhaseItemReference", itemType);
        }
    }

    internal void VerifyCanWriteProperty(string name)
    {
        if (IsComputePhaseProperty(name))
        {
            ProjectErrorUtilities.ThrowInvalidProject(CurrentLocation ?? ElementLocation.EmptyLocation, "ComputePhaseWrite", name);
        }
    }

    internal void VerifyCanWriteItemType(string itemType)
    {
        if (IsComputePhaseItemType(itemType))
        {
            ProjectErrorUtilities.ThrowInvalidProject(CurrentLocation ?? ElementLocation.EmptyLocation, "ComputePhaseWrite", itemType);
        }
    }
}
