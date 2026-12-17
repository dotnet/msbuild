// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

#nullable disable

namespace Microsoft.Build.Tasks
{
    /// <summary>
    /// Sniffs input files for their assembly identities, and outputs a set of items with the identity information.
    /// </summary>
    /// <comment>
    ///  Input:  Assembly Include="foo.exe"
    ///  Output: Identity Include="Foo, Version=1.0.0.0", Name="Foo, Version="1.0.0.0"
    /// </comment>
    [MSBuildMultiThreadableTask]
    public class GetAssemblyIdentity : TaskExtension, IMultiThreadableTask
    {
        /// <inheritdoc />
        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        private ITaskItem[] _assemblyFiles;

        [Required]
        public ITaskItem[] AssemblyFiles
        {
            get
            {
                ArgumentNullException.ThrowIfNull(_assemblyFiles, nameof(AssemblyFiles));
                return _assemblyFiles;
            }
            set => _assemblyFiles = value;
        }

        [Output]
        public ITaskItem[] Assemblies { get; set; }

        public override bool Execute()
        {
            var list = new List<ITaskItem>();
            foreach (ITaskItem item in AssemblyFiles)
            {
                string assemblyPath = !string.IsNullOrEmpty(item.ItemSpec)
                    ? TaskEnvironment.GetAbsolutePath(item.ItemSpec)
                    : item.ItemSpec;

                AssemblyName an;
                try
                {
                    an = AssemblyName.GetAssemblyName(assemblyPath);
                }
                catch (BadImageFormatException e)
                {
                    Log.LogErrorWithCodeFromResources("GetAssemblyIdentity.CouldNotGetAssemblyName", item.ItemSpec, e.Message);
                    continue;
                }
                catch (Exception e) when (ExceptionHandling.IsIoRelatedException(e))
                {
                    Log.LogErrorWithCodeFromResources("GetAssemblyIdentity.CouldNotGetAssemblyName", item.ItemSpec, e.Message);
                    continue;
                }

                ITaskItem newItem = new TaskItem(an.FullName);
                newItem.SetMetadata("Name", an.Name);

                if (an.Version is { } version)
                {
                    newItem.SetMetadata("Version", version.ToString());
                }

                if (an.GetPublicKeyToken() is { } publicKeyToken)
                {
                    newItem.SetMetadata("PublicKeyToken", Convert.ToHexString(publicKeyToken));
                }

                if (an.CultureInfo is { } cultureInfo)
                {
                    newItem.SetMetadata("Culture", cultureInfo.ToString());
                }

                item.CopyMetadataTo(newItem);
                list.Add(newItem);
            }

            Assemblies = list.ToArray();
            return !Log.HasLoggedErrors;
        }
    }
}
