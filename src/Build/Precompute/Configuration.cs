// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Internal;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class Configuration : ITranslatable
    {
        private int _id;
        private string _hash;
        private string _projectFullPath;
        private string _toolsVersion;
        private Dictionary<string, string> _globalProperties;
        private List<ItemDefinition> _itemDefinitions;

        internal Configuration(int id, string projectFullPath, string toolsVersion, Dictionary<string, string> globalProperties, List<ItemDefinition> itemDefinitions)
        {
            _id = id;
            _projectFullPath = projectFullPath;
            _toolsVersion = toolsVersion;
            _globalProperties = globalProperties;
            _itemDefinitions = itemDefinitions;
            _hash = ComputeHash(projectFullPath, toolsVersion, globalProperties);
        }

        private Configuration(ITranslator translator)
        {
            Translate(translator);
        }

        internal int Id => _id;
        internal string Hash => _hash;
        internal string ProjectFullPath => _projectFullPath;
        internal string ToolsVersion => _toolsVersion;
        internal IReadOnlyDictionary<string, string> GlobalProperties => _globalProperties;
        internal IReadOnlyList<ItemDefinition> ItemDefinitions => _itemDefinitions;
        internal string ProjectDirectory => Path.GetDirectoryName(_projectFullPath);

        internal static string ComputeHash(string projectFullPath, string toolsVersion, IReadOnlyDictionary<string, string> globalProperties)
        {
            var value = new StringBuilder();
            AppendHashValue(value, "MSBuild.Precompute.Configuration.v1");
            AppendHashValue(
                value,
                NativeMethodsShared.IsWindows
                    ? projectFullPath.ToUpperInvariant()
                    : projectFullPath);
            AppendHashValue(value, toolsVersion.ToUpperInvariant());

            foreach (KeyValuePair<string, string> property in globalProperties.OrderBy(
                property => property.Key,
                StringComparer.OrdinalIgnoreCase))
            {
                AppendHashValue(value, property.Key.ToUpperInvariant());
                AppendHashValue(value, property.Value);
            }

            return HashUtilities.ComputeSha256(value.ToString());
        }

        private static void AppendHashValue(StringBuilder builder, string value)
        {
            builder.Append(value.Length);
            builder.Append(':');
            builder.Append(value);
        }

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _id);
            translator.Translate(ref _hash);
            translator.Translate(ref _projectFullPath);
            translator.Translate(ref _toolsVersion);
            IDictionary<string, string> globalProperties = _globalProperties;
            translator.TranslateDictionary(ref globalProperties, count => new Dictionary<string, string>(count, System.StringComparer.OrdinalIgnoreCase));
            if (translator.Mode == TranslationDirection.ReadFromStream)
            {
                _globalProperties = (Dictionary<string, string>)globalProperties;
            }

            translator.Translate(ref _itemDefinitions, ItemDefinition.FactoryForDeserialization);
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);

        internal static Configuration FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
