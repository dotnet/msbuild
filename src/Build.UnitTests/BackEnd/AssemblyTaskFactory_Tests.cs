// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Engine.UnitTests;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;
using InvalidProjectFileException = Microsoft.Build.Exceptions.InvalidProjectFileException;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    /// <summary>
    /// Tests for the assembly task factory
    /// </summary>
    public class AssemblyTaskFactory_Tests
    {
        /// <summary>
        ///  A well instantiated task factory
        /// </summary>
        private AssemblyTaskFactory _taskFactory;

        /// <summary>
        /// The load info about a task to wrap in the assembly task factory
        /// </summary>
        private AssemblyLoadInfo _loadInfo;

        /// <summary>
        /// Creates a stub TaskEnvironment for testing.
        /// </summary>
        private static TaskEnvironment CreateStubTaskEnvironment() => TaskEnvironmentHelper.CreateForTest();

        /// <summary>
        /// Initialize a task factory
        /// </summary>
        public AssemblyTaskFactory_Tests()
        {
            SetupTaskFactory(TaskHostParameters.Empty, false);
        }

        #region AssemblyTaskFactory
        #region ExpectExceptions
        /// <summary>
        /// Make sure we get an invalid project file exception when a null load info is passed to the factory
        /// </summary>
        [Fact]
        public void NullLoadInfo()
        {
            Assert.Throws<ArgumentNullException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.InitializeFactory(null, "TaskToTestFactories", new Dictionary<string, TaskPropertyInfo>(), string.Empty, TaskHostParameters.Empty, false, null, ElementLocation.Create("NONE"), String.Empty);
            });
        }
        /// <summary>
        /// Make sure we get an invalid project file exception when a null task name is passed to the factory
        /// </summary>
        [Fact]
        public void NullTaskName()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.InitializeFactory(_loadInfo, null, new Dictionary<string, TaskPropertyInfo>(), string.Empty, TaskHostParameters.Empty, false, null, ElementLocation.Create("NONE"), String.Empty);
            });
        }
        /// <summary>
        /// Make sure we get an invalid project file exception when an empty task name is passed to the factory
        /// </summary>
        [Fact]
        public void EmptyTaskName()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.InitializeFactory(_loadInfo, String.Empty, new Dictionary<string, TaskPropertyInfo>(), string.Empty, TaskHostParameters.Empty, false, null, ElementLocation.Create("NONE"), String.Empty);
            });
        }
        /// <summary>
        /// Make sure we get an invalid project file exception when the task is not in the info
        /// </summary>
        [Fact]
        public void GoodTaskNameButNotInInfo()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.InitializeFactory(_loadInfo, "RandomTask", new Dictionary<string, TaskPropertyInfo>(), string.Empty, TaskHostParameters.Empty, false, null, ElementLocation.Create("NONE"), String.Empty);
            });
        }
        /// <summary>
        /// Make sure we get an internal error when we call the initialize factory on the public method.
        /// This is done because we cannot properly initialize the task factory using the public interface and keep
        /// backwards compatibility with orcas and whidbey.
        /// </summary>
        [Fact]
        public void CallPublicInitializeFactory()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.Initialize(String.Empty, new Dictionary<string, TaskPropertyInfo>(), String.Empty, null);
            });
        }

        /// <summary>
        /// Make sure we get an internal error when we call the ITaskFactory2 version of initialize factory.
        /// This is done because we cannot properly initialize the task factory using the public interface and keep
        /// backwards compatibility with orcas and whidbey.
        /// </summary>
        [Fact]
        public void CallPublicInitializeFactory2()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                AssemblyTaskFactory taskFactory = new AssemblyTaskFactory();
                taskFactory.Initialize(String.Empty, TaskHostParameters.Empty, new Dictionary<string, TaskPropertyInfo>(), String.Empty, null);
            });
        }
        #endregion

        /// <summary>
        /// Verify that we can ask the factory if a given task is in the factory and get the correct result back
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryGoodName()
        {
            Assert.True(_taskFactory.TaskNameCreatableByFactory("TaskToTestFactories", TaskHostParameters.Empty, String.Empty, null, ElementLocation.Create(".", 1, 1)));
        }

        /// <summary>
        /// Expect a false answer when we ask for a task which is not in the factory.
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryNotInAssembly()
        {
            Assert.False(_taskFactory.TaskNameCreatableByFactory("NotInAssembly", TaskHostParameters.Empty, String.Empty, null, ElementLocation.Create(".", 1, 1)));
        }

        /// <summary>
        /// Expect a false answer when we ask for a task which is not in the factory.
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryNotInAssemblyEmptyTaskName()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                _taskFactory.TaskNameCreatableByFactory(String.Empty, TaskHostParameters.Empty, String.Empty, null, ElementLocation.Create(".", 1, 1));
            });
        }
        /// <summary>
        /// Expect a false answer when we ask for a task which is not in the factory.
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryNullTaskName()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                _taskFactory.TaskNameCreatableByFactory(null, TaskHostParameters.Empty, String.Empty, null, ElementLocation.Create(".", 1, 1));
            });
        }
        /// <summary>
        /// Make sure that when an explicitly matching identity is specified (e.g. the identity is non-empty),
        /// it still counts as correct.
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryMatchingIdentity()
        {
            TaskHostParameters factoryIdentityParameters = new (XMakeAttributes.MSBuildRuntimeValues.currentRuntime, XMakeAttributes.MSBuildArchitectureValues.currentArchitecture);
            SetupTaskFactory(factoryIdentityParameters, false /* don't want task host */);

            TaskHostParameters taskIdentityParameters = new(XMakeAttributes.GetCurrentMSBuildRuntime(), XMakeAttributes.GetCurrentMSBuildArchitecture());

            Assert.True(_taskFactory.TaskNameCreatableByFactory("TaskToTestFactories", taskIdentityParameters, String.Empty, null, ElementLocation.Create(".", 1, 1)));
        }

        /// <summary>
        /// Verify that if the task identity parameters don't match the factory identity, TaskNameCreatableByFactory
        /// returns false.
        /// </summary>
        [Fact]
        public void CreatableByTaskFactoryMismatchedIdentity()
        {
            TaskHostParameters factoryIdentityParameters = new (XMakeAttributes.MSBuildRuntimeValues.clr2, XMakeAttributes.MSBuildArchitectureValues.currentArchitecture);

            SetupTaskFactory(factoryIdentityParameters, false /* don't want task host */);

            TaskHostParameters taskIdentityParameters = new(XMakeAttributes.MSBuildRuntimeValues.clr4, XMakeAttributes.MSBuildArchitectureValues.currentArchitecture);

            Assert.False(_taskFactory.TaskNameCreatableByFactory("TaskToTestFactories", taskIdentityParameters, String.Empty, null, ElementLocation.Create(".", 1, 1)));
        }

        /// <summary>
        /// Make sure the number of properties retrieved from the task factory are the same number retrieved from the type directly.
        /// </summary>
        [Fact]
        public void VerifyGetTaskParameters()
        {
            TaskPropertyInfo[] propertyInfos = _taskFactory.GetTaskParameters();
            LoadedType comparisonType = new LoadedType(typeof(TaskToTestFactories), _loadInfo, typeof(TaskToTestFactories).Assembly, typeof(ITaskItem));
            PropertyInfo[] comparisonInfo = comparisonType.Type.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            Assert.Equal(comparisonInfo.Length, propertyInfos.Length);

            bool foundExpectedParameter = false;
            bool foundNotExpectedParameter = false;

            for (int i = 0; i < propertyInfos.Length; i++)
            {
                if (propertyInfos[i].Name.Equals("ExpectedParameter", StringComparison.OrdinalIgnoreCase))
                {
                    foundExpectedParameter = true;
                }

                if (propertyInfos[i].Name.Equals("NotExpectedParameter", StringComparison.OrdinalIgnoreCase))
                {
                    foundNotExpectedParameter = true;
                }
            }

            Assert.True(foundExpectedParameter);
            Assert.False(foundNotExpectedParameter);
        }

        /// <summary>
        /// Verify a good task can be created.
        /// </summary>
        [Fact]
        public void VerifyGoodTaskInstantiation()
        {
            ITask createdTask = null;
            try
            {
                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                createdTask.ShouldNotBeNull();
                createdTask.ShouldNotBeOfType<TaskHostTask>();
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that does not use the task host can be created when passed "don't care"
        /// for the task invocation task host parameters.
        /// </summary>
        [Fact]
        public void VerifyMatchingTaskParametersDontLaunchTaskHost1()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.MSBuildArchitectureValues.any);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.False(createdTask is TaskHostTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that does not use the task host can be created when passed task host
        /// parameters that explicitly match the current process.
        /// </summary>
        [Fact]
        public void VerifyMatchingTaskParametersDontLaunchTaskHost2()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.GetCurrentMSBuildRuntime(), XMakeAttributes.GetCurrentMSBuildArchitecture());

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.False(createdTask is TaskHostTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that does not use the task host can be created when passed "don't care"
        /// for the task invocation task host parameters.
        /// </summary>
        [Fact]
        public void VerifyMatchingUsingTaskParametersDontLaunchTaskHost1()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.MSBuildArchitectureValues.any);

                SetupTaskFactory(taskParameters, false /* don't want task host */);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.False(createdTask is TaskHostTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that does not use the task host can be created when passed task host
        /// parameters that explicitly match the current process.
        /// </summary>
        [Fact]
        public void VerifyMatchingUsingTaskParametersDontLaunchTaskHost2()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.GetCurrentMSBuildArchitecture());

                SetupTaskFactory(taskParameters, false /* don't want task host */);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.False(createdTask is TaskHostTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when passed task host
        /// parameters that explicitly do not match the current process.
        /// </summary>
        [Fact]
        public void VerifyMatchingParametersDontLaunchTaskHost()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters factoryParameters = new (XMakeAttributes.GetCurrentMSBuildRuntime());

                SetupTaskFactory(factoryParameters, false /* don't want task host */);

                TaskHostParameters taskParameters = new (architecture: XMakeAttributes.MSBuildArchitectureValues.currentArchitecture);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.False(createdTask is TaskHostTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when passed task host
        /// parameters that explicitly do not match the current process.
        /// </summary>
        [Fact]
        public void VerifyNonmatchingUsingTaskParametersLaunchTaskHost()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.clr2, XMakeAttributes.MSBuildArchitectureValues.any);

                SetupTaskFactory(taskParameters, false /* don't want task host */);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when passed task host
        /// parameters that explicitly do not match the current process.
        /// </summary>
        [Fact]
        public void VerifyNonmatchingTaskParametersLaunchTaskHost()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new(XMakeAttributes.MSBuildRuntimeValues.clr2, XMakeAttributes.MSBuildArchitectureValues.any);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when passed task host
        /// parameters that explicitly do not match the current process.
        /// </summary>
        [Fact]
        public void VerifyNonmatchingParametersLaunchTaskHost()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters factoryParameters = new (XMakeAttributes.MSBuildRuntimeValues.clr2);

                SetupTaskFactory(factoryParameters, false /* don't want task host */);

                TaskHostParameters taskParameters = new(architecture: XMakeAttributes.MSBuildArchitectureValues.any);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when the task factory is
        /// explicitly instructed to launch the task host.
        /// </summary>
        [Fact]
        public void VerifyExplicitlyLaunchTaskHost()
        {
            ITask createdTask = null;
            try
            {
                SetupTaskFactory(TaskHostParameters.Empty, true /* want task host */, true);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when the task factory is
        /// explicitly instructed to launch the task host.
        /// </summary>
        [Fact]
        public void VerifyExplicitlyLaunchTaskHostEvenIfParametersMatch1()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.MSBuildArchitectureValues.any);

                SetupTaskFactory(taskParameters, true /* want task host */, isTaskHostFactory: true);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when the task factory is
        /// explicitly instructed to launch the task host.
        /// </summary>
        [Fact]
        public void VerifyExplicitlyLaunchTaskHostEvenIfParametersMatch2()
        {
            ITask createdTask = null;
            try
            {
                SetupTaskFactory(TaskHostParameters.Empty, true /* want task host */, true);

                TaskHostParameters taskParameters = new (XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.MSBuildArchitectureValues.any);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

#nullable enable
        [Fact]
        public void InitializeFactory_CanDeferTaskTypeLoadForExternalTask()
        {
            AssemblyLoadInfo loadInfo = AssemblyLoadInfo.Create(
                assemblyName: null,
                typeof(TaskToTestFactories).GetTypeInfo().Assembly.Location);
            AssemblyTaskFactory taskFactory = new();
            TaskHostParameters hostParameters = new(
                XMakeAttributes.MSBuildRuntimeValues.net,
                XMakeAttributes.MSBuildArchitectureValues.any);
            TestLoggingContext loggingContext = new(null!, new BuildEventContext(1, 2, 3, 4));
            ElementLocation location = ElementLocation.Create("NONE");

            AssemblyTaskFactory.TaskRegistration registration = taskFactory.InitializeFactory(
                loadInfo,
                "Example.TaskResolvedOnlyInTheTaskHost",
                new Dictionary<string, TaskPropertyInfo>(),
                string.Empty,
                hostParameters,
                taskHostExplicitlyRequested: false,
                loggingContext,
                location,
                string.Empty,
                deferTaskTypeLoad: true);

            (registration is AssemblyTaskFactory.TaskRegistration.Deferred).ShouldBeTrue();
            taskFactory.FactoryName.ShouldBe(loadInfo.AssemblyLocation);
            taskFactory.GetTaskParameters().ShouldBeEmpty();
            taskFactory.TaskNameCreatableByFactory("TaskResolvedOnlyInTheTaskHost", hostParameters, string.Empty, null!, location).ShouldBeTrue();
            taskFactory.TaskNameCreatableByFactory(nameof(TaskToTestFactories), hostParameters, string.Empty, null!, location).ShouldBeFalse();
        }

        [Fact]
        public void InvocationSelectsPreparedTaskHost_LeavesCompatibleAssemblyInProcess()
        {
            TaskAssemblyMetadata? assemblyMetadata = TaskRoutingMetadata.ReadTaskAssemblyMetadata(typeof(AssemblyTaskFactory).Assembly.Location);
            assemblyMetadata.ShouldNotBeNull();

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                TaskHostParameters.Empty,
                TaskHostParameters.Empty,
                assemblyMetadata).ShouldBeFalse();
        }

        [Fact]
        public void InvocationSelectsPreparedTaskHost_LeavesPortableAssemblyInProcess()
        {
            // netstandard assemblies read as CLR4 metadata but load in either runtime.
            string portableTask = Path.Combine(AppContext.BaseDirectory, "PortableTask", "PortableTask.dll");
            TaskAssemblyMetadata? assemblyMetadata = TaskRoutingMetadata.ReadTaskAssemblyMetadata(portableTask);
            assemblyMetadata.ShouldNotBeNull();
            assemblyMetadata.Runtime.ShouldBe(XMakeAttributes.MSBuildRuntimeValues.clr4);

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                TaskHostParameters.Empty,
                TaskHostParameters.Empty,
                assemblyMetadata).ShouldBeFalse();
            AssemblyTaskFactory.AssemblyMetadataForcesTaskHost(
                TaskHostParameters.Empty,
                TaskHostParameters.Empty,
                assemblyMetadata).ShouldBeFalse();
        }

        [Fact]
        public void InvocationSelectsPreparedTaskHostForClr4ExternalRoute()
        {
            string currentArchitecture = XMakeAttributes.GetCurrentMSBuildArchitecture();
            string otherArchitecture = currentArchitecture == XMakeAttributes.MSBuildArchitectureValues.x86
                ? XMakeAttributes.MSBuildArchitectureValues.x64
                : XMakeAttributes.MSBuildArchitectureValues.x86;
            TaskHostParameters clr4TaskHostParameters = new(
                XMakeAttributes.MSBuildRuntimeValues.clr4,
                otherArchitecture);

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                TaskHostParameters.Empty,
                clr4TaskHostParameters).ShouldBeTrue();

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                clr4TaskHostParameters,
                TaskHostParameters.Empty).ShouldBeTrue();
        }

        [Fact]
        public void InvocationDoesNotSelectPreparedTaskHostForClr2()
        {
            TaskHostParameters clr2TaskHostParameters = new(
                XMakeAttributes.MSBuildRuntimeValues.clr2,
                XMakeAttributes.MSBuildArchitectureValues.any);

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                TaskHostParameters.Empty,
                clr2TaskHostParameters).ShouldBeFalse();
        }

        [Fact]
        public void Clr4TaskPreparationChangeWaveCanBeDisabled()
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLEFEATURESFROMVERSION", "18.15");
            ChangeWaves.ResetStateForTests();

            string currentArchitecture = XMakeAttributes.GetCurrentMSBuildArchitecture();
            string otherArchitecture = currentArchitecture == XMakeAttributes.MSBuildArchitectureValues.x86
                ? XMakeAttributes.MSBuildArchitectureValues.x64
                : XMakeAttributes.MSBuildArchitectureValues.x86;
            TaskHostParameters clr4TaskHostParameters = new(
                XMakeAttributes.MSBuildRuntimeValues.clr4,
                otherArchitecture);

            AssemblyTaskFactory.InvocationSelectsPreparedTaskHost(
                TaskHostParameters.Empty,
                clr4TaskHostParameters).ShouldBeFalse();

            AssemblyTaskFactory taskFactory = new();
            AssemblyTaskFactory.TaskRegistration registration = taskFactory.InitializeFactory(
                AssemblyLoadInfo.Create(assemblyName: null, typeof(TaskToTestFactories).Assembly.Location),
                nameof(TaskToTestFactories),
                new Dictionary<string, TaskPropertyInfo>(),
                string.Empty,
                clr4TaskHostParameters,
                taskHostExplicitlyRequested: false,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                ElementLocation.Create("NONE"),
                string.Empty);
            (registration is LoadedType).ShouldBeTrue();
        }

        [Fact]
        public void InitializeFactory_DisableTaskHostPreparationUsesLegacyLoad()
        {
            using TestEnvironment env = TestEnvironment.Create();
            env.SetEnvironmentVariable("MSBUILDDISABLETASKHOSTPREPARATION", "1");

            AssemblyTaskFactory taskFactory = new();
            AssemblyLoadInfo loadInfo = AssemblyLoadInfo.Create(
                assemblyName: null,
                typeof(TaskToTestFactories).GetTypeInfo().Assembly.Location);
            TaskHostParameters hostParameters = new(
                XMakeAttributes.MSBuildRuntimeValues.net,
                XMakeAttributes.MSBuildArchitectureValues.any);

            AssemblyTaskFactory.TaskRegistration registration = taskFactory.InitializeFactory(
                loadInfo,
                nameof(TaskToTestFactories),
                new Dictionary<string, TaskPropertyInfo>(),
                string.Empty,
                hostParameters,
                taskHostExplicitlyRequested: true,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                ElementLocation.Create("NONE"),
                string.Empty,
                deferTaskTypeLoad: true);

            (registration is LoadedType).ShouldBeTrue();
        }

