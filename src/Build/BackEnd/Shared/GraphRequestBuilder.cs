// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;

#nullable disable

namespace Microsoft.Build.BackEnd
{
    internal sealed class GraphRequestBuilder
    {
        private readonly GraphBuilder _graphBuilder;
        private readonly ConfigurationMetadata _configurationMetadata;
        private readonly Stack<NodeBuilder> _pausedNodes = new();
        private ConfigurationBuilder _configuration;

        internal GraphRequestBuilder(GraphBuilder graphBuilder, ConfigurationMetadata configuration)
        {
            ArgumentNullException.ThrowIfNull(graphBuilder);
            _graphBuilder = graphBuilder;
            _configurationMetadata = configuration;
        }

        internal NodeBuilder CurrentNode { get; private set; }
        internal Precompute.Graph Graph => _graphBuilder.Graph;

        internal void StartNode(string targetName, int targetBatchIndex, ElementLocation location, ElementLocation onErrorLocation, string workingDirectory,
            IEnumerable<string> inputs, IEnumerable<string> outputs)
        {
            Assumed.Null(CurrentNode, "A precompute node is already active.");
            CurrentNode = new NodeBuilder(_configurationMetadata, targetName, targetBatchIndex, location, onErrorLocation, workingDirectory, inputs, outputs);
        }

        internal Precompute.TaskParameter CaptureParameter(string expression, Expander<ProjectPropertyInstance, ProjectItemInstance> expander, ElementLocation location)
        {
            ConfigurationBuilder configuration = GetOrAddConfiguration();
            CurrentNode.Configuration = configuration;
            IntermediateExpansion expansion = expander.ExpandIntoIntermediateExpansion(expression, location);
            return new Precompute.TaskParameter(expansion, location, configuration.CaptureItem);
        }

        internal NodeBuilder PauseNode()
        {
            Assumed.NotNull(CurrentNode, "No precompute node is active.");
            NodeBuilder node = CurrentNode;
            _pausedNodes.Push(node);
            CurrentNode = null;
            return node;
        }

        internal void ResumeNode(NodeBuilder node)
        {
            Assumed.Null(CurrentNode, "A precompute node is already active.");
            Assumed.True(_pausedNodes.Count > 0 && ReferenceEquals(_pausedNodes.Peek(), node), "Precompute nodes must resume in stack order.");
            _pausedNodes.Pop();
            CurrentNode = node;
        }

        internal void EndNode(bool succeeded)
        {
            Assumed.NotNull(CurrentNode, "No precompute node is active.");
            NodeBuilder node = CurrentNode;
            CurrentNode = null;
            if (succeeded && node.Tasks.Count > 0)
            {
                node.Configuration ??= GetOrAddConfiguration();
                _graphBuilder.AddNode(node);
            }
        }

        private ConfigurationBuilder GetOrAddConfiguration() => _configuration ??= _graphBuilder.GetOrAddConfiguration(_configurationMetadata);
    }
}
