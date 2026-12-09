// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;

namespace BuildEngineCallbackTask
{
    /// <summary>
    ///  Asks the build engine to build a project. The CLR2 task host doesn't support build engine
    ///  callbacks, so it responds by logging MSB5022 from its own localized resources.
    /// </summary>
    public class BuildEngineCallbackTask : ITask
    {
        public IBuildEngine BuildEngine { get; set; }

        public ITaskHost HostObject { get; set; }

        public bool Execute()
        {
            IBuildEngine2 buildEngine2 = (IBuildEngine2)BuildEngine;
            return buildEngine2.BuildProjectFile(BuildEngine.ProjectFileOfTaskNode, new string[0], null, null, null);
        }
    }
}