#if NET
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PreparedHostForwardsConsoleOnlyForMultiThreadedCompatibility(bool requestsOtherArchitecture)
        {
            Type taskType = typeof(Microsoft.Build.Engine.UnitTests.BackEnd.NonEnlightenedTestTask);
            AssemblyTaskFactory factory = new();
            ElementLocation location = ElementLocation.Create("test.proj");
            factory.InitializeFactory(
                AssemblyLoadInfo.Create(assemblyName: null, taskType.Assembly.Location),
                taskType.FullName!,
                new Dictionary<string, TaskPropertyInfo>(),
                string.Empty,
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: false,
                new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                location,
                location.File,
                isMultiThreadedBuild: true);

            string otherArchitecture = XMakeAttributes.GetCurrentMSBuildArchitecture() == XMakeAttributes.MSBuildArchitectureValues.x86
                ? XMakeAttributes.MSBuildArchitectureValues.x64
                : XMakeAttributes.MSBuildArchitectureValues.x86;
            TaskHostParameters invocationParameters = requestsOtherArchitecture
                ? new TaskHostParameters(runtime: null, architecture: otherArchitecture)
                : TaskHostParameters.Empty;

            var task = factory.CreateTaskInstance(
                location,
                null!,
                new MockHost(new BuildParameters { MultiThreaded = true }),
                invocationParameters,
                projectFile: location.File,
                hostServices: null!,
                isOutOfProc: false,
                scheduledNodeId: NodeManager.FirstMultiThreadedNodeId,
                _ => null!,
                CreateStubTaskEnvironment()).ShouldBeOfType<TaskHostTask>();

            task.RequiresTaskPreparation.ShouldBeTrue();
            task.ForwardConsoleOutput.ShouldBe(!requestsOtherArchitecture);
        }

        [Fact]
        public void InitializeFactory_DefersTaskLoadingOnlyForPreparedTaskHostRoutes()
        {
            Type unmarkedTaskType = typeof(Microsoft.Build.Engine.UnitTests.BackEnd.NonEnlightenedTestTask);
            InitializeFactoryForTask(
                unmarkedTaskType,
                unmarkedTaskType.FullName!,
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: true).ShouldBeTrue();
            InitializeFactoryForTask(
                unmarkedTaskType,
                nameof(Microsoft.Build.Engine.UnitTests.BackEnd.NonEnlightenedTestTask),
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: true).ShouldBeTrue();
            InitializeFactoryForTask(
                unmarkedTaskType,
                unmarkedTaskType.FullName!,
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: true,
                useAssemblyName: true).ShouldBeTrue();

            Type markedTaskType = typeof(Microsoft.Build.Engine.UnitTests.BackEnd.AttributeTestTask);
            InitializeFactoryForTask(
                markedTaskType,
                markedTaskType.FullName!,
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: true).ShouldBeFalse();

            string currentArchitecture = XMakeAttributes.GetCurrentMSBuildArchitecture();
            string otherArchitecture = currentArchitecture.Equals(XMakeAttributes.MSBuildArchitectureValues.x86, StringComparison.OrdinalIgnoreCase)
                ? XMakeAttributes.MSBuildArchitectureValues.x64
                : XMakeAttributes.MSBuildArchitectureValues.x86;
            TaskHostParameters netTaskHostParameters = new(XMakeAttributes.MSBuildRuntimeValues.net, otherArchitecture);
            InitializeFactoryForTask(
                unmarkedTaskType,
                unmarkedTaskType.FullName!,
                netTaskHostParameters,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: false).ShouldBeTrue();

            TaskHostParameters clr4TaskHostParameters = new(XMakeAttributes.MSBuildRuntimeValues.clr4, otherArchitecture);
            InitializeFactoryForTask(
                unmarkedTaskType,
                unmarkedTaskType.FullName!,
                clr4TaskHostParameters,
                taskHostExplicitlyRequested: false,
                isMultiThreadedBuild: true).ShouldBeTrue();

            InitializeFactoryForTask(
                unmarkedTaskType,
                unmarkedTaskType.FullName!,
                TaskHostParameters.Empty,
                taskHostExplicitlyRequested: true,
                isMultiThreadedBuild: false).ShouldBeTrue();

            static bool InitializeFactoryForTask(
                Type taskType,
                string taskName,
                in TaskHostParameters factoryIdentityParameters,
                bool taskHostExplicitlyRequested,
                bool isMultiThreadedBuild,
                bool useAssemblyName = false)
            {
                AssemblyLoadInfo loadInfo = useAssemblyName
                    ? AssemblyLoadInfo.Create(taskType.Assembly.FullName, assemblyFile: null)
                    : AssemblyLoadInfo.Create(assemblyName: null, taskType.Assembly.Location);
                AssemblyTaskFactory taskFactory = new();

                AssemblyTaskFactory.TaskRegistration registration = taskFactory.InitializeFactory(
                    loadInfo,
                    taskName,
                    new Dictionary<string, TaskPropertyInfo>(),
                    string.Empty,
                    factoryIdentityParameters,
                    taskHostExplicitlyRequested,
                    new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                    ElementLocation.Create("NONE"),
                    string.Empty,
                    isMultiThreadedBuild);

                bool deferred = registration is AssemblyTaskFactory.TaskRegistration.Deferred;
                if (deferred)
                {
                    taskFactory.GetTaskParameters().ShouldBeEmpty();
                }

                return deferred;
            }
        }
