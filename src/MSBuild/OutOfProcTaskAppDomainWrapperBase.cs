// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
#if FEATURE_APPDOMAIN
using System.Threading;
#endif
using System.Reflection;

using Microsoft.Build.BackEnd;
using Microsoft.Build.Eventing;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Framework.Utilities;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.CommandLine
{
#nullable enable
    internal union TaskHostExecutionSource(HostPreparedTask, TaskHostExecutionSource.LegacyAssembly)
    {
        internal sealed record LegacyAssembly(string TaskName, string AssemblyPath);
    }
#nullable disable

    /// <summary>
    /// Class for executing a task in an AppDomain
    /// </summary>
    [Serializable]
    internal class OutOfProcTaskAppDomainWrapperBase
#if FEATURE_APPDOMAIN
        : MarshalByRefObject
#endif
    {
        /// <summary>
        /// This is the actual user task whose instance we will create and invoke Execute
        /// </summary>
        private ITask wrappedTask;


#if FEATURE_APPDOMAIN
        /// <summary>
        /// This is an appDomain instance if any is created for running this task
        /// </summary>
        /// <comments>
        /// TaskAppDomain's non-serializability should never be an issue since even if we start running the wrapper
        /// in a separate appdomain, we will not be trying to load the task on one side of the serialization
        /// boundary and run it on the other.
        /// </comments>
        [NonSerialized]
        private AppDomain _taskAppDomain;
#endif

        /// <summary>
        /// Need to keep the build engine around in order to log from the task loader.
        /// </summary>
        private IBuildEngine buildEngine;

        /// <summary>
        /// Need to keep track of the task name also so that we can log valid information
        /// from the task loader.
        /// </summary>
        private string taskName;

        private HostServices _hostServices;

        /// <summary>
        /// This is the actual user task whose instance we will create and invoke Execute
        /// </summary>
        public ITask WrappedTask
        {
            get { return wrappedTask; }
        }

        /// <summary>
        /// We have a cancel already requested
        /// This can happen before we load the module and invoke execute.
        /// </summary>
        internal bool CancelPending
        {
            get;
            set;
        }

        /// <summary>
        /// This is responsible for invoking Execute on the Task
        /// Any method calling ExecuteTask must remember to call CleanupTask
        /// </summary>
        /// <remarks>
        /// We also allow the Task to have a reference to the BuildEngine by design
        /// at ITask.BuildEngine
        /// </remarks>
        /// <param name="oopTaskHostNode">The OutOfProcTaskHostNode as the BuildEngine</param>
        /// <param name="taskName">The name of the task to be executed</param>
        /// <param name="taskLocation">The path of the task binary</param>
        /// <param name="taskFile">The path to the project file in which the task invocation is located.</param>
        /// <param name="taskLine">The line in the project file where the task invocation is located.</param>
        /// <param name="taskColumn">The column in the project file where the task invocation is located.</param>
        /// <param name="targetName">The target name that invokes this task.</param>
        /// <param name="projectFile">The project file associated with the task's host object.</param>
        /// <param name="appDomainSetup">The AppDomainSetup that we want to use to launch our AppDomainIsolated tasks</param>
        /// <param name="hostServicesData">The remote host object registrations, or <see langword="null"/> if none are supplied.</param>
        /// <param name="taskParams">Parameters that will be passed to the task when created</param>
        /// <param name="executionSource">The prepared task or legacy assembly to load.</param>
        /// <returns>Task completion result showing success, failure or if there was a crash</returns>
        internal OutOfProcTaskHostTaskResult ExecuteTask(
            IBuildEngine oopTaskHostNode,
            string taskName,
            string taskLocation,
            string taskFile,
            int taskLine,
            int taskColumn,
            string targetName,
            string projectFile,
#if FEATURE_APPDOMAIN
            AppDomainSetup appDomainSetup,
#endif
            HostServicesData hostServicesData,
            IDictionary<string, TaskParameter> taskParams,
            TaskHostExecutionSource executionSource)
        {
            buildEngine = oopTaskHostNode;
            this.taskName = taskName;

#if FEATURE_APPDOMAIN
            _taskAppDomain = null;
#endif
            _hostServices = hostServicesData?.CreateHostServices<HostServices>();
            wrappedTask = null;

            LoadedType taskType;
            try
            {
                taskType = executionSource switch
                {
                    HostPreparedTask prepared => prepared.TaskType,
                    TaskHostExecutionSource.LegacyAssembly legacy => TypeLoader.Create<ITask>().Load(
                        legacy.TaskName,
                        AssemblyLoadInfo.Create(null, legacy.AssemblyPath),
                        logWarning: static (format, args) => { },
                        useTaskHost: false,
                        taskHostParamsMatchCurrentProc: true),
                };
            }
            catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
            {
                // If it's a TargetInvocationException, we only care about the contents of the inner exception,
                // so just save that instead.
                Exception exceptionToReturn = e is TargetInvocationException ? e.InnerException : e;

                return new OutOfProcTaskHostTaskResult(
                    TaskCompleteType.CrashedDuringInitialization,
                    exceptionToReturn,
                    "TaskInstantiationFailureError",
                    [taskName, taskLocation, string.Empty]);
            }

            // TypeLoader.Load returns null (rather than throwing) when the requested type cannot be
            // found in the assembly. Guard against that here so we surface an actionable diagnostic
            // instead of crashing later with an opaque NullReferenceException.
            if (taskType == null)
            {
                return new OutOfProcTaskHostTaskResult(
                    TaskCompleteType.CrashedDuringInitialization,
                    new TypeLoadException(),
                    "TaskInstantiationFailureError",
                    [taskName, taskLocation, string.Empty]);
            }

            OutOfProcTaskHostTaskResult taskResult;
            if (taskType.HasSTAThreadAttribute)
            {
#if FEATURE_APARTMENT_STATE
                taskResult = InstantiateAndExecuteTaskInSTAThread(
                    oopTaskHostNode,
                    taskType,
                    taskName,
                    taskLocation,
                    taskFile,
                    taskLine,
                    taskColumn,
                    targetName,
                    projectFile,
#if FEATURE_APPDOMAIN
                    appDomainSetup,
#endif
                    taskParams);
#else
                return new OutOfProcTaskHostTaskResult(
                    TaskCompleteType.CrashedDuringInitialization,
                    null,
                    "TaskInstantiationFailureNotSupported",
                    [taskName, taskLocation, typeof(RunInSTAAttribute).FullName]);
#endif
            }
            else
            {
                taskResult = InstantiateAndExecuteTask(
                    oopTaskHostNode,
                    taskType,
                    taskName,
                    taskLocation,
                    taskFile,
                    taskLine,
                    taskColumn,
                    targetName,
                    projectFile,
#if FEATURE_APPDOMAIN
                    appDomainSetup,
#endif
                    taskParams);
            }

            return taskResult;
        }

        /// <summary>
        /// This is responsible for cleaning up the task after the OutOfProcTaskHostNode has gathered everything it needs from this execution
        /// For example: We will need to hold on new AppDomains created until we finish getting all outputs from the task
        /// Add any other cleanup tasks here. Any method calling ExecuteTask must remember to call CleanupTask.
        /// </summary>
        internal void CleanupTask()
        {
#if FEATURE_APPDOMAIN
            if (_taskAppDomain != null)
            {
                AppDomain.Unload(_taskAppDomain);
            }

            TaskLoader.RemoveAssemblyResolver();
#endif
            wrappedTask = null;
        }

#if FEATURE_APARTMENT_STATE
        /// <summary>
        /// Execute a task on the STA thread.
        /// </summary>
        /// <comment>
        /// STA thread launching code lifted from XMakeBuildEngine\BackEnd\Components\RequestBuilder\TaskBuilder.cs, ExecuteTaskInSTAThread method.
        /// Any bug fixes made to this code, please ensure that you also fix that code.
        /// </comment>
        private OutOfProcTaskHostTaskResult InstantiateAndExecuteTaskInSTAThread(
                IBuildEngine oopTaskHostNode,
                LoadedType taskType,
                string taskName,
                string taskLocation,
                string taskFile,
                int taskLine,
                int taskColumn,
                string targetName,
                string projectFile,
#if FEATURE_APPDOMAIN
                AppDomainSetup appDomainSetup,
#endif
                IDictionary<string, TaskParameter> taskParams)
        {
            ManualResetEvent taskRunnerFinished = new ManualResetEvent(false);
            OutOfProcTaskHostTaskResult taskResult = null;
            Exception exceptionFromExecution = null;

            try
            {
                ThreadStart taskRunnerDelegate = delegate ()
                {
                    try
                    {
                        taskResult = InstantiateAndExecuteTask(
                                                oopTaskHostNode,
                                                taskType,
                                                taskName,
                                                taskLocation,
                                                taskFile,
                                                taskLine,
                                                taskColumn,
                                                targetName,
                                                projectFile,
#if FEATURE_APPDOMAIN
                                                appDomainSetup,
#endif
                                                taskParams);
                    }
                    catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
                    {
                        exceptionFromExecution = e;
                    }
                    finally
                    {
                        taskRunnerFinished.Set();
                    }
                };

                Thread staThread = new Thread(taskRunnerDelegate);
                staThread.SetApartmentState(ApartmentState.STA);
                staThread.Name = "MSBuild STA task runner thread";
                staThread.CurrentCulture = Thread.CurrentThread.CurrentCulture;
                staThread.CurrentUICulture = Thread.CurrentThread.CurrentUICulture;
                staThread.Start();

                // TODO: Why not just Join on the thread???
                taskRunnerFinished.WaitOne();
            }
            finally
            {
                taskRunnerFinished.Dispose();
                taskRunnerFinished = null;
            }

            if (exceptionFromExecution != null)
            {
                // Unfortunately this will reset the callstack
                throw exceptionFromExecution;
            }

            return taskResult;
        }
#endif

        /// <summary>
        /// Do the work of actually instantiating and running the task.
        /// </summary>
        private OutOfProcTaskHostTaskResult InstantiateAndExecuteTask(
                IBuildEngine oopTaskHostNode,
                LoadedType taskType,
                string taskName,
                string taskLocation,
                string taskFile,
                int taskLine,
                int taskColumn,
                string targetName,
                string projectFile,
#if FEATURE_APPDOMAIN
                AppDomainSetup appDomainSetup,
#endif
                IDictionary<string, TaskParameter> taskParams)
        {
#if FEATURE_APPDOMAIN
            _taskAppDomain = null;
#endif
            wrappedTask = null;

            try
            {
#pragma warning disable SA1111, SA1009 // Closing parenthesis should be on line of last parameter
                wrappedTask = TaskLoader.CreateTask(
                    taskType,
                    taskName,
                    taskFile,
                    taskLine,
                    taskColumn,
                    new TaskLoader.LogError(LogErrorDelegate),
                    // The out-of-proc task host runs tasks in multi-process mode, where each process provides
                    // its own isolated environment. Supply the fallback environment so a task that only declares
                    // a TaskEnvironment constructor can still be instantiated here.
                    TaskEnvironment.Fallback,
#if FEATURE_APPDOMAIN
                    appDomainSetup,
                    // custom app domain assembly loading won't be available for task host
                    null,
#endif
                    true /* always out of proc */
#if FEATURE_APPDOMAIN
                    , out _taskAppDomain
#endif
                    );
#pragma warning restore SA1111, SA1009 // Closing parenthesis should be on line of last parameter

                if (projectFile != null && _hostServices != null)
                {
                    wrappedTask.HostObject = _hostServices.GetHostObject(projectFile, targetName, taskName);
                }

                wrappedTask.BuildEngine = oopTaskHostNode;

                if (wrappedTask is IMultiThreadableTask multiThreadableTask)
                {
#if FEATURE_APPDOMAIN
                    if (_taskAppDomain is not null)
                    {
                        // TaskEnvironment is not serializable; assign the fallback inside the task's AppDomain.
                        _taskAppDomain.DoCallBack(new TaskEnvironmentInitializer(multiThreadableTask).Initialize);
                    }
                    else
#endif
                    {
                        multiThreadableTask.TaskEnvironment = TaskEnvironment.Fallback;
                    }
                }
            }
            catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
            {
                Exception exceptionToReturn = e;

                // If it's a TargetInvocationException, we only care about the contents of the inner exception,
                // so just save that instead.
                if (e is TargetInvocationException)
                {
                    exceptionToReturn = e.InnerException;
                }

                return new OutOfProcTaskHostTaskResult(
                    TaskCompleteType.CrashedDuringInitialization,
                    exceptionToReturn,
                    "TaskInstantiationFailureError",
                    [taskName, taskLocation, String.Empty]);
            }

            foreach (KeyValuePair<string, TaskParameter> param in taskParams)
            {
                PropertyInfo paramInfo = null;
                try
                {
                    paramInfo = wrappedTask.GetType().GetProperty(param.Key, BindingFlags.Instance | BindingFlags.Public);
                    object parameterValue = param.Value?.WrappedParameter;
#if NET
                    parameterValue = ConvertTaskParameterValue(parameterValue, paramInfo.PropertyType);
#endif
                    paramInfo.SetValue(wrappedTask, parameterValue, null);
                }
#if NET
                catch (TaskParameterConversionException e)
                {
                    return new OutOfProcTaskHostTaskResult(
                        TaskCompleteType.CrashedDuringInitialization,
                        e.InnerException,
                        "InvalidTaskParameterValueError",
                        [e.Value, param.Key, paramInfo.PropertyType.FullName, taskName]);
                }
#endif
                catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
                {
                    return new OutOfProcTaskHostTaskResult(
                                TaskCompleteType.CrashedDuringInitialization,
                                // If it's a TargetInvocationException, we only care about the contents of the inner exception, so save that instead.
                                e is TargetInvocationException ? e.InnerException : e,
                                "InvalidTaskAttributeError",
                                [param.Key, param.Value.ToString(), taskName]);
                }
            }

            bool success = false;
            try
            {
                if (CancelPending)
                {
                    return new OutOfProcTaskHostTaskResult(TaskCompleteType.Failure);
                }

                // If it didn't crash and return before now, we're clear to go ahead and execute here.
                MSBuildEventSource.Log.TaskExecuteInHostStart(taskName);
                success = wrappedTask.Execute();
            }
            catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
            {
                return new OutOfProcTaskHostTaskResult(TaskCompleteType.CrashedDuringExecution, e);
            }
            finally
            {
                MSBuildEventSource.Log.TaskExecuteInHostStop(taskName, success);
            }

            PropertyInfo[] finalPropertyValues = wrappedTask.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public);

            IDictionary<string, Object> finalParameterValues = new Dictionary<string, Object>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyInfo value in finalPropertyValues)
            {
                // only record outputs
                if (value.GetCustomAttributes(typeof(OutputAttribute), true).Length > 0)
                {
                    try
                    {
                        object outputValue = value.GetValue(wrappedTask, null);

                        // Filter null elements from string[] outputs to avoid crash.
                        // See https://github.com/dotnet/msbuild/issues/13174
                        if (outputValue is string[] stringArray)
                        {
                            outputValue = FilterNullsFromStringArray(stringArray, value.Name);
                        }

#if NET
                        finalParameterValues[value.Name] = outputValue is null
                            ? TaskParameter.CreateForTaskOutput(outputValue, value.PropertyType)
                            : outputValue;
#else
                        finalParameterValues[value.Name] = outputValue;
#endif
                    }
                    catch (Exception e) when (!ExceptionHandling.IsCriticalException(e))
                    {
                        // If it's not a critical exception, we assume there's some sort of problem in the parameter getter --
                        // so save the exception, and we'll re-throw once we're back on the main node side of the
                        // communications pipe.
                        finalParameterValues[value.Name] = e;
                    }
                }
            }

            return new OutOfProcTaskHostTaskResult(success ? TaskCompleteType.Success : TaskCompleteType.Failure, finalParameterValues);
        }

