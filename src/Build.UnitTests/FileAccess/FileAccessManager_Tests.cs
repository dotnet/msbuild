// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_REPORTFILEACCESSES

using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Experimental.FileAccess;
using Microsoft.Build.FileAccesses;
using Microsoft.Build.Framework;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.FileAccess
{
    public class FileAccessManager_Tests
    {
        [Fact]
        public void SandboxReportsBelongToTheRequestActivatedBeforeThem()
        {
            FileAccessManager manager = new();
            List<string> reported = [];
            using FileAccessManager.HandlerRegistration registration = manager.RegisterHandlers(
                (request, fileAccessData) => reported.Add($"{request.GlobalRequestId}: {fileAccessData.Path}"),
                (_, _) => { });
            BuildRequest? activeRequest = null;

            // The scheduler is ahead of the sandbox's reports.
            manager.RegisterRequest(CreateRequest(globalRequestId: 1));
            manager.RegisterRequest(CreateRequest(globalRequestId: 2));

            Report("node startup");
            Report(Activation(1));
            Report("parent starts");

            // The node transfers results for another node.
            Report(Completion(3));
            Report("parent continues");

            Report(Activation(2));
            Report("child");

            // The scheduler reuses the id of a request whose result could not satisfy an equivalent one.
            manager.RegisterRequest(CreateRequest(globalRequestId: 2));
            Report(Completion(2));
            Report("node idle");
            Report(Activation(2));
            Report("child again");
            Report(Completion(2));

            Report(Activation(1));
            Report("parent resumes");
            Report(Completion(1));
            Report("node shutdown");

            reported.ShouldBe(["1: parent starts", "1: parent continues", "2: child", "2: child again", "1: parent resumes"]);

            void Report(string path) => manager.ReportFileAccess(
                new FileAccessData(default, default, 0, 0, 0, 0, default, default, path, null, false, null, default),
                ref activeRequest);

            static string Activation(int globalRequestId) => $@"C:\{{MSBuildFileAccessActivation}}\{globalRequestId}";

            static string Completion(int globalRequestId) => $@"C:\{{MSBuildFileAccessCompletion}}\{globalRequestId}";

            static BuildRequest CreateRequest(int globalRequestId) => new(
                submissionId: 1,
                nodeRequestId: 1,
                configurationId: 1,
                escapedTargets: [],
                hostServices: null,
                parentBuildEventContext: BuildEventContext.Invalid,
                parentRequest: null)
            {
                GlobalRequestId = globalRequestId,
            };
        }
    }
}

#endif
