// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
#if FEATURE_APPDOMAIN
using System.Collections.Concurrent;
using System.Threading.Tasks;
#endif
using Microsoft.Build.BackEnd.Components.RequestBuilder;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
#if NETFRAMEWORK
using Microsoft.IO;
#else
using System.IO;
#endif

using Constants = Microsoft.Build.Framework.Constants;
using ElementLocation = Microsoft.Build.Construction.ElementLocation;
using TargetLoggingContext = Microsoft.Build.BackEnd.Logging.TargetLoggingContext;
using TaskLoggingContext = Microsoft.Build.BackEnd.Logging.TaskLoggingContext;

#nullable disable

namespace Microsoft.Build.BackEnd
{
    /// <summary>
    /// The assembly task factory is used to wrap and construct tasks which are from .net assemblies.
    /// </summary>
    internal class AssemblyTaskFactory : ITaskFactory3
    {
        #region Data

        /// <summary>
        /// The type loader to load types which derrive from ITask or ITask2
        /// </summary>
        private readonly TypeLoader _typeLoader = TypeLoader.Create<ITask>();

        /// <summary>
        /// Name of the task wrapped by the task factory
        /// </summary>
        private string _taskName = null;

#nullable enable
        internal union TaskRegistration(LoadedType, TaskRegistration.Deferred)
        {
            internal sealed record Deferred(AssemblyLoadInfo Assembly, bool ForwardConsoleOutput, TaskAssemblyMetadata? AssemblyMetadata);
        }

        private TaskRegistration _registration;

        private union TaskExecutionPlan(LoadedType, ExternalTaskPlan);

        private LoadedType? WorkerResolvedType => _registration is LoadedType loadedType ? loadedType : null;
#nullable disable

        private TaskRoutingMetadata.MultiThreadableStatus _multiThreadableStatus = new TaskRoutingMetadata.MultiThreadableStatus.Unknown();

#if FEATURE_APPDOMAIN
        /// <summary>
        /// A cache of tasks and the AppDomains they are loaded in.
        /// </summary>
        private readonly ConcurrentDictionary<ITask, AppDomain> _tasksAndAppDomains = new ConcurrentDictionary<ITask, AppDomain>();
#endif

        /// <summary>
        ///  Parameters owned by this particular task host.
        /// </summary>
        private TaskHostParameters _factoryIdentityParameters;

        private bool _taskHostExplicitlyRequested;


        #endregion

        /// <summary>
        /// Initializes a new instance of the <see cref="AssemblyTaskFactory"/> class.
        /// </summary>
        internal AssemblyTaskFactory()
        {
        }

        #region Public Members

        /// <summary>
        /// Name of the factory. In this case the name is the assembly name which is wrapped by the factory
        /// </summary>
        public string FactoryName
        {
            get => TaskAssemblyLocation;
        }

        internal string TaskAssemblyLocation => _registration switch
        {
            LoadedType loadedType => loadedType.Assembly.AssemblyLocation,
            TaskRegistration.Deferred deferred => deferred.Assembly.AssemblyLocation,
        };

        /// <summary>
        /// Gets the type of task this factory creates.
        /// </summary>
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
        public Type TaskType
        {
            get { return WorkerResolvedType?.Type ?? typeof(TaskHostTask); }
        }

        /// <summary>
        /// Initializes this factory for instantiating tasks with a particular inline task block.
        /// </summary>
        /// <param name="taskName">Name of the task.</param>
        /// <param name="parameterGroup">The parameter group.</param>
        /// <param name="taskBody">The task body.</param>
        /// <param name="taskFactoryLoggingHost">The task factory logging host.</param>
        /// <returns>A value indicating whether initialization was successful.</returns>
        /// <remarks>
        /// <para>MSBuild engine will call this to initialize the factory. This should initialize the factory enough so that the factory can be asked
        /// whether or not task names can be created by the factory.</para>
        /// <para>
        /// The taskFactoryLoggingHost will log messages in the context of the target where the task is first used.
        /// </para>
        /// </remarks>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public bool Initialize(string taskName, IDictionary<string, TaskPropertyInfo> parameterGroup, string taskBody, IBuildEngine taskFactoryLoggingHost)
            => InternalError.Throw<bool>("Use internal call to properly initialize the assembly task factory");

        /// <summary>
        /// Initializes this factory for instantiating tasks with a particular inline task block and a set of UsingTask parameters.
        /// </summary>
        /// <param name="taskName">Name of the task.</param>
        /// <param name="factoryIdentityParameters">Special parameters that the task factory can use to modify how it executes tasks,
        /// such as Runtime and Architecture.  The key is the name of the parameter and the value is the parameter's value. This
        /// is the set of parameters that was set on the UsingTask using e.g. the UsingTask Runtime and Architecture parameters.</param>
        /// <param name="parameterGroup">The parameter group.</param>
        /// <param name="taskBody">The task body.</param>
        /// <param name="taskFactoryLoggingHost">The task factory logging host.</param>
        /// <returns>A value indicating whether initialization was successful.</returns>
        /// <remarks>
        /// <para>MSBuild engine will call this to initialize the factory. This should initialize the factory enough so that the
        /// factory can be asked whether or not task names can be created by the factory.  If a task factory implements ITaskFactory2,
        /// this Initialize method will be called in place of ITaskFactory.Initialize.</para>
        /// <para>
        /// The taskFactoryLoggingHost will log messages in the context of the target where the task is first used.
        /// </para>
        /// </remarks>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public bool Initialize(string taskName, IDictionary<string, string> factoryIdentityParameters, IDictionary<string, TaskPropertyInfo> parameterGroup, string taskBody, IBuildEngine taskFactoryLoggingHost)
            => InternalError.Throw<bool>("Use internal call to properly initialize the assembly task factory");

        /// <summary>
        /// Get a list of parameters for the task.
        /// </summary>
        public TaskPropertyInfo[] GetTaskParameters()
        {
            return WorkerResolvedType?.Properties ?? [];
        }