#endif
#nullable disable

        [Fact]
        public void ExplicitAssemblyNameTaskHostDoesNotForwardConsoleInMultiThreadedMode()
        {
            ITask createdTask = null;
            try
            {
                TaskHostParameters factoryParameters = TaskHostParameters.Empty.WithTaskHostFactoryExplicitlyRequested(true);
                _taskFactory = new AssemblyTaskFactory();
                _loadInfo = AssemblyLoadInfo.Create(typeof(TaskToTestFactories).GetTypeInfo().Assembly.FullName, assemblyFile: null);
                _taskFactory.InitializeFactory(
                    _loadInfo,
                    nameof(TaskToTestFactories),
                    new Dictionary<string, TaskPropertyInfo>(),
                    string.Empty,
                    factoryParameters,
                    taskHostExplicitlyRequested: true,
                    new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)),
                    ElementLocation.Create("NONE"),
                    string.Empty);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(new BuildParameters { MultiThreaded = true }),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: NodeManager.FirstMultiThreadedNodeId,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());

                TaskHostTask taskHostTask = createdTask.ShouldBeOfType<TaskHostTask>();
                taskHostTask.ForwardConsoleOutput.ShouldBeFalse();
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Verify a good task that uses the task host can be created when the task factory is
        /// explicitly instructed to launch the task host.
        /// </summary>
        [Fact]
        public void VerifySameFactoryCanGenerateDifferentTaskInstances()
        {
            ITask createdTask = null;
            TaskHostParameters factoryParameters = new TaskHostParameters(XMakeAttributes.MSBuildRuntimeValues.any, XMakeAttributes.MSBuildArchitectureValues.any);

            SetupTaskFactory(factoryParameters, explicitlyLaunchTaskHost: false, isTaskHostFactory: false);

            try
            {
                // #1: don't launch task host
                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    TaskHostParameters.Empty,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsNotType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }

            try
            {
                // #2: launch task host
                TaskHostParameters taskParameters = new(XMakeAttributes.MSBuildRuntimeValues.clr2, XMakeAttributes.MSBuildArchitectureValues.currentArchitecture);

                createdTask = _taskFactory.CreateTaskInstance(
                    ElementLocation.Create("MSBUILD"),
                    null,
                    new MockHost(),
                    taskParameters,
                    projectFile: "proj.proj",
                    hostServices: null,
#if FEATURE_APPDOMAIN
                    new AppDomainSetup(),
#endif
                    false,
                    scheduledNodeId: 1,
                    (string propName) => ProjectPropertyInstance.Create("test", "test"),
                    CreateStubTaskEnvironment());
                Assert.NotNull(createdTask);
                Assert.IsType<TaskHostTask>(createdTask);
            }
            finally
            {
                if (createdTask != null)
                {
                    _taskFactory.CleanupTask(createdTask);
                }
            }
        }

        /// <summary>
        /// Abstract out the creation of the new AssemblyTaskFactory with default task, and
        /// with some basic validation.
        /// </summary>
        private void SetupTaskFactory(TaskHostParameters factoryParameters, bool explicitlyLaunchTaskHost = false, bool isTaskHostFactory = false)
        {
            _taskFactory = new AssemblyTaskFactory();
            _loadInfo = explicitlyLaunchTaskHost || isTaskHostFactory
                ? AssemblyLoadInfo.Create(assemblyName: null, typeof(TaskToTestFactories).GetTypeInfo().Assembly.Location)
                : AssemblyLoadInfo.Create(typeof(TaskToTestFactories).GetTypeInfo().Assembly.FullName, assemblyFile: null);
            if (explicitlyLaunchTaskHost)
            {
                factoryParameters = factoryParameters.WithTaskHostFactoryExplicitlyRequested(true);
            }

            AssemblyTaskFactory.TaskRegistration registration = _taskFactory.InitializeFactory(_loadInfo, "TaskToTestFactories", new Dictionary<string, TaskPropertyInfo>(), string.Empty, factoryParameters, explicitlyLaunchTaskHost, new TestLoggingContext(null!, new BuildEventContext(1, 2, 3, 4)), ElementLocation.Create("NONE"), String.Empty);
            AssemblyLoadInfo registeredAssembly = registration switch
            {
                LoadedType loaded => loaded.Assembly,
                AssemblyTaskFactory.TaskRegistration.Deferred deferred => deferred.Assembly,
            };
            registeredAssembly.ShouldBe(_loadInfo);
        }

#endregion

        #region InternalClasses
        /// <summary>
        ///  Create a task which can be used to test the factories
        /// </summary>
        public class TaskToTestFactories
#if FEATURE_APPDOMAIN
            : AppDomainIsolatedTask
#else
            : Task
#endif
        {
            /// <summary>
            /// Give a parameter which can be considered expected
            /// </summary>
            public string ExpectedParameter
            {
                get;
                set;
            }

            /// <summary>
            /// Expect not to find this parameter as it is internal
            /// </summary>
            internal string NotExpected
            {
                get;
                set;
            }

            /// <summary>
            /// Execute the test
            /// </summary>
            public override bool Execute()
            {
                return true;
            }
        }
        #endregion
    }
}
