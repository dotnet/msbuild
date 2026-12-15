// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Collections;
using Microsoft.Build.Execution;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class ItemDefinition : ITranslatable
    {
        private int _id;
        private string _itemType;
        private Dictionary<string, string> _metadata;

        internal ItemDefinition(int id, string itemType, Dictionary<string, string> metadata)
        {
            _id = id;
            _itemType = itemType;
            _metadata = metadata;
        }

        private ItemDefinition(ITranslator translator)
        {
            Translate(translator);
        }

        internal int Id => _id;
        internal string ItemType => _itemType;
        internal IReadOnlyDictionary<string, string> Metadata => _metadata;

        internal static ItemDefinition Capture(int id, ProjectItemDefinitionInstance itemDefinition) =>
            new(id, itemDefinition.ItemType, new Dictionary<string, string>(itemDefinition.BackingMetadata, MSBuildNameIgnoreCaseComparer.Default));

        internal ProjectItemDefinitionInstance Materialize() =>
            new(_itemType, _metadata.ToImmutableDictionary(MSBuildNameIgnoreCaseComparer.Default));

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _id);
            translator.Translate(ref _itemType);
            IDictionary<string, string> metadata = _metadata;
            translator.TranslateDictionary(ref metadata, count => new Dictionary<string, string>(count, System.StringComparer.OrdinalIgnoreCase));
            if (translator.Mode == TranslationDirection.ReadFromStream)
            {
                _metadata = (Dictionary<string, string>)metadata;
            }
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);

        internal static ItemDefinition FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