        /// <summary>
        /// Create an instance of the task to be used.
        /// The task factory logging host will log messages in the context of the task.
        /// </summary>
        /// <param name="taskFactoryLoggingHost">
        /// The task factory logging host will log messages in the context of the task.
        /// </param>
        /// <returns>
        /// The generated task, or <c>null</c> if the task failed to be created.
        /// </returns>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public ITask CreateTask(IBuildEngine taskFactoryLoggingHost)
            => InternalError.Throw<ITask>("Use internal call to properly create a task instance from the assembly task factory");

        /// <summary>
        /// Create an instance of the task to be used.
        /// </summary>
        /// <param name="taskFactoryLoggingHost">
        /// The task factory logging host will log messages in the context of the task.
        /// </param>
        /// <param name="taskIdentityParameters">
        /// Special parameters that the task factory can use to modify how it executes tasks, such as Runtime and Architecture.
        /// The key is the name of the parameter and the value is the parameter's value.  This is the set of parameters that was
        /// set to the task invocation itself, via e.g. the special MSBuildRuntime and MSBuildArchitecture parameters.
        /// </param>
        /// <remarks>
        /// If a task factory implements ITaskFactory2, MSBuild will call this method instead of ITaskFactory.CreateTask.
        /// </remarks>
        /// <returns>
        /// The generated task, or <c>null</c> if the task failed to be created.
        /// </returns>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public ITask CreateTask(IBuildEngine taskFactoryLoggingHost, IDictionary<string, string> taskIdentityParameters)
            => InternalError.Throw<ITask>("Use internal call to properly create a task instance from the assembly task factory");

        /// <summary>
        /// Cleans up any context or state that may have been built up for a given task.
        /// </summary>
        /// <param name="task">The task to clean up.</param>
        /// <remarks>
        /// For many factories, this method is a no-op.  But some factories may have built up
        /// an AppDomain as part of an individual task instance, and this is their opportunity
        /// to shutdown the AppDomain.
        /// </remarks>
        public void CleanupTask(ITask task)
        {
            ArgumentNullException.ThrowIfNull(task);
#if FEATURE_APPDOMAIN
            if (_tasksAndAppDomains.TryRemove(task, out AppDomain appDomain))
            {

                if (appDomain != null)
                {
                    // Unload the AppDomain asynchronously to avoid a deadlock that can happen because
                    // AppDomain.Unload blocks for the process's one Finalizer thread to finalize all
                    // objects. Some objects are RCWs for STA COM objects and as such would need the
                    // VS main thread to be processing messages in order to finalize. But if the main thread
                    // is blocked in a non-pumping wait waiting for this build request to complete, we would
                    // deadlock. By unloading asynchronously, the AppDomain unload can block till the main
                    // thread is available, even if it isn't available until after this MSBuild Task has
                    // finished executing.
                    Task.Run(() => AppDomain.Unload(appDomain));
                }
            }
#endif

            TaskHostTask taskAsTaskHostTask = task as TaskHostTask;
            if (taskAsTaskHostTask != null)
            {
                taskAsTaskHostTask.Cleanup();
            }
            else
            {
#if FEATURE_APPDOMAIN
                // It's really not necessary to do it for TaskHostTasks
                TaskLoader.RemoveAssemblyResolver();
#endif
            }
        }

        #endregion

        #region Internal Members

