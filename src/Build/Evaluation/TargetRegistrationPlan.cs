// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.Construction;

namespace Microsoft.Build.Evaluation;

/// <summary>
/// Only the ordered names determine which declarations override earlier ones.
/// Never retain project XML, target instances, or expanded hooks here.
/// </summary>
internal sealed class TargetRegistrationPlan
{
    private readonly (string Name, bool Overrides, bool Superseded)[] _entries;

    internal TargetRegistrationPlan(List<ProjectTargetElement> targets)
    {
        _entries = new (string, bool, bool)[targets.Count];
        var last = new Dictionary<string, int>(targets.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < targets.Count; i++)
        {
            string name = targets[i].Name;
            bool overrides = last.TryGetValue(name, out int previous);
            if (overrides)
            {
                _entries[previous].Superseded = true;
            }

            _entries[i] = (name, overrides, false);
            last[name] = i;
        }
    }

    internal bool Matches(List<ProjectTargetElement> targets)
    {
        if (_entries.Length != targets.Count)
        {
            return false;
        }

        for (int i = 0; i < _entries.Length; i++)
        {
            if (!string.Equals(_entries[i].Name, targets[i].Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal bool Overrides(int index) => _entries[index].Overrides;

    internal bool IsActive(int index) => !_entries[index].Superseded;
}