#if FEATURE_APPDOMAIN
        [Serializable]
        private sealed class TaskEnvironmentInitializer(IMultiThreadableTask task)
        {
            public void Initialize() => task.TaskEnvironment = TaskEnvironment.Fallback;
        }
#endif

#if NET
        internal static object ConvertTaskParameterValue(object value, Type targetType)
        {
            if (value is null || targetType.IsInstanceOfType(value))
            {
                return value;
            }

            if (targetType.IsArray && value is Array sourceArray)
            {
                Type elementType = targetType.GetElementType();
                Array convertedArray = Array.CreateInstance(elementType, sourceArray.Length);
                for (int i = 0; i < sourceArray.Length; i++)
                {
                    convertedArray.SetValue(ConvertTaskParameterValue(sourceArray.GetValue(i), elementType), i);
                }

                return convertedArray;
            }

            if (TaskItemTypeDetector.TryGetTaskItemValueType(targetType, out Type taskItemValueType)
                && value is ITaskItem taskItem)
            {
                Type taskItemType = typeof(TaskItem<>).MakeGenericType(taskItemValueType);
                try
                {
                    return Activator.CreateInstance(taskItemType, taskItem);
                }
                catch (TargetInvocationException e) when (e.InnerException is ArgumentException)
                {
                    throw new TaskParameterConversionException(taskItem.ItemSpec, e.InnerException);
                }
            }

            if (value is not string stringValue)
            {
                return value;
            }

            try
            {
                return ValueTypeParser.Parse(stringValue, targetType);
            }
            catch (ArgumentException e)
            {
                throw new TaskParameterConversionException(stringValue, e);
            }
        }

        private sealed class TaskParameterConversionException(string value, Exception innerException)
            : Exception(null, innerException)
        {
            internal string Value { get; } = value;
        }
