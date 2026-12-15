// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Framework;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class Node : ITranslatable
    {
        private int _id;
        private int _configurationId;
        private string _targetName;
        private int _targetBatchIndex;
        private ElementLocation _location;
        private string _workingDirectory;
        private List<string> _inputs;
        private List<string> _outputs;
        private List<TaskInvocation> _tasks;

        internal Node(int id, int configurationId, string targetName, int targetBatchIndex, ElementLocation location, string workingDirectory, IEnumerable<string> inputs,
            IEnumerable<string> outputs, IEnumerable<TaskInvocation> tasks)
        {
            _id = id;
            _configurationId = configurationId;
            _targetName = targetName;
            _targetBatchIndex = targetBatchIndex;
            _location = location;
            _workingDirectory = workingDirectory;
            _inputs = inputs.Distinct(FileUtilities.PathComparer).ToList();
            _outputs = outputs.Distinct(FileUtilities.PathComparer).ToList();
            _tasks = tasks.ToList();
        }

        private Node(ITranslator translator)
        {
            Translate(translator);
        }

        internal int Id => _id;
        internal int ConfigurationId => _configurationId;
        internal string TargetName => _targetName;
        internal int TargetBatchIndex => _targetBatchIndex;
        internal ElementLocation Location => _location;
        internal string WorkingDirectory => _workingDirectory;
        internal IReadOnlyList<string> Inputs => _inputs;
        internal IReadOnlyList<string> Outputs => _outputs;
        internal IReadOnlyList<TaskInvocation> Tasks => _tasks;

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _id);
            translator.Translate(ref _configurationId);
            translator.Translate(ref _targetName);
            translator.Translate(ref _targetBatchIndex);
            translator.Translate(ref _location, ElementLocation.FactoryForDeserialization);
            translator.Translate(ref _workingDirectory);
            translator.Translate(ref _inputs);
            translator.Translate(ref _outputs);
            translator.Translate(ref _tasks, TaskInvocation.FactoryForDeserialization);
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);
        internal static Node FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
