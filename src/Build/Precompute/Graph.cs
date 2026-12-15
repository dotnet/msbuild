// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.Build.BackEnd;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class Graph : ITranslatable
    {
        private List<Configuration> _configurations;
        private List<Node> _nodes;

        internal Graph(List<Configuration> configurations, List<Node> nodes)
        {
            _configurations = configurations;
            _nodes = nodes;
        }

        private Graph(ITranslator translator)
        {
            Translate(translator);
        }

        internal IReadOnlyList<Configuration> Configurations => _configurations;
        internal IReadOnlyList<Node> Nodes => _nodes;

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _configurations, Configuration.FactoryForDeserialization);
            translator.Translate(ref _nodes, Node.FactoryForDeserialization);
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);
        internal static Graph FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