#endif

        /// <summary>
        /// Logs errors from TaskLoader
        /// </summary>
        private void LogErrorDelegate(string taskLocation, int taskLine, int taskColumn, string message, params object[] messageArgs)
            => buildEngine.LogErrorEvent(new BuildErrorEventArgs(
                subcategory: null,
                code: null,
                file: taskLocation,
                lineNumber: taskLine,
                columnNumber: taskColumn,
                endLineNumber: 0,
                endColumnNumber: 0,
                message: MessageFormatter.Format(AssemblyResources.GetString(message), messageArgs),
                helpKeyword: null,
                senderName: taskName));

        /// <summary>
        /// Filters null elements from a string[] task output.
        /// See https://github.com/dotnet/msbuild/issues/13174
        /// </summary>
        private string[] FilterNullsFromStringArray(string[] stringArray, string parameterName)
        {
            // Count nulls
            int nullCount = 0;
            foreach (string s in stringArray)
            {
                if (s == null)
                {
                    nullCount++;
                }
            }

            if (nullCount == 0)
            {
                return stringArray;
            }

            // Filter nulls and log
            string[] filtered = new string[stringArray.Length - nullCount];
            int j = 0;
            foreach (string s in stringArray)
            {
                if (s != null)
                {
                    filtered[j++] = s;
                }
            }

            buildEngine.LogMessageEvent(new BuildMessageEventArgs(
                message: ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("TaskHostAcquired_NullsFiltered", parameterName, nullCount),
                helpKeyword: null,
                senderName: taskName,
                importance: MessageImportance.Normal));

            return filtered;
        }
    }
}