        /// <summary>
        /// Initialize the factory from the task registry.
        /// </summary>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        internal TaskRegistration InitializeFactory(
            AssemblyLoadInfo loadInfo,
            string taskName,
            IDictionary<string, TaskPropertyInfo> taskParameters,
            string taskElementContents,
            in TaskHostParameters taskFactoryIdentityParameters,
            bool taskHostExplicitlyRequested,
            LoggingContext targetLoggingContext,
            ElementLocation elementLocation,
            string taskProjectFile,
            bool isMultiThreadedBuild = false,
            bool deferTaskTypeLoad = false,
            TaskAssemblyMetadata assemblyMetadata = null)
        {
            ArgumentNullException.ThrowIfNull(loadInfo);
            VerifyThrowIdentityParametersValid(taskFactoryIdentityParameters, elementLocation, taskName, "Runtime", "Architecture");
            _taskHostExplicitlyRequested = taskHostExplicitlyRequested;

            bool taskHostParamsMatchCurrentProc = true;
            if (!taskFactoryIdentityParameters.IsEmpty)
            {
                taskHostParamsMatchCurrentProc = TaskHostParametersMatchCurrentProcess(taskFactoryIdentityParameters);
                _factoryIdentityParameters = taskFactoryIdentityParameters;
            }

            try
            {
                ArgumentException.ThrowIfNullOrEmpty(taskName);
                _taskName = taskName;
                bool forwardConsoleOutput = false;
                bool canPrepareTask = CanPrepareTask(taskName);

#nullable enable
#if NET
                bool targetsNetTaskHost =
                    taskFactoryIdentityParameters.Runtime is null
                    || taskFactoryIdentityParameters.Runtime.Equals(XMakeAttributes.MSBuildRuntimeValues.net, StringComparison.OrdinalIgnoreCase);
                bool targetsPreparedClr4TaskHost =
                    taskFactoryIdentityParameters.Runtime is not null
                    && taskFactoryIdentityParameters.Runtime.Equals(XMakeAttributes.MSBuildRuntimeValues.clr4, StringComparison.OrdinalIgnoreCase)
                    && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15);
                bool hasTaskAssemblyReference =
                    !loadInfo.IsInlineTask
                    && (loadInfo.AssemblyFile is not null || loadInfo.AssemblyName is not null);

                if (canPrepareTask
                    && !deferTaskTypeLoad
                    && (targetsNetTaskHost || targetsPreparedClr4TaskHost)
                    && hasTaskAssemblyReference
                    && (taskHostExplicitlyRequested || !taskHostParamsMatchCurrentProc))
                {
                    deferTaskTypeLoad = true;
                }

                if (canPrepareTask
                    && !deferTaskTypeLoad
                    && targetsNetTaskHost
                    && isMultiThreadedBuild
                    && hasTaskAssemblyReference)
                {
                    _multiThreadableStatus = loadInfo.AssemblyFile is string multiThreadedAssemblyFile
                        ? TaskRoutingMetadata.ReadMultiThreadableStatus(multiThreadedAssemblyFile, taskName)
                        : new TaskRoutingMetadata.MultiThreadableStatus.Unknown();
                    deferTaskTypeLoad = _multiThreadableStatus is not TaskRoutingMetadata.MultiThreadableStatus.Marked;
                    forwardConsoleOutput = deferTaskTypeLoad && !taskHostExplicitlyRequested;
                }
#endif
#nullable disable

                if (canPrepareTask && deferTaskTypeLoad)
                {
                    Assumed.True(!loadInfo.IsInlineTask && (loadInfo.AssemblyFile is not null || loadInfo.AssemblyName is not null));
                    _registration = new TaskRegistration.Deferred(loadInfo, forwardConsoleOutput, assemblyMetadata);
                    return _registration;
                }

                string assemblyName = loadInfo.AssemblyName ?? Path.GetFileName(loadInfo.AssemblyFile);
                using var assemblyLoadsTracker = AssemblyLoadsTracker.StartTracking(targetLoggingContext, AssemblyLoadingContext.TaskRun, assemblyName);
                LoadedType loadedType = _typeLoader.Load(taskName, loadInfo, targetLoggingContext.LogWarning, taskHostExplicitlyRequested, taskHostParamsMatchCurrentProc);
                ProjectErrorUtilities.VerifyThrowInvalidProject(loadedType is not null, elementLocation, "TaskLoadFailure", taskName, loadInfo.AssemblyLocation, String.Empty);
                _registration = loadedType;

                if (isMultiThreadedBuild && !loadedType.LoadedViaMetadataLoadContext && loadInfo.AssemblyFile is not null)
                {
                    _multiThreadableStatus = TaskRoutingMetadata.ReadMultiThreadableStatusForLoadedType(loadInfo.AssemblyFile, loadedType.Type);
                }
            }
            catch (TargetInvocationException e)
            {
                // Exception thrown by the called code itself
                // Log the stack, so the task vendor can fix their code
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadInfo.AssemblyLocation, Environment.NewLine + e.InnerException.ToString());
            }
            catch (ReflectionTypeLoadException e)
            {
                // ReflectionTypeLoadException.LoaderExceptions may contain nulls
                foreach (Exception exception in e.LoaderExceptions)
                {
                    if (exception != null)
                    {
                        targetLoggingContext.LogError(
                            ElementLocation.Create(taskProjectFile),
                            "TaskLoadFailure",
                            taskName,
                            loadInfo.AssemblyLocation,
                            exception.Message);
                    }
                }

                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadInfo.AssemblyLocation, e.Message);
            }
            catch (ArgumentNullException e)
            {
                // taskName may be null
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadInfo.AssemblyLocation, e.Message);
            }
            catch (Exception e) when (!ExceptionHandling.NotExpectedReflectionException(e))
            {
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadInfo.AssemblyLocation, e.Message);
            }

            return _registration;
        }

        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        internal LoadedType LoadTaskTypeForLegacyTaskHostFallback(
            in TaskHostParameters hostParameters,
            TargetLoggingContext targetLoggingContext,
            ElementLocation taskLocation,
            string taskProjectFile)
        {
            if (_registration is not TaskRegistration.Deferred deferred)
            {
                return WorkerResolvedType;
            }

            AssemblyLoadInfo loadInfo = deferred.Assembly;
            string assemblyName = loadInfo.AssemblyName ?? Path.GetFileName(loadInfo.AssemblyFile);
            using var assemblyLoadsTracker = AssemblyLoadsTracker.StartTracking(
                targetLoggingContext,
                AssemblyLoadingContext.TaskRun,
                assemblyName);

            try
            {
                LoadedType loadedType = _typeLoader.Load(
                    _taskName,
                    loadInfo,
                    targetLoggingContext.LogWarning,
                    _taskHostExplicitlyRequested,
                    TaskHostParametersMatchCurrentProcess(hostParameters));
                ProjectErrorUtilities.VerifyThrowInvalidProject(
                    loadedType is not null,
                    taskLocation,
                    "TaskLoadFailure",
                    _taskName,
                    loadInfo.AssemblyLocation,
                    String.Empty);

                return loadedType;
            }
            catch (TargetInvocationException e)
            {
                ProjectErrorUtilities.ThrowInvalidProject(
                    taskLocation,
                    "TaskLoadFailure",
                    _taskName,
                    loadInfo.AssemblyLocation,
                    Environment.NewLine + e.InnerException.ToString());
            }
            catch (ReflectionTypeLoadException e)
            {
                foreach (Exception exception in e.LoaderExceptions)
                {
                    if (exception is not null)
                    {
                        targetLoggingContext.LogError(
                            ElementLocation.Create(taskProjectFile),
                            "TaskLoadFailure",
                            _taskName,
                            loadInfo.AssemblyLocation,
                            exception.Message);
                    }
                }

                ProjectErrorUtilities.ThrowInvalidProject(
                    taskLocation,
                    "TaskLoadFailure",
                    _taskName,
                    loadInfo.AssemblyLocation,
                    e.Message);
            }
            catch (ArgumentNullException e)
            {
                ProjectErrorUtilities.ThrowInvalidProject(
                    taskLocation,
                    "TaskLoadFailure",
                    _taskName,
                    loadInfo.AssemblyLocation,
                    e.Message);
            }
            catch (Exception e) when (!ExceptionHandling.NotExpectedReflectionException(e))
            {
                ProjectErrorUtilities.ThrowInvalidProject(
                    taskLocation,
                    "TaskLoadFailure",
                    _taskName,
                    loadInfo.AssemblyLocation,
                    e.Message);
            }

            return InternalError.Throw<LoadedType>("Expected task loading failure to throw.");
        }

        /// <summary>
        /// Create an instance of the wrapped ITask for a batch run of the task.
        /// </summary>
        internal ITask CreateTaskInstance(
            ElementLocation taskLocation,
            TaskLoggingContext taskLoggingContext,
            IBuildComponentHost buildComponentHost,
            in TaskHostParameters taskIdentityParameters,
            string projectFile,
            HostServices hostServices,
#if FEATURE_APPDOMAIN
            AppDomainSetup appDomainSetup,
#endif
            bool isOutOfProc,
            int scheduledNodeId,
            Func<string, ProjectPropertyInstance> getProperty,
            TaskEnvironment taskEnvironment)
        {
            // If the type was loaded via MetadataLoadContext, we MUST use TaskFactory since it didn't load any task assemblies in memory.
            LoadedType workerResolvedType = WorkerResolvedType;
            bool useTaskFactory = _registration switch
            {
                LoadedType resolved => resolved.LoadedViaMetadataLoadContext,
                TaskRegistration.Deferred => true,
            };

            TaskHostParameters mergedParameters = TaskHostParameters.Empty;
            bool forwardConsoleOutput = _registration is TaskRegistration.Deferred { ForwardConsoleOutput: true };

            // Avoid normalizing identity parameters for the common local AssemblyTaskFactory case.
            // Deferred registrations get their host defaults from task assembly metadata below.
            if (!_factoryIdentityParameters.IsEmpty || !taskIdentityParameters.IsEmpty)
            {
                VerifyThrowIdentityParametersValid(taskIdentityParameters, taskLocation, _taskName, "MSBuildRuntime", "MSBuildArchitecture");

                mergedParameters = _registration is TaskRegistration.Deferred { AssemblyMetadata: { } assemblyMetadata }
                    ? MergeTaskFactoryParameterSetsWithAssemblyMetadata(_factoryIdentityParameters, taskIdentityParameters, assemblyMetadata)
                    : MergeTaskFactoryParameterSets(_factoryIdentityParameters, taskIdentityParameters);
                bool requiresExternalHost = !TaskHostParametersMatchCurrentProcess(mergedParameters);
                useTaskFactory |= requiresExternalHost;
                forwardConsoleOutput &= !requiresExternalHost;
            }

            // Multi-threaded mode routing: Determine if non-thread-safe tasks need TaskHost isolation.
            if (!useTaskFactory
                && workerResolvedType?.Type is not null
                && buildComponentHost?.BuildParameters?.MultiThreaded == true)
            {
                bool needsTaskHost = _multiThreadableStatus switch
                {
                    TaskRoutingMetadata.MultiThreadableStatus.Marked => false,
                    TaskRoutingMetadata.MultiThreadableStatus.Unmarked => true,
                    _ => TaskRouter.NeedsTaskHostInMultiThreadedMode(workerResolvedType.Type),
                };

                if (needsTaskHost)
                {
                    useTaskFactory = true;
                    forwardConsoleOutput = !_taskHostExplicitlyRequested;
                }
            }

            TaskExecutionPlan executionPlan;
            if (useTaskFactory)
            {
                mergedParameters = UpdateTaskHostParameters(mergedParameters);
                mergedParameters = AddNetHostParamsIfNeeded(mergedParameters, getProperty);

                ExternalTaskPlan externalPlan = _registration switch
                {
                    TaskRegistration.Deferred deferred => PreparedExternalTaskPlan.FromRegistration(
                        mergedParameters,
                        _taskName,
                        deferred.Assembly),
                    LoadedType resolved => LegacyExternalTaskPlan.FromTaskType(
                        mergedParameters,
                        resolved.Type,
                        resolved.Assembly.AssemblyLocation),
                };
                executionPlan = externalPlan;
            }
            else
            {
                Assumed.NotNull(workerResolvedType);
                executionPlan = workerResolvedType;
            }

            taskLoggingContext?.TargetLoggingContext?.ProjectLoggingContext?.ProjectTelemetry?.AddTaskExecution(
                GetType().FullName, isTaskHost: executionPlan is ExternalTaskPlan);

            return executionPlan switch
            {
                ExternalTaskPlan external => CreateExternalTask(external),
                LoadedType local => CreateLocalTask(local),
            };

            ITask CreateExternalTask(ExternalTaskPlan taskPlan)
            {
                Assumed.NotNull(buildComponentHost);

                // Launching with /nodeReuse:true keeps the task host alive after the task finishes,
                // which improves performance for tasks that run multiple times in a build. An
                // explicitly requested task host factory is deliberately excluded: customers use it
                // for short lived tasks precisely so the process exits and releases its locks.
                bool allowNodeReuse = !(_factoryIdentityParameters.TaskHostFactoryExplicitlyRequested ?? false);

                return new TaskHostTask(
                    taskLocation,
                    taskLoggingContext,
                    buildComponentHost,
                    taskPlan,
                    allowNodeReuse: allowNodeReuse,
                    forwardConsoleOutput: forwardConsoleOutput,
                    projectFile,
#if FEATURE_APPDOMAIN
                    appDomainSetup,
#endif
                    hostServices,
                    scheduledNodeId,
                    taskEnvironment: taskEnvironment);
            }

            ITask CreateLocalTask(LoadedType loadedType)
            {
#if FEATURE_APPDOMAIN
                AppDomain taskAppDomain = null;
#endif

#pragma warning disable SA1111, SA1009 // Closing parenthesis should be on line of last parameter
                ITask taskInstance = TaskLoader.CreateTask(
                    loadedType,
                    _taskName,
                    taskLocation.File,
                    taskLocation.Line,
                    taskLocation.Column,
                    new TaskLoader.LogError((taskLoc, taskLine, taskColumn, message, messageArgs) =>
                        taskLoggingContext.LogError(
                            ElementLocation.Create(taskLoc, taskLine, taskColumn),
                            message,
                            messageArgs)),
                    taskEnvironment,
#if FEATURE_APPDOMAIN
                    appDomainSetup,
                    appDomain => AssemblyLoadsTracker.StartTracking(taskLoggingContext, AssemblyLoadingContext.TaskRun, loadedType.Type, appDomain),
#endif
                    isOutOfProc
#if FEATURE_APPDOMAIN
                    , out taskAppDomain
#endif
                    );
#pragma warning restore SA1111, SA1009 // Closing parenthesis should be on line of last parameter

#if FEATURE_APPDOMAIN
                if (taskAppDomain != null && taskInstance != null)
                {
                    _tasksAndAppDomains[taskInstance] = taskAppDomain;
                }
#endif

                // Track non-sealed subclasses of Microsoft-owned MSBuild tasks
                if (taskInstance != null)
                {
                    bool isMicrosoftOwned = IsMicrosoftAuthoredTask(loadedType);
                    taskLoggingContext?.TargetLoggingContext?.ProjectLoggingContext?.ProjectTelemetry?.TrackTaskSubclassing(loadedType.Type, isMicrosoftOwned);
                }

                return taskInstance;
            }
        }

        /// <summary>
        /// Overrides runtime/architecture with values from task host parameters if available.
        /// The explicitly specified parameters always take precedence over assembly metadata.
        /// </summary>
        private TaskHostParameters UpdateTaskHostParameters(TaskHostParameters taskHostParameters)
        {
            TaskAssemblyMetadata assemblyMetadata = _registration is TaskRegistration.Deferred deferred
                ? deferred.AssemblyMetadata
                : null;

            // Explicit parameters take precedence over task type metadata, which takes precedence over current process defaults.
            string runtime = taskHostParameters.Runtime
                ?? WorkerResolvedType?.Runtime
                ?? assemblyMetadata?.Runtime
                ?? XMakeAttributes.GetCurrentMSBuildRuntime();

            string architecture = taskHostParameters.Architecture
                ?? WorkerResolvedType?.Architecture
                ?? assemblyMetadata?.Architecture
                ?? XMakeAttributes.GetCurrentMSBuildArchitecture();

            return new TaskHostParameters(
                runtime: runtime,
                architecture: architecture,
                dotnetHostPath: taskHostParameters.DotnetHostPath,
                msBuildAssemblyPath: taskHostParameters.MSBuildAssemblyPath,
                taskHostFactoryExplicitlyRequested: taskHostParameters.TaskHostFactoryExplicitlyRequested);
        }

        /// <summary>
        /// Is the given task name able to to be created by the task factory. In the case of an assembly task factory
        /// this question is answered by checking the assembly wrapped by the task factory to see if it exists.
        /// </summary>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        internal bool TaskNameCreatableByFactory(string taskName, in TaskHostParameters taskIdentityParameters, string taskProjectFile, TargetLoggingContext targetLoggingContext, ElementLocation elementLocation)
        {
            if (!TaskIdentityParametersMatchFactory(_factoryIdentityParameters, taskIdentityParameters))
            {
                return false;
            }

            if (_registration is not LoadedType loadedType)
            {
                // The worker cannot discover additional names from a deferred assembly.
                return TypeLoader.IsPartialTypeNameMatch(_taskName, taskName);
            }

            try
            {
                ArgumentException.ThrowIfNullOrEmpty(taskName, "TaskName");
                // Parameters match, so now we check to see if the task exists.
                return _typeLoader.ReflectionOnlyLoad(taskName, loadedType.Assembly) != null;
            }
            catch (TargetInvocationException e)
            {
                // Exception thrown by the called code itself
                // Log the stack, so the task vendor can fix their code
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadedType.Assembly.AssemblyLocation, Environment.NewLine + e.InnerException.ToString());
            }
            catch (ReflectionTypeLoadException e)
            {
                // ReflectionTypeLoadException.LoaderExceptions may contain nulls
                foreach (Exception exception in e.LoaderExceptions)
                {
                    if (exception != null)
                    {
                        targetLoggingContext.LogError(
                            ElementLocation.Create(taskProjectFile),
                            "TaskLoadFailure",
                            taskName,
                            loadedType.Assembly.AssemblyLocation,
                            exception.Message);
                    }
                }

                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadedType.Assembly.AssemblyLocation, e.Message);
            }
            catch (ArgumentNullException e)
            {
                // taskName may be null
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadedType.Assembly.AssemblyLocation, e.Message);
            }
