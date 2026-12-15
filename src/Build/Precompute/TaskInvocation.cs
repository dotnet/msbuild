// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class TaskInvocation : ITranslatable
    {
        private string _name;
        private string _registeredName;
        private string _taskFactory;
        private string _assemblyFile;
        private string _assemblyName;
        private ElementLocation _location;
        private Dictionary<string, TaskParameter> _parameters;

        internal TaskInvocation(string name, string registeredName, string taskFactory, string assemblyFile, string assemblyName, ElementLocation location,
            Dictionary<string, TaskParameter> parameters)
        {
            _name = name;
            _registeredName = registeredName;
            _taskFactory = taskFactory;
            _assemblyFile = assemblyFile;
            _assemblyName = assemblyName;
            _location = location;
            _parameters = parameters;
        }

        private TaskInvocation(ITranslator translator)
        {
            Translate(translator);
        }

        internal string Name => _name;
        internal string RegisteredName => _registeredName;
        internal string TaskFactory => _taskFactory;
        internal string AssemblyFile => _assemblyFile;
        internal string AssemblyName => _assemblyName;
        internal ElementLocation Location => _location;
        internal IReadOnlyDictionary<string, TaskParameter> Parameters => _parameters;

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _name);
            translator.Translate(ref _registeredName);
            translator.Translate(ref _taskFactory);
            translator.Translate(ref _assemblyFile);
            translator.Translate(ref _assemblyName);
            translator.Translate(ref _location, ElementLocation.FactoryForDeserialization);
            IDictionary<string, TaskParameter> parameters = _parameters;
            translator.TranslateDictionary(ref parameters, TranslateParameterKey, TranslateParameterValue,
                count => new Dictionary<string, TaskParameter>(count, System.StringComparer.OrdinalIgnoreCase));
            if (translator.Mode == TranslationDirection.ReadFromStream)
            {
                _parameters = (Dictionary<string, TaskParameter>)parameters;
            }
        }

        private static void TranslateParameterKey(ITranslator translator, ref string key) => translator.Translate(ref key);
        private static void TranslateParameterValue(ITranslator translator, ref TaskParameter value) => translator.Translate(ref value, TaskParameter.FactoryForDeserialization);
        void ITranslatable.Translate(ITranslator translator) => Translate(translator);
        internal static TaskInvocation FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
