// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Execution;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class Item : ITranslatable
    {
        private string _includeEscaped;
        private string _includeBeforeWildcardExpansionEscaped;
        private Dictionary<string, string> _directMetadata;
        private int[] _itemDefinitionIds;
        private string _definingFileEscaped;

        internal Item(string includeEscaped, string includeBeforeWildcardExpansionEscaped, Dictionary<string, string> directMetadata,
            int[] itemDefinitionIds, string definingFileEscaped)
        {
            _includeEscaped = includeEscaped;
            _includeBeforeWildcardExpansionEscaped = includeBeforeWildcardExpansionEscaped;
            _directMetadata = directMetadata;
            _itemDefinitionIds = itemDefinitionIds;
            _definingFileEscaped = definingFileEscaped;
        }

        private Item(ITranslator translator)
        {
            Translate(translator);
        }

        internal string ItemSpec => EscapingUtilities.UnescapeAll(_includeEscaped);
        internal string ItemSpecEscaped => _includeEscaped;
        internal IReadOnlyDictionary<string, string> DirectMetadata => _directMetadata;
        internal IReadOnlyList<int> ItemDefinitionIds => _itemDefinitionIds;
        internal string DefiningFileEscaped => _definingFileEscaped;

        internal ProjectItemInstance.TaskItem Materialize(Configuration configuration)
        {
            List<ProjectItemDefinitionInstance> itemDefinitions = _itemDefinitionIds.Select(id => configuration.ItemDefinitions[id].Materialize()).ToList();
            return new ProjectItemInstance.TaskItem(_includeEscaped, _includeBeforeWildcardExpansionEscaped, _directMetadata, itemDefinitions, configuration.ProjectDirectory,
                immutable: false, _definingFileEscaped);
        }

        internal string GetMetadata(Configuration configuration, string name) => Materialize(configuration).GetMetadata(name);

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _includeEscaped);
            translator.Translate(ref _includeBeforeWildcardExpansionEscaped);
            translator.TranslateDictionary(ref _directMetadata, Microsoft.Build.Collections.MSBuildNameIgnoreCaseComparer.Default);
            translator.Translate(ref _itemDefinitionIds);
            translator.Translate(ref _definingFileEscaped);
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);
        internal static Item FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