#if NETCOREAPP
            catch (FileNotFoundException e)
            {
                // The specified task assembly could not be found, it might be misspelled. It usually discovered during MetadataLoadContext run.
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadedType.Assembly.AssemblyLocation, e.Message);
            }
#endif
            catch (Exception e) when (!ExceptionHandling.NotExpectedReflectionException(e))
            {
                ProjectErrorUtilities.ThrowInvalidProject(elementLocation, "TaskLoadFailure", taskName, loadedType.Assembly.AssemblyLocation, e.Message);
            }

            return false;
        }

        #endregion

        #region Private members

        /// <summary>
        /// Validates the given set of parameters, logging the appropriate errors as necessary.
        /// </summary>
        private static void VerifyThrowIdentityParametersValid(in TaskHostParameters identityParameters, IElementLocation errorLocation, string taskName, string runtimeName, string architectureName)
        {
            // validate the task factory parameters
            if (identityParameters.Runtime != null)
            {
                if (!XMakeAttributes.IsValidMSBuildRuntimeValue(identityParameters.Runtime))
                {
                    ProjectErrorUtilities.ThrowInvalidProject(
                        errorLocation,
                        "TaskLoadFailureInvalidTaskHostFactoryParameter",
                        taskName,
                        identityParameters.Runtime,
                        runtimeName,
                        XMakeAttributes.MSBuildRuntimeValues.clr2,
                        XMakeAttributes.MSBuildRuntimeValues.clr4,
                        XMakeAttributes.MSBuildRuntimeValues.currentRuntime,
                        XMakeAttributes.MSBuildRuntimeValues.any);
                }
            }

            if (identityParameters.Architecture != null)
            {
                if (!XMakeAttributes.IsValidMSBuildArchitectureValue(identityParameters.Architecture))
                {
                    ProjectErrorUtilities.ThrowInvalidProject(
                        errorLocation,
                        "TaskLoadFailureInvalidTaskHostFactoryParameter",
                        taskName,
                        identityParameters.Architecture,
                        architectureName,
                        XMakeAttributes.MSBuildArchitectureValues.x86,
                        XMakeAttributes.MSBuildArchitectureValues.x64,
                        XMakeAttributes.MSBuildArchitectureValues.currentArchitecture,
                        XMakeAttributes.MSBuildArchitectureValues.any);
                }
            }
        }

        /// <summary>
        /// Given the set of parameters that are set to the factory, and the set of parameters coming from the task invocation that we're searching for
        /// a matching record to, determine whether the parameters match this record.
        /// </summary>
        private static bool TaskIdentityParametersMatchFactory(in TaskHostParameters factoryIdentityParameters, in TaskHostParameters taskIdentityParameters)
        {
            if (taskIdentityParameters.IsEmpty || factoryIdentityParameters.IsEmpty)
            {
                // either the task or the using task doesn't care about anything, in which case we match by default.
                return true;
            }

            if (XMakeAttributes.RuntimeValuesMatch(taskIdentityParameters.Runtime, factoryIdentityParameters.Runtime))
            {
                if (XMakeAttributes.ArchitectureValuesMatch(taskIdentityParameters.Architecture, factoryIdentityParameters.Architecture))
                {
                    // both match
                    return true;
                }
            }

            // one or more does not match, so we don't match.
            return false;
        }

        /// <summary>
        /// Given a set of task parameters from the UsingTask and from the task invocation, generate a dictionary that combines the two, or throws if the merge
        /// is impossible (we shouldn't ever get to this point if it is ...)
        /// </summary>
        private static TaskHostParameters MergeTaskFactoryParameterSets(
            in TaskHostParameters factoryIdentityParameters,
            in TaskHostParameters taskIdentityParameters)
        {
            if (factoryIdentityParameters.IsEmpty && taskIdentityParameters.IsEmpty)
            {
                return TaskHostParameters.Empty;
            }

            if (taskIdentityParameters.IsEmpty)
            {
                string normalizedRuntime = XMakeAttributes.GetExplicitMSBuildRuntime(factoryIdentityParameters.Runtime);
                string normalizedArch = XMakeAttributes.GetExplicitMSBuildArchitecture(factoryIdentityParameters.Architecture, normalizedRuntime);

                return normalizedRuntime == factoryIdentityParameters.Runtime && normalizedArch == factoryIdentityParameters.Architecture
                    ? factoryIdentityParameters
                    : new TaskHostParameters(normalizedRuntime, normalizedArch);
            }

            if (factoryIdentityParameters.IsEmpty)
            {
                string normalizedRuntime = XMakeAttributes.GetExplicitMSBuildRuntime(taskIdentityParameters.Runtime);
                string normalizedArch = XMakeAttributes.GetExplicitMSBuildArchitecture(taskIdentityParameters.Architecture, normalizedRuntime);

                return normalizedRuntime == taskIdentityParameters.Runtime && normalizedArch == taskIdentityParameters.Architecture
                    ? taskIdentityParameters
                    : new TaskHostParameters(normalizedRuntime, normalizedArch);
            }

            if (!XMakeAttributes.TryMergeRuntimeValues(taskIdentityParameters.Runtime, factoryIdentityParameters.Runtime, out var mergedRuntime))
            {
                InternalError.Throw($"How did we get two runtime values that were unmergeable? TaskIdentity Runtime: {taskIdentityParameters.Runtime}, FactoryIdentity Runtime: {factoryIdentityParameters.Runtime}.");
            }

            if (!XMakeAttributes.TryMergeArchitectureValues(taskIdentityParameters.Architecture, factoryIdentityParameters.Architecture, out var mergedArchitecture))
            {
                InternalError.Throw($"How did we get two architecture values that were unmergeable? TaskIdentity Architecture: {taskIdentityParameters.Architecture}, FactoryIdentity Architecture: {factoryIdentityParameters.Architecture}.");
            }

            return new TaskHostParameters(
                runtime: mergedRuntime,
                architecture: mergedArchitecture);
        }

        private static TaskHostParameters MergeTaskFactoryParameterSetsWithAssemblyMetadata(
            in TaskHostParameters factoryIdentityParameters,
            in TaskHostParameters taskIdentityParameters,
            TaskAssemblyMetadata assemblyMetadata)
        {
            TaskHostParameters mergedParameters = MergeTaskFactoryParameterSets(factoryIdentityParameters, taskIdentityParameters);
            string runtime = ResolveAssemblyTargetParameter(
                taskIdentityParameters.Runtime,
                factoryIdentityParameters.Runtime,
                assemblyMetadata.Runtime,
                mergedParameters.Runtime,
                XMakeAttributes.MSBuildRuntimeValues.any);
            string architecture = ResolveAssemblyTargetParameter(
                taskIdentityParameters.Architecture,
                factoryIdentityParameters.Architecture,
                assemblyMetadata.Architecture,
                mergedParameters.Architecture,
                XMakeAttributes.MSBuildArchitectureValues.any);
            string normalizedRuntime = XMakeAttributes.GetExplicitMSBuildRuntime(runtime);
            string normalizedArchitecture = XMakeAttributes.GetExplicitMSBuildArchitecture(architecture, normalizedRuntime);

            return new TaskHostParameters(
                runtime: normalizedRuntime,
                architecture: normalizedArchitecture,
                dotnetHostPath: mergedParameters.DotnetHostPath,
                msBuildAssemblyPath: mergedParameters.MSBuildAssemblyPath,
                taskHostFactoryExplicitlyRequested: mergedParameters.TaskHostFactoryExplicitlyRequested);
        }

        private static string ResolveAssemblyTargetParameter(
            string taskValue,
            string factoryValue,
            string metadataValue,
            string mergedValue,
            string anyValue)
        {
            if (!string.IsNullOrEmpty(taskValue) && !taskValue.Equals(anyValue, StringComparison.OrdinalIgnoreCase))
            {
                return taskValue;
            }

            if (!string.IsNullOrEmpty(factoryValue) && !factoryValue.Equals(anyValue, StringComparison.OrdinalIgnoreCase))
            {
                return factoryValue;
            }

            return metadataValue ?? mergedValue;
        }

        // The engine replaces these inbox task types with local intrinsic implementations.
        internal static bool CanPrepareTask(string taskName)
            => !Traits.Instance.DisableTaskHostPreparation
                && !string.Equals(taskName, "Microsoft.Build.Tasks.MSBuild", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(taskName, "Microsoft.Build.Tasks.CallTarget", StringComparison.OrdinalIgnoreCase);

        internal static bool InvocationSelectsPreparedTaskHost(
            in TaskHostParameters factoryIdentityParameters,
            in TaskHostParameters taskIdentityParameters)
            => InvocationSelectsPreparedTaskHost(factoryIdentityParameters, taskIdentityParameters, null);

        internal static bool InvocationSelectsPreparedTaskHost(
            in TaskHostParameters factoryIdentityParameters,
            in TaskHostParameters taskIdentityParameters,
            TaskAssemblyMetadata assemblyMetadata)
        {
            if (!TaskIdentityParametersMatchFactory(factoryIdentityParameters, taskIdentityParameters))
            {
                return false;
            }

            if (assemblyMetadata is null)
            {
                if (taskIdentityParameters.IsEmpty
                    && factoryIdentityParameters.Runtime is null
                    && factoryIdentityParameters.Architecture is null)
                {
                    return false;
                }

                TaskHostParameters mergedParameters = MergeTaskFactoryParameterSets(factoryIdentityParameters, taskIdentityParameters);
                return IsTaskHostPreparationEnabledForRuntime(mergedParameters.Runtime)
                    && !TaskHostParametersMatchCurrentProcess(mergedParameters);
            }

            // Assembly metadata only selects a TaskHost when the task cannot load in this process, as the
            // legacy in-process load fallback did. Portable and .NET Framework assemblies load in a .NET worker.
            if (TaskHostParametersMatchCurrentProcess(MergeTaskFactoryParameterSets(factoryIdentityParameters, taskIdentityParameters))
                && !AssemblyMetadataRequiresTaskHost(assemblyMetadata))
            {
                return false;
            }

            string runtime = ResolveAssemblyTargetParameter(
                taskIdentityParameters.Runtime,
                factoryIdentityParameters.Runtime,
                assemblyMetadata.Runtime,
                mergedValue: null,
                anyValue: XMakeAttributes.MSBuildRuntimeValues.any);
            if (runtime is null
                || !IsTaskHostPreparationEnabledForRuntime(XMakeAttributes.GetExplicitMSBuildRuntime(runtime)))
            {
                return false;
            }

            string architecture = ResolveAssemblyTargetParameter(
                taskIdentityParameters.Architecture,
                factoryIdentityParameters.Architecture,
                assemblyMetadata.Architecture,
                mergedValue: null,
                anyValue: XMakeAttributes.MSBuildArchitectureValues.any);
            TaskHostParameters targetParameters = new(
                runtime: XMakeAttributes.GetExplicitMSBuildRuntime(runtime),
                architecture: XMakeAttributes.GetExplicitMSBuildArchitecture(architecture, runtime));

            return !TaskHostParametersMatchCurrentProcess(targetParameters);
        }

        internal static bool IsTaskHostPreparationEnabledForRuntime(string runtime)
            => XMakeAttributes.MSBuildRuntimeValues.net.Equals(runtime, StringComparison.OrdinalIgnoreCase)
                || (XMakeAttributes.MSBuildRuntimeValues.clr4.Equals(runtime, StringComparison.OrdinalIgnoreCase)
                    && ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15));

        /// <summary>
        /// Returns true when the registration and invocation leave the target unspecified for this process, but the
        /// assembly cannot load here. The legacy loader reported <c>AssemblyLoad_Warning</c> for this fallback.
        /// </summary>
        internal static bool AssemblyMetadataForcesTaskHost(
            in TaskHostParameters factoryIdentityParameters,
            in TaskHostParameters taskIdentityParameters,
            TaskAssemblyMetadata assemblyMetadata)
            => assemblyMetadata is not null
                && TaskHostParametersMatchCurrentProcess(MergeTaskFactoryParameterSets(factoryIdentityParameters, taskIdentityParameters))
                && AssemblyMetadataRequiresTaskHost(assemblyMetadata);

        internal static bool AssemblyMetadataRequiresTaskHost(TaskAssemblyMetadata assemblyMetadata)
        {
            ArgumentNullException.ThrowIfNull(assemblyMetadata);

            string currentRuntime = XMakeAttributes.GetExplicitMSBuildRuntime(XMakeAttributes.MSBuildRuntimeValues.currentRuntime);
            if (XMakeAttributes.MSBuildRuntimeValues.net.Equals(assemblyMetadata.Runtime, StringComparison.OrdinalIgnoreCase)
                && !XMakeAttributes.MSBuildRuntimeValues.net.Equals(currentRuntime, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return !XMakeAttributes.GetCurrentMSBuildArchitecture().Equals(
                XMakeAttributes.GetExplicitMSBuildArchitecture(assemblyMetadata.Architecture),
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Adds the properties necessary for .NET task host instantiation if the runtime is .NET.
        /// Returns a new TaskHostParameters with .NET host parameters added, or the original if not needed.
        /// </summary>
        private static TaskHostParameters AddNetHostParamsIfNeeded(
            in TaskHostParameters currentParams,
            Func<string, ProjectPropertyInstance> getProperty)
        {
            // Only add .NET host parameters if runtime is .NET
            if (currentParams.Runtime == null ||
                !currentParams.Runtime.Equals(XMakeAttributes.MSBuildRuntimeValues.net, StringComparison.OrdinalIgnoreCase))
            {
                return currentParams;
            }

            string dotnetHostPath = getProperty(Constants.DotnetHostPathEnvVarName)?.EvaluatedValue;
            string netCoreSdkRoot = getProperty(Constants.NetCoreSdkRoot)?.EvaluatedValue?.TrimEnd('/', '\\');

            // The NetCoreSdkRoot property got added with .NET 11, so for earlier SDKs we fall back to the RID graph path
            if (string.IsNullOrEmpty(netCoreSdkRoot))
            {
                string ridGraphPath = getProperty(Constants.RuntimeIdentifierGraphPath)?.EvaluatedValue;
                if (!string.IsNullOrEmpty(ridGraphPath))
                {
                    netCoreSdkRoot = Path.GetDirectoryName(ridGraphPath);
                }
            }

            // Both DOTNET_HOST_PATH and NetCoreSdkRoot are required to launch .NET task host.
            // If both are not present, return the original parameters.
            if (string.IsNullOrEmpty(dotnetHostPath) || string.IsNullOrEmpty(netCoreSdkRoot))
            {
                return currentParams;
            }

            return new TaskHostParameters(
                runtime: currentParams.Runtime,
                architecture: currentParams.Architecture,
                dotnetHostPath: dotnetHostPath,
                msBuildAssemblyPath: netCoreSdkRoot);
        }

        /// <summary>
        /// Returns true if the provided set of task host parameters matches the current process,
        /// and false otherwise.
        /// </summary>
        private static bool TaskHostParametersMatchCurrentProcess(in TaskHostParameters mergedParameters)
        {
            if (mergedParameters.IsEmpty)
            {
                // We don't care, so they match by default.
                return true;
            }

            if (mergedParameters.Runtime != null)
            {
                string currentRuntime = XMakeAttributes.GetExplicitMSBuildRuntime(XMakeAttributes.MSBuildRuntimeValues.currentRuntime);

                if (!currentRuntime.Equals(XMakeAttributes.GetExplicitMSBuildRuntime(mergedParameters.Runtime), StringComparison.OrdinalIgnoreCase))
                {
                    // runtime doesn't match
                    return false;
                }
            }

            if (mergedParameters.Architecture != null)
            {
                string currentArchitecture = XMakeAttributes.GetCurrentMSBuildArchitecture();

                if (!currentArchitecture.Equals(XMakeAttributes.GetExplicitMSBuildArchitecture(mergedParameters.Architecture), StringComparison.OrdinalIgnoreCase))
                {
                    // architecture doesn't match
                    return false;
                }
            }

            // if it doesn't not match, then it matches
            return true;
        }

        /// <summary>
        /// Determines whether the current task is Microsoft-authored based on the assembly location and name.
        /// </summary>
        private static bool IsMicrosoftAuthoredTask(LoadedType loadedType)
        {
            // Check if the assembly is a Microsoft assembly by name
            string assemblyName = loadedType.Assembly.AssemblyName;
            if (!string.IsNullOrEmpty(assemblyName) && FileClassifier.IsMicrosoftAssembly(assemblyName))
            {
                return true;
            }

            // Check if the assembly is from a Microsoft-controlled location
            string assemblyFile = loadedType.Assembly.AssemblyFile;
            if (!string.IsNullOrEmpty(assemblyFile))
            {
                // Check if it's built-in MSBuild logic (e.g., from MSBuild installation)
                if (FileClassifier.Shared.IsBuiltInLogic(assemblyFile))
                {
                    return true;
                }

                // Check if it's a Microsoft package from NuGet cache
                if (FileClassifier.Shared.IsMicrosoftPackageInNugetCache(assemblyFile))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Initializes this factory for instantiating tasks with a particular inline task block and a set of UsingTask parameters.
        /// </summary>
        /// <param name="taskName">Name of the task.</param>
        /// <param name="factoryIdentityParameters">Special parameters that the task factory can use to modify how it executes tasks,
        /// such as Runtime and Architecture.  The key is the name of the parameter and the value is the parameter's value. This
        /// is the set of parameters that was set on the UsingTask using e.g. the UsingTask Runtime and Architecture parameters.</param>
        /// <param name="parameterGroup">The parameter group.</param>
        /// <param name="taskBody">The task body.</param>
        /// <param name="taskFactoryLoggingHost">The task factory logging host.</param>
        /// <returns>A value indicating whether initialization was successful.</returns>
        /// <remarks>
        /// <para>MSBuild engine will call this to initialize the factory. This should initialize the factory enough so that the
        /// factory can be asked whether or not task names can be created by the factory.  If a task factory implements ITaskFactory2,
        /// this Initialize method will be called in place of ITaskFactory.Initialize.</para>
        /// <para>
        /// The taskFactoryLoggingHost will log messages in the context of the target where the task is first used.
        /// </para>
        /// </remarks>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public bool Initialize(string taskName, TaskHostParameters factoryIdentityParameters, IDictionary<string, TaskPropertyInfo> parameterGroup, string taskBody, IBuildEngine taskFactoryLoggingHost)
            => InternalError.Throw<bool>("Use internal call to properly initialize the assembly task factory");

        /// <summary>
        /// Create an instance of the task to be used.
        /// </summary>
        /// <param name="taskFactoryLoggingHost">
        /// The task factory logging host will log messages in the context of the task.
        /// </param>
        /// <param name="taskIdentityParameters">
        /// Special parameters that the task factory can use to modify how it executes tasks, such as Runtime and Architecture.
        /// The key is the name of the parameter and the value is the parameter's value.  This is the set of parameters that was
        /// set to the task invocation itself, via e.g. the special MSBuildRuntime and MSBuildArchitecture parameters.
        /// </param>
        /// <remarks>
        /// If a task factory implements ITaskFactory2, MSBuild will call this method instead of ITaskFactory.CreateTask.
        /// </remarks>
        /// <returns>
        /// The generated task, or <c>null</c> if the task failed to be created.
        /// </returns>
        [RequiresUnreferencedCode("Loads the task type by reflecting over an assembly discovered at runtime, which is incompatible with trimming.")]
        public ITask CreateTask(IBuildEngine taskFactoryLoggingHost, TaskHostParameters taskIdentityParameters)
            => InternalError.Throw<ITask>("Use internal call to properly create a task instance from the assembly task factory");

        #endregion
    }
}
