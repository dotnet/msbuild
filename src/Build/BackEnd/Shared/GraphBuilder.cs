// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.Collections;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.BackEnd
{
    internal sealed class GraphBuilder
    {
        private readonly List<Precompute.Configuration> _configurations = [];
        private readonly List<Precompute.Node> _nodes = [];
        private readonly Dictionary<ConfigurationMetadata, ConfigurationBuilder> _configurationBuilders = new();
        private readonly Dictionary<string, ConfigurationBuilder> _configurationBuildersByHash = new(StringComparer.Ordinal);
        private int _nextNodeId;

        internal GraphBuilder()
        {
            Graph = new Precompute.Graph(_configurations, _nodes);
        }

        internal Precompute.Graph Graph { get; }

        internal ConfigurationBuilder GetOrAddConfiguration(ConfigurationMetadata metadata)
        {
            if (_configurationBuilders.TryGetValue(metadata, out ConfigurationBuilder configurationBuilder))
            {
                return configurationBuilder;
            }

            var globalProperties = new Dictionary<string, string>(metadata.GlobalProperties.Count, StringComparer.OrdinalIgnoreCase);
            foreach (ProjectPropertyInstance property in metadata.GlobalProperties)
            {
                globalProperties.Add(property.Name, property.EvaluatedValue);
            }

            string configurationHash = Precompute.Configuration.ComputeHash(metadata.ProjectFullPath, metadata.ToolsVersion, globalProperties);
            if (_configurationBuildersByHash.TryGetValue(configurationHash, out configurationBuilder))
            {
                _configurationBuilders.Add(metadata, configurationBuilder);
                return configurationBuilder;
            }

            var itemDefinitions = new List<Precompute.ItemDefinition>();
            var configuration = new Precompute.Configuration(_configurations.Count, metadata.ProjectFullPath, metadata.ToolsVersion, globalProperties, itemDefinitions);
            configurationBuilder = new ConfigurationBuilder(configuration, itemDefinitions);
            _configurationBuilders.Add(metadata, configurationBuilder);
            _configurationBuildersByHash.Add(configuration.Hash, configurationBuilder);
            _configurations.Add(configuration);
            return configurationBuilder;
        }

        internal void AddNode(NodeBuilder builder)
        {
            _nodes.Add(new Precompute.Node(++_nextNodeId, builder.Configuration.Configuration.Id, builder.TargetName, builder.TargetBatchIndex, builder.Location,
                builder.WorkingDirectory, builder.Inputs, builder.Outputs, builder.Tasks));
        }

        internal void Validate()
        {
            var producers = new Dictionary<string, Precompute.Node>(FileUtilities.PathComparer);
            foreach (Precompute.Node node in _nodes)
            {
                foreach (string output in node.Outputs)
                {
                    if (producers.TryGetValue(output, out Precompute.Node existingProducer))
                    {
                        ProjectErrorUtilities.ThrowInvalidProject(node.Location, "PrecomputeDuplicateOutput", output, DescribeNode(existingProducer), DescribeNode(node));
                    }

                    producers.Add(output, node);
                }
            }
        }

        private static string DescribeNode(Precompute.Node node) => $"{node.TargetName} (configuration {node.ConfigurationId}, batch {node.TargetBatchIndex})";
    }

    internal sealed class ConfigurationBuilder
    {
        private readonly List<Precompute.ItemDefinition> _itemDefinitions;
        private readonly Dictionary<ProjectItemDefinitionInstance, int> _itemDefinitionIds = new();

        internal ConfigurationBuilder(Precompute.Configuration configuration, List<Precompute.ItemDefinition> itemDefinitions)
        {
            Configuration = configuration;
            _itemDefinitions = itemDefinitions;
        }

        internal Precompute.Configuration Configuration { get; }

        internal int GetOrAddItemDefinition(ProjectItemDefinitionInstance itemDefinition)
        {
            if (_itemDefinitionIds.TryGetValue(itemDefinition, out int id))
            {
                return id;
            }

            id = _itemDefinitions.Count;
            _itemDefinitions.Add(Precompute.ItemDefinition.Capture(id, itemDefinition));
            _itemDefinitionIds.Add(itemDefinition, id);
            return id;
        }

        internal Precompute.Item CaptureItem(ITaskItem item)
        {
            if (item is ProjectItemInstance.TaskItem projectItem)
            {
                int[] itemDefinitionIds = projectItem.ItemDefinitions.Select(GetOrAddItemDefinition).ToArray();
                return new Precompute.Item(projectItem.IncludeEscaped, projectItem.IncludeBeforeWildcardExpansionEscaped,
                    projectItem.DirectMetadata.ToDictionary(metadatum => metadatum.Key, metadatum => metadatum.Value, MSBuildNameIgnoreCaseComparer.Default),
                    itemDefinitionIds, projectItem.DefiningFileEscaped);
            }

            var directMetadata = new Dictionary<string, string>(MSBuildNameIgnoreCaseComparer.Default);
            string includeEscaped;
            string definingFileEscaped;
            if (item is ITaskItem2 item2)
            {
                includeEscaped = item2.EvaluatedIncludeEscaped;
                definingFileEscaped = item2.GetMetadataValueEscaped(ItemSpecModifiers.DefiningProjectFullPath);
                ImportMetadata(directMetadata, item2.CloneCustomMetadataEscaped(), valuesAreEscaped: true);
                string recursiveDir = item2.GetMetadataValueEscaped(ItemSpecModifiers.RecursiveDir);
                if (!string.IsNullOrEmpty(recursiveDir))
                {
                    directMetadata[ItemSpecModifiers.RecursiveDir] = recursiveDir;
                }
            }
            else
            {
                includeEscaped = EscapingUtilities.Escape(item.ItemSpec);
                definingFileEscaped = EscapingUtilities.Escape(item.GetMetadata(ItemSpecModifiers.DefiningProjectFullPath), cache: true);
                ImportMetadata(directMetadata, item.CloneCustomMetadata(), valuesAreEscaped: false);
                string recursiveDir = item.GetMetadata(ItemSpecModifiers.RecursiveDir);
                if (!string.IsNullOrEmpty(recursiveDir))
                {
                    directMetadata[ItemSpecModifiers.RecursiveDir] = EscapingUtilities.Escape(recursiveDir);
                }
            }

            return new Precompute.Item(includeEscaped, includeEscaped, directMetadata, [], definingFileEscaped);
        }

        private static void ImportMetadata(Dictionary<string, string> destination, IDictionary metadata, bool valuesAreEscaped)
        {
            if (metadata == null)
            {
                return;
            }

            foreach (DictionaryEntry entry in metadata)
            {
                destination[(string)entry.Key] = valuesAreEscaped ? (string)entry.Value ?? string.Empty : EscapingUtilities.Escape((string)entry.Value) ?? string.Empty;
            }
        }
    }

    internal sealed class NodeBuilder
    {
        internal NodeBuilder(ConfigurationMetadata configurationMetadata, string targetName, int targetBatchIndex, Microsoft.Build.Construction.ElementLocation location,
            Microsoft.Build.Construction.ElementLocation onErrorLocation, string workingDirectory, IEnumerable<string> inputs, IEnumerable<string> outputs)
        {
            ConfigurationMetadata = configurationMetadata;
            TargetName = targetName;
            TargetBatchIndex = targetBatchIndex;
            Location = location;
            OnErrorLocation = onErrorLocation;
            WorkingDirectory = workingDirectory;
            Inputs = inputs.ToList();
            Outputs = outputs.ToList();
        }

        internal ConfigurationMetadata ConfigurationMetadata { get; }
        internal ConfigurationBuilder Configuration { get; set; }
        internal string TargetName { get; }
        internal int TargetBatchIndex { get; }
        internal Microsoft.Build.Construction.ElementLocation Location { get; }
        internal Microsoft.Build.Construction.ElementLocation OnErrorLocation { get; }
        internal string WorkingDirectory { get; }
        internal List<string> Inputs { get; }
        internal List<string> Outputs { get; }
        internal List<Precompute.TaskInvocation> Tasks { get; } = [];
    }
}
