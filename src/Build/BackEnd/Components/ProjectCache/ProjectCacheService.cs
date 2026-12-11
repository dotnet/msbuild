// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Construction;
using Microsoft.Build.Eventing;
using Microsoft.Build.Execution;
#if FEATURE_REPORTFILEACCESSES
using Microsoft.Build.FileAccesses;
#endif
using Microsoft.Build.FileSystem;
using Microsoft.Build.Framework;
using Microsoft.Build.Graph;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using ExceptionHandling = Microsoft.Build.Framework.ExceptionHandling;

#pragma warning disable CS0618 // Type or member is obsolete, this class is adapting to both Experimental and new plugin APIs
namespace Microsoft.Build.ProjectCache
{
    internal record CacheRequest(BuildSubmission Submission, BuildRequestConfiguration Configuration);

    internal sealed class ProjectCacheService : IAsyncDisposable
    {
        private static readonly ParallelOptions s_parallelOptions = new() { MaxDegreeOfParallelism = Environment.ProcessorCount };

        private static readonly HashSet<string> s_projectSpecificPropertyNames = new(StringComparer.OrdinalIgnoreCase) { "TargetFramework", "Configuration", "Platform", "TargetPlatform", "OutputType" };

        private readonly BuildManager _buildManager;
        private readonly IBuildComponentHost _componentHost;
        private readonly ILoggingService _loggingService;
#if FEATURE_REPORTFILEACCESSES
        private readonly IFileAccessManager _fileAccessManager;
#endif
        private readonly IConfigCache _configCache;

        private readonly ProjectCacheDescriptor? _globalProjectCacheDescriptor;

        private readonly ConcurrentDictionary<ProjectCacheDescriptor, Lazy<Task<ProjectCachePlugin>>> _projectCachePlugins = new(ProjectCacheDescriptorEqualityComparer.Instance);

        // Helps to avoid excessive allocation since BuildRequestConfiguration doesn't expose global properties in a way the plugins can consume (PropertyDictionary<ProjectPropertyInstance> vs IReadOnlyDictionary<string, string>).
        private readonly ConcurrentDictionary<BuildRequestConfiguration, IReadOnlyDictionary<string, string>> _globalPropertiesPerConfiguration = new();

        private bool _isVsScenario;

        private volatile bool _isDisposed;

        private record struct ProjectCachePlugin(
            string Name,
            IProjectCachePluginBase? PluginInstance,
#if FEATURE_REPORTFILEACCESSES
            FileAccessManager.HandlerRegistration? HandlerRegistration,
#endif
            ExceptionDispatchInfo? InitializationException = null);

        /// <summary>
        /// An instanatiable version of MSBuildFileSystemBase not overriding any methods,
        /// i.e. falling back to FileSystem.Default.
        /// </summary>
        private sealed class DefaultMSBuildFileSystem : MSBuildFileSystemBase
        {
            private DefaultMSBuildFileSystem()
            {
            }

            public static DefaultMSBuildFileSystem Instance { get; } = new();
        }

        public ProjectCacheService(
            BuildManager buildManager,
            ILoggingService loggingService,
#if FEATURE_REPORTFILEACCESSES
            IFileAccessManager fileAccessManager,
#endif
            IConfigCache configCache,
            ProjectCacheDescriptor? globalProjectCacheDescriptor)
        {
            _buildManager = buildManager;
            _componentHost = buildManager;
            _loggingService = loggingService;
#if FEATURE_REPORTFILEACCESSES
            _fileAccessManager = fileAccessManager;
#endif
            _configCache = configCache;
            _globalProjectCacheDescriptor = globalProjectCacheDescriptor;
        }

        /// <summary>
        /// Optimization which frontloads plugin initialization since we have an entire graph.
        /// </summary>
        [RequiresUnreferencedCode("Loads project cache plugin assemblies from disk and reflects over their types, which is incompatible with trimming.")]
        public void InitializePluginsForGraph(
            ProjectGraph projectGraph,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
        {
            EnsureNotDisposed();

            // Register the plugins before returning, so that the graph is what initializes them.
            // Otherwise the cache query of one of the graph's nodes can register a plugin first. That query has no graph:
            // the plugin would be initialized with entry points and targets derived from that single build request.
            HashSet<Lazy<Task<ProjectCachePlugin>>> plugins = [];
            foreach (ProjectGraphNode node in projectGraph.ProjectNodes)
            {
                foreach (ProjectCacheDescriptor projectCacheDescriptor in GetProjectCacheDescriptors(node.ProjectInstance))
                {
                    plugins.Add(GetOrAddProjectCachePlugin(projectCacheDescriptor, projectGraph, buildRequestConfiguration: null, requestedTargets, cancellationToken));
                }
            }

            if (plugins.Count == 0)
            {
                return;
            }

            // Performing this in a Task.Run to break away from the main thread and prevent hangs
            Task.Run(
                () =>
                {
                    Parallel.ForEach(
                        plugins,
                        s_parallelOptions,
                        plugin =>
                        {
                            // Once the build is cancelled, a plugin no one has started yet stays unstarted.
                            if (cancellationToken.IsCancellationRequested)
                            {
                                return;
                            }

                            // Intentionally fire-and-forget to asynchronously initialize the plugin. Any exceptions will bubble up later when querying.
                            _ = plugin.Value;
                        });
                },
                cancellationToken);
        }

        [RequiresUnreferencedCode("Loads project cache plugin assemblies from disk and reflects over their types, which is incompatible with trimming.")]
        public void InitializePluginsForVsScenario(
            IEnumerable<ProjectCacheDescriptor> projectCacheDescriptors,
            BuildRequestConfiguration buildRequestConfiguration,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
        {
            EnsureNotDisposed();

            _isVsScenario = true;

            // Bail out for design-time builds
            if (IsDesignTimeBuild(buildRequestConfiguration))
            {
                return;
            }

            // Performing this in a Task.Run to break away from the main thread and prevent hangs
            Task.Run(
                () =>
                {
                    Parallel.ForEach(
                        projectCacheDescriptors,
                        s_parallelOptions,
                        projectCacheDescriptor =>
                        {
                            // Intentionally fire-and-forget to asynchronously initialize the plugin. Any exceptions will bubble up later when querying.
                            _ = GetProjectCachePluginAsync(projectCacheDescriptor, projectGraph: null, buildRequestConfiguration, requestedTargets, cancellationToken);
                        });
                },
                cancellationToken);
        }

        [RequiresUnreferencedCode("Loads a project cache plugin assembly from disk and reflects over its types, which is incompatible with trimming.")]
        private Task<ProjectCachePlugin> GetProjectCachePluginAsync(
            ProjectCacheDescriptor projectCacheDescriptor,
            ProjectGraph? projectGraph,
            BuildRequestConfiguration? buildRequestConfiguration,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
            => GetOrAddProjectCachePlugin(projectCacheDescriptor, projectGraph, buildRequestConfiguration, requestedTargets, cancellationToken).Value;

        /// <summary>
        /// Registers the plugin without initializing it. Whoever registers a plugin first decides what it is initialized with.
        /// </summary>
        [RequiresUnreferencedCode("Loads a project cache plugin assembly from disk and reflects over its types, which is incompatible with trimming.")]
        private Lazy<Task<ProjectCachePlugin>> GetOrAddProjectCachePlugin(
            ProjectCacheDescriptor projectCacheDescriptor,
            ProjectGraph? projectGraph,
            BuildRequestConfiguration? buildRequestConfiguration,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
            => _projectCachePlugins.GetOrAdd(
                projectCacheDescriptor,
                // The use of Lazy is because ConcurrentDictionary doesn't guarantee the value factory executes only once if there are multiple simultaneous callers,
                // so this ensures that CreateAndInitializePluginAsync is only called exactly once.
                descriptor => new Lazy<Task<ProjectCachePlugin>>(() => StartPluginUnlessDisposed(descriptor, projectGraph, buildRequestConfiguration, requestedTargets, cancellationToken)));

        /// <summary>
        /// DisposeAsync forces the Lazy of every registered plugin, to end it. When DisposeAsync is the first to force it, the plugin
        /// was never started: it is not started then. A plugin whose start already began is awaited and ended instead, since the
        /// Lazy runs this only once.
        /// </summary>
        [RequiresUnreferencedCode("Loads a project cache plugin assembly from disk and reflects over its types, which is incompatible with trimming.")]
        private Task<ProjectCachePlugin> StartPluginUnlessDisposed(
            ProjectCacheDescriptor projectCacheDescriptor,
            ProjectGraph? projectGraph,
            BuildRequestConfiguration? buildRequestConfiguration,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
        {
            if (!_isDisposed)
            {
                return CreateAndInitializePluginAsync(projectCacheDescriptor, projectGraph, buildRequestConfiguration, requestedTargets, cancellationToken);
            }

            // No instance: DisposeAsync skips it, and a late query gets this exception.
            string name = projectCacheDescriptor.PluginInstance?.GetType().Name ?? projectCacheDescriptor.PluginAssemblyPath ?? string.Empty;
            var notStarted = ExceptionDispatchInfo.Capture(new ObjectDisposedException(nameof(ProjectCacheService)));
#if FEATURE_REPORTFILEACCESSES
            return Task.FromResult(new ProjectCachePlugin(name, PluginInstance: null, HandlerRegistration: null, notStarted));
#else
            return Task.FromResult(new ProjectCachePlugin(name, PluginInstance: null, notStarted));
#endif
        }

        private IEnumerable<ProjectCacheDescriptor> GetProjectCacheDescriptors(ProjectInstance projectInstance)
        {
            if (_globalProjectCacheDescriptor != null)
            {
                yield return _globalProjectCacheDescriptor;
            }

            ICollection<ProjectItemInstance> items = projectInstance.GetItems(ItemTypeNames.ProjectCachePlugin);
            foreach (ProjectItemInstance item in items)
            {
                string pluginPath = FileUtilities.NormalizePath(Path.Combine(item.Project.Directory, item.EvaluatedInclude));

                var pluginSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (ProjectMetadataInstance metadatum in item.Metadata)
                {
                    pluginSettings.Add(metadatum.Name, metadatum.EvaluatedValue);
                }

                yield return ProjectCacheDescriptor.FromAssemblyPath(pluginPath, pluginSettings);
            }
        }

        [RequiresUnreferencedCode("Loads a project cache plugin assembly from disk and reflects over its types, which is incompatible with trimming.")]
        private async Task<ProjectCachePlugin> CreateAndInitializePluginAsync(
            ProjectCacheDescriptor projectCacheDescriptor,
            ProjectGraph? projectGraph,
            BuildRequestConfiguration? buildRequestConfiguration,
            ICollection<string> requestedTargets,
            CancellationToken cancellationToken)
        {
            BuildEventContext buildEventContext = BuildEventContext.Invalid;
            IElementLocation elementLocation = ElementLocation.Empty;
            var pluginLogger = new LoggingServiceToPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            var experimentalPluginLogger = new LoggingServiceToExperimentalPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            IProjectCachePluginBase? pluginInstance = null;
            string pluginTypeName;

            if (projectCacheDescriptor.PluginInstance != null)
            {
                pluginInstance = projectCacheDescriptor.PluginInstance;
                pluginTypeName = projectCacheDescriptor.PluginInstance.GetType().Name;
            }
            else
            {
                ArgumentNullException.ThrowIfNull(projectCacheDescriptor.PluginAssemblyPath);

                string pluginAssemblyPath = projectCacheDescriptor.PluginAssemblyPath!;
                pluginTypeName = pluginAssemblyPath; // Just in case the assembly can't be loaded, the path would be helpful to help identify the problem.
                try
                {
                    MSBuildEventSource.Log.ProjectCacheCreatePluginInstanceStart(pluginAssemblyPath);

                    Type pluginType = GetTypeFromAssemblyPath(pluginAssemblyPath);
                    pluginTypeName = pluginType.Name;

                    pluginInstance = CreatePluginInstanceFromType(pluginType);
                }
                catch (Exception e)
                {
                    return new ProjectCachePlugin(
                        pluginTypeName,
                        PluginInstance: null,
#if FEATURE_REPORTFILEACCESSES
                        HandlerRegistration: null,
#endif
                        ExceptionDispatchInfo.Capture(e));
                }
                finally
                {
                    MSBuildEventSource.Log.ProjectCacheCreatePluginInstanceStop(pluginAssemblyPath, pluginTypeName);
                }
            }

            IReadOnlyCollection<ProjectGraphEntryPoint>? graphEntryPoints = buildRequestConfiguration != null
                ? GetGraphEntryPoints(buildRequestConfiguration)
                : null;

            // In practice, the underlying type of the ICollection is a List<string> so attempt to cast first
            IReadOnlyList<string> requestedTargetsList = requestedTargets as List<string> ?? requestedTargets.ToList();

            _loggingService.LogComment(buildEventContext, MessageImportance.High, "LoadingProjectCachePlugin", pluginTypeName);
            MSBuildEventSource.Log.ProjectCacheBeginBuildStart(pluginTypeName);

            try
            {
                // Handle current plugin type
                if (pluginInstance is ProjectCachePluginBase currentPlugin)
                {
                    await currentPlugin.BeginBuildAsync(
                        new CacheContext(
                            projectCacheDescriptor.PluginSettings,
                            DefaultMSBuildFileSystem.Instance,
                            requestedTargetsList,
                            projectGraph,
                            graphEntryPoints),
                        pluginLogger,
                        cancellationToken);
                }
                // Handle experimental plugin type
#pragma warning disable CS0618 // Type or member is obsolete
                else if (pluginInstance is Experimental.ProjectCache.ProjectCachePluginBase experimentalPlugin)
                {
                    await experimentalPlugin.BeginBuildAsync(
                        new Experimental.ProjectCache.CacheContext(
                            projectCacheDescriptor.PluginSettings,
                            DefaultMSBuildFileSystem.Instance,
                            requestedTargetsList,
                            projectGraph,
                            graphEntryPoints),
                        experimentalPluginLogger,
                        cancellationToken);
                }
#pragma warning restore CS0618 // Type or member is obsolete

                if (pluginLogger.HasLoggedErrors || experimentalPluginLogger.HasLoggedErrors)
                {
                    ProjectCacheException.ThrowForErrorLoggedInsideTheProjectCache("ProjectCacheInitializationFailed");
                }

#if FEATURE_REPORTFILEACCESSES
                FileAccessManager.HandlerRegistration? handlerRegistration = null;
                if (_componentHost.BuildParameters.ReportFileAccesses)
                {
                    if (pluginInstance is ProjectCachePluginBase currentPluginForFileAccess)
                    {
                        handlerRegistration = _fileAccessManager.RegisterHandlers(
                            (buildRequest, fileAccessData) =>
                            {
                                // TODO: Filter out projects which do not configure this plugin
                                FileAccessContext fileAccessContext = GetFileAccessContext(buildRequest);
                                currentPluginForFileAccess.HandleFileAccess(fileAccessContext, fileAccessData);
                            },
                            (buildRequest, processData) =>
                            {
                                // TODO: Filter out projects which do not configure this plugin
                                FileAccessContext fileAccessContext = GetFileAccessContext(buildRequest);
                                currentPluginForFileAccess.HandleProcess(fileAccessContext, processData);
                            });
                    }
#pragma warning disable CS0618 // Type or member is obsolete
                    else if (pluginInstance is Experimental.ProjectCache.ProjectCachePluginBase experimentalPluginForFileAccess)
                    {
                        handlerRegistration = _fileAccessManager.RegisterHandlers(
                            (buildRequest, fileAccessData) =>
                            {
                                Experimental.ProjectCache.FileAccessContext fileAccessContext = GetExperimentalFileAccessContext(buildRequest);
                                experimentalPluginForFileAccess.HandleFileAccess(fileAccessContext, fileAccessData);
                            },
                            (buildRequest, processData) =>
                            {
                                Experimental.ProjectCache.FileAccessContext fileAccessContext = GetExperimentalFileAccessContext(buildRequest);
                                experimentalPluginForFileAccess.HandleProcess(fileAccessContext, processData);
                            });
                    }
#pragma warning restore CS0618 // Type or member is obsolete
                }
#endif

#if FEATURE_REPORTFILEACCESSES
                return new ProjectCachePlugin(
                    pluginTypeName,
                    pluginInstance,
                    handlerRegistration);
#else
                return new ProjectCachePlugin(
                    pluginTypeName,
                    pluginInstance);
#endif
            }
            catch (Exception e)
            {
#if FEATURE_REPORTFILEACCESSES
                return new ProjectCachePlugin(
                    pluginTypeName,
                    PluginInstance: null,
                    HandlerRegistration: null,
                    ExceptionDispatchInfo.Capture(e));
#else
                return new ProjectCachePlugin(
                    pluginTypeName,
                    PluginInstance: null,
                    ExceptionDispatchInfo.Capture(e));
#endif
            }
            finally
            {
                MSBuildEventSource.Log.ProjectCacheBeginBuildStop(pluginTypeName);
            }
        }

        private FileAccessContext GetFileAccessContext(BuildRequest buildRequest)
        {
            BuildRequestConfiguration configuration = _configCache[buildRequest.ConfigurationId];
            IReadOnlyDictionary<string, string> globalProperties = GetGlobalProperties(configuration);
            return new FileAccessContext(configuration.ProjectFullPath, globalProperties, buildRequest.Targets);
        }

#pragma warning disable CS0618 // Type or member is obsolete
        private Experimental.ProjectCache.FileAccessContext GetExperimentalFileAccessContext(BuildRequest buildRequest)
        {
            BuildRequestConfiguration configuration = _configCache[buildRequest.ConfigurationId];
            IReadOnlyDictionary<string, string> globalProperties = GetGlobalProperties(configuration);
            return new Experimental.ProjectCache.FileAccessContext(configuration.ProjectFullPath, globalProperties, buildRequest.Targets);
        }
#pragma warning restore CS0618 // Type or member is obsolete

        private IReadOnlyDictionary<string, string> GetGlobalProperties(BuildRequestConfiguration configuration)
            => _globalPropertiesPerConfiguration.GetOrAdd(
                    configuration,
                    static configuration =>
                    {
                        Dictionary<string, string> globalProperties = new(configuration.GlobalProperties.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (ProjectPropertyInstance property in configuration.GlobalProperties)
                        {
                            globalProperties.Add(property.Name, property.EvaluatedValue);
                        }

                        return globalProperties;
                    });

        private static IProjectCachePluginBase CreatePluginInstanceFromType([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type pluginType)
        {
            try
            {
                if (typeof(ProjectCachePluginBase).IsAssignableFrom(pluginType))
                {
                    return (ProjectCachePluginBase)Activator.CreateInstance(pluginType)!;
                }
#pragma warning disable CS0618 // Type or member is obsolete
                else if (typeof(Experimental.ProjectCache.ProjectCachePluginBase).IsAssignableFrom(pluginType))
                {
                    return (Experimental.ProjectCache.ProjectCachePluginBase)Activator.CreateInstance(pluginType)!;
                }
#pragma warning restore CS0618 // Type or member is obsolete
                else
                {
                    throw new InvalidOperationException($"Plugin type '{pluginType}' does not derive from a supported plugin base class.");
                }
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                HandlePluginException(e.InnerException, "Constructor");
                // This will never be reached due to the exception, but satisfies the compiler
                throw;
            }
        }

        [RequiresUnreferencedCode("Loads a project cache plugin assembly from disk and reflects over its exported types, which is incompatible with trimming.")]
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        private static Type GetTypeFromAssemblyPath(string pluginAssemblyPath)
        {
            Assembly assembly = LoadAssembly(pluginAssemblyPath);

            Type? type = GetTypes<ProjectCachePluginBase>(assembly).FirstOrDefault();
#pragma warning disable CS0618 // Type or member is obsolete
            type ??= GetTypes<Experimental.ProjectCache.ProjectCachePluginBase>(assembly).FirstOrDefault();
#pragma warning restore CS0618 // Type or member is obsolete
            if (type == null)
            {
                ProjectCacheException.ThrowForMSBuildIssueWithTheProjectCache("NoProjectCachePluginFoundInAssembly", pluginAssemblyPath);
            }

            return type!;

            Assembly LoadAssembly(string resolverPath)
            {
#if !FEATURE_ASSEMBLYLOADCONTEXT
                return Assembly.LoadFrom(resolverPath);
#else
                return s_loader.LoadFromPath(resolverPath);
#endif
            }

            IEnumerable<Type> GetTypes<T>(Assembly assembly)
            {
                return assembly.ExportedTypes
                    .Where(t => t.IsClass && t.IsPublic && !t.IsAbstract && typeof(T).IsAssignableFrom(t));
            }
        }

#if FEATURE_ASSEMBLYLOADCONTEXT
        private static readonly CoreClrAssemblyLoader s_loader = new CoreClrAssemblyLoader();
#endif

        public bool ShouldUseCache(BuildRequestConfiguration buildRequestConfiguration)
        {
            if (IsDesignTimeBuild(buildRequestConfiguration))
            {
                return false;
            }

            if (_globalProjectCacheDescriptor != null)
            {
                return true;
            }

            // We've determined it's the VS scenario and know that there are project cache plugins.
            if (_isVsScenario)
            {
                return true;
            }

            // If the project isn't loaded, don't force it to be just to check if it's cacheable as this may not be very performant.
            if (!buildRequestConfiguration.IsLoaded)
            {
                return false;
            }

            // Retrieve the project if it is cached and keep it in memory while checking its cache descriptors.
            using BuildRequestConfiguration.ProjectInstanceUsageScope projectInstanceUsage =
                buildRequestConfiguration.AcquireProjectInstanceUsage();

            // Check if there are any project cache items defined in the project
            return GetProjectCacheDescriptors(buildRequestConfiguration.Project).Any();
        }

        private bool IsDesignTimeBuild(BuildRequestConfiguration buildRequestConfiguration)
        {
            string? designTimeBuild = buildRequestConfiguration.GlobalProperties[DesignTimeProperties.DesignTimeBuild]?.EvaluatedValue;
            string? buildingProject = buildRequestConfiguration.GlobalProperties[DesignTimeProperties.BuildingProject]?.EvaluatedValue;
            return ConversionUtilities.ConvertStringToBool(designTimeBuild, nullOrWhitespaceIsFalse: true)
                || (buildingProject != null && !ConversionUtilities.ConvertStringToBool(buildingProject, nullOrWhitespaceIsFalse: true));
        }

        [RequiresUnreferencedCode("Loads project cache plugin assemblies from disk and reflects over their types, which is incompatible with trimming.")]
        public void PostCacheRequest(CacheRequest cacheRequest, CancellationToken cancellationToken)
        {
            EnsureNotDisposed();

            Task.Run(
                async () =>
                {
                    try
                    {
                        (CacheResult cacheResult, int projectContextId) = await ProcessCacheRequestAsync();
                        _buildManager.PostCacheResult(cacheRequest, cacheResult, projectContextId);
                    }
                    catch (Exception e)
                    {
                        _buildManager.PostCacheResult(cacheRequest, CacheResult.IndicateException(e), BuildEventContext.InvalidProjectContextId);
                    }
                },
                cancellationToken);

            async ValueTask<(CacheResult Result, int ProjectContextId)> ProcessCacheRequestAsync()
            {
                // The configuration cache is shared with the in-proc node's BuildRequestEngine, which may run a
                // memory-pressure sweep on its own thread. Keep the project in memory for this entire operation:
                // the ProjectInstance below is handed to the plugin and is used until the query completes.
                using BuildRequestConfiguration.ProjectInstanceUsageScope projectInstanceUsage =
                    cacheRequest.Configuration.AcquireProjectInstanceUsage();

                EvaluateProjectIfNecessary(cacheRequest.Submission, cacheRequest.Configuration);

                BuildRequestData buildRequest = new BuildRequestData(
                    cacheRequest.Configuration.Project,
                    cacheRequest.Submission.BuildRequestData?.TargetNames.ToArray() ?? []);
                BuildEventContext buildEventContext = _loggingService.CreateProjectCacheBuildEventContext(
                    cacheRequest.Submission.SubmissionId,
                    evaluationId: cacheRequest.Configuration.Project.EvaluationId,
                    projectInstanceId: cacheRequest.Configuration.ConfigurationId,
                    projectFile: cacheRequest.Configuration.Project.FullPath);

                CacheResult cacheResult;
                try
                {
                    cacheResult = await GetCacheResultAsync(buildRequest, cacheRequest.Configuration, buildEventContext, cancellationToken);
                }
                catch (Exception ex)
                {
                    // Wrap the exception here so we can preserve the ProjectContextId
                    cacheResult = CacheResult.IndicateException(ex);
                }

                return (cacheResult, buildEventContext.ProjectContextId);
            }

            void EvaluateProjectIfNecessary(BuildSubmission submission, BuildRequestConfiguration configuration)
            {
                Assumed.NotNull(submission.BuildRequestData, "Submission BuildRequestData is not populated.");

                lock (configuration)
                {
                    if (!configuration.IsLoaded)
                    {
                        configuration.LoadProjectIntoConfiguration(
                            _buildManager,
                            submission.BuildRequestData!.Flags,
                            submission.SubmissionId,
                            Scheduler.InProcNodeId);

                        // If we're taking the time to evaluate, avoid having other nodes to repeat the same evaluation.
                        // Based on the assumption that ProjectInstance serialization is faster than evaluating from scratch.
                        configuration.Project.TranslateEntireState = true;
                    }
                }
            }
        }

        [RequiresUnreferencedCode("Loads project cache plugin assemblies from disk and reflects over their types, which is incompatible with trimming.")]
        private async ValueTask<CacheResult> GetCacheResultAsync(BuildRequestData buildRequest, BuildRequestConfiguration buildRequestConfiguration, BuildEventContext buildEventContext, CancellationToken cancellationToken)
        {
            Assumed.NotNull(buildRequest.ProjectInstance);

            ElementLocation elementLocation = ElementLocation.Create(buildRequest.ProjectFullPath);
            var pluginLogger = new LoggingServiceToPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);
            var experimentalPluginLogger = new LoggingServiceToExperimentalPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            string? targetNames = buildRequest.TargetNames != null && buildRequest.TargetNames.Count > 0
                ? string.Join(", ", buildRequest.TargetNames)
                : null;
            if (string.IsNullOrEmpty(targetNames))
            {
                _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheQueryStartedWithDefaultTargets", buildRequest.ProjectFullPath);
            }
            else
            {
                _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheQueryStartedWithTargetNames", buildRequest.ProjectFullPath, targetNames);
            }

            HashSet<ProjectCacheDescriptor> queriedCaches = new(ProjectCacheDescriptorEqualityComparer.Instance);
            CacheResult? cacheResult = null;
            foreach (ProjectCacheDescriptor projectCacheDescriptor in GetProjectCacheDescriptors(buildRequest.ProjectInstance!))
            {
                // Ensure each unique plugin is only queried once
                if (!queriedCaches.Add(projectCacheDescriptor))
                {
                    continue;
                }

                ICollection<string> requestedTargetsList = buildRequestConfiguration.RequestedTargets as ICollection<string> ?? buildRequestConfiguration.RequestedTargets.ToList();
                ProjectCachePlugin plugin = await GetProjectCachePluginAsync(projectCacheDescriptor, projectGraph: null, buildRequestConfiguration, requestedTargetsList, cancellationToken);
                try
                {
                    // Rethrow any initialization exception.
                    plugin.InitializationException?.Throw();


                    Assumed.NotNull(plugin.PluginInstance, $"Plugin '{plugin.Name}' instance is null");

                    MSBuildEventSource.Log.ProjectCacheGetCacheResultStart(plugin.Name, buildRequest.ProjectFullPath, targetNames ?? MSBuildConstants.DefaultTargetsMarker);
                    if (plugin.PluginInstance is ProjectCachePluginBase currentPlugin)
                    {
                        cacheResult = await currentPlugin.GetCacheResultAsync(buildRequest, pluginLogger, cancellationToken);
                    }
#pragma warning disable CS0618 // Type or member is obsolete
                    else if (plugin.PluginInstance is Experimental.ProjectCache.ProjectCachePluginBase experimentalPlugin)
                    {
                        Experimental.ProjectCache.CacheResult cacheResultExp = await experimentalPlugin.GetCacheResultAsync(buildRequest, experimentalPluginLogger, cancellationToken);
                        cacheResult = CacheResult.FromExperimental(cacheResultExp);
                    }
#pragma warning restore CS0618 // Type or member is obsolete
                    else
                    {
                        InternalError.Throw($"Unknown plugin type: {plugin.Name}");
                    }

                    if (pluginLogger.HasLoggedErrors || experimentalPluginLogger.HasLoggedErrors || cacheResult.ResultType == CacheResultType.None)
                    {
                        ProjectCacheException.ThrowForErrorLoggedInsideTheProjectCache("ProjectCacheQueryFailed", buildRequest.ProjectFullPath);
                    }

                    if (cacheResult.ResultType == CacheResultType.CacheHit)
                    {
                        break;
                    }
                }
                catch (Exception e) when (e is not ProjectCacheException)
                {
                    HandlePluginException(e, nameof(ProjectCachePluginBase.GetCacheResultAsync));
                    return null!; // Unreachable
                }
                finally
                {
                    if (MSBuildEventSource.Log.IsEnabled())
                    {
                        string cacheResultType = cacheResult?.ResultType.ToString() ?? nameof(CacheResultType.None);
                        MSBuildEventSource.Log.ProjectCacheGetCacheResultStop(plugin.Name, buildRequest.ProjectFullPath, targetNames ?? "<default>", cacheResultType);
                    }
                }
            }

            // Handle the case of no configured plugins.
            cacheResult ??= CacheResult.IndicateNonCacheHit(CacheResultType.CacheNotApplicable);

            switch (cacheResult.ResultType)
            {
                case CacheResultType.CacheHit:
                    if (string.IsNullOrEmpty(targetNames))
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheHitWithDefaultTargets", buildRequest.ProjectFullPath);
                    }
                    else
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheHitWithTargetNames", buildRequest.ProjectFullPath, targetNames);
                    }

                    // Similar to CopyFilesToOutputDirectory from Microsoft.Common.CurrentVersion.targets, so that progress can be seen.
                    // TODO: This should be indented by the console logger. That requires making these log events structured.
                    if (!buildRequestConfiguration.IsTraversal)
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.High, "ProjectCacheHitWithOutputs", buildRequest.ProjectInstance!.GetPropertyValue(ReservedPropertyNames.ProjectName));
                    }

                    break;
                case CacheResultType.CacheMiss:
                    if (string.IsNullOrEmpty(targetNames))
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheMissWithDefaultTargets", buildRequest.ProjectFullPath);
                    }
                    else
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheMissWithTargetNames", buildRequest.ProjectFullPath, targetNames);
                    }

                    break;
                case CacheResultType.CacheNotApplicable:
                    if (string.IsNullOrEmpty(targetNames))
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheNotApplicableWithDefaultTargets", buildRequest.ProjectFullPath);
                    }
                    else
                    {
                        _loggingService.LogComment(buildEventContext, MessageImportance.Normal, "ProjectCacheNotApplicableWithTargetNames", buildRequest.ProjectFullPath, targetNames);
                    }

                    break;
                case CacheResultType.None: // Should not get here based on the throw above
                default:
                    throw new ArgumentOutOfRangeException();
            }

            return cacheResult;
        }

        private IReadOnlyCollection<ProjectGraphEntryPoint> GetGraphEntryPoints(BuildRequestConfiguration configuration)
        {
            var globalProperties = new Dictionary<string, string>(configuration.GlobalProperties.Count, StringComparer.OrdinalIgnoreCase);
            foreach (ProjectPropertyInstance property in configuration.GlobalProperties)
            {
                // If any project specific property is set, it will propagate down the project graph and force all nodes to that property's specific side effects, which is incorrect.
                if (!s_projectSpecificPropertyNames.Contains(property.Name))
                {
                    globalProperties.Add(property.Name, property.EvaluatedValue);
                }
            }

            if (globalProperties.TryGetValue(SolutionProjectGenerator.CurrentSolutionConfigurationContents, out string? solutionConfigurationXml)
                && !string.IsNullOrWhiteSpace(solutionConfigurationXml))
            {
                // A solution supports multiple solution configurations (different values for Configuration and Platform).
                // Each solution configuration generates a different static graph.
                // Therefore, plugin implementations that rely on creating static graphs in their BeginBuild methods need access to the
                // currently solution configuration used by VS.
                //
                // In this VS workaround, however, we do not have access to VS' solution configuration. The only information we have is a global property
                // named "CurrentSolutionConfigurationContents" that VS sets on each built project. It does not contain the solution configuration itself, but
                // instead it contains information on how the solution configuration maps to each project's configuration.
                //
                // So instead of using the solution file as the entry point, we parse this VS property and extract graph entry points from it, for every project
                // mentioned in the "CurrentSolutionConfigurationContents" global property.
                return GenerateGraphEntryPointsFromSolutionConfigurationXml(solutionConfigurationXml!, configuration.ProjectFullPath, globalProperties);
            }
            else
            {
                return [new ProjectGraphEntryPoint(configuration.ProjectFullPath, globalProperties)];
            }

            static IReadOnlyCollection<ProjectGraphEntryPoint> GenerateGraphEntryPointsFromSolutionConfigurationXml(
                string solutionConfigurationXml,
                string definingProjectPath,
                Dictionary<string, string> templateGlobalProperties)
            {
                XmlNodeList? projectConfigurations = SolutionConfiguration.GetProjectConfigurations(solutionConfigurationXml);
                if (projectConfigurations == null || projectConfigurations.Count == 0)
                {
                    return Array.Empty<ProjectGraphEntryPoint>();
                }

                var graphEntryPoints = new List<ProjectGraphEntryPoint>(projectConfigurations.Count);

                foreach (XmlElement projectConfiguration in projectConfigurations)
                {
                    Assumed.NotNull(projectConfiguration.Attributes);

                    var buildProjectInSolution = projectConfiguration.Attributes![SolutionConfiguration.BuildProjectInSolutionAttribute];
                    if (buildProjectInSolution is not null &&
                        string.IsNullOrWhiteSpace(buildProjectInSolution.Value) is false &&
                        bool.TryParse(buildProjectInSolution.Value, out var buildProject) &&
                        buildProject is false)
                    {
                        continue;
                    }

                    XmlAttribute? projectPathAttribute = projectConfiguration.Attributes![SolutionConfiguration.AbsolutePathAttribute];
                    Assumed.NotNull(projectPathAttribute, "Expected VS to set the project path on each ProjectConfiguration element.");

                    string projectPath = projectPathAttribute!.Value;

                    (string configuration, string platform) = SolutionFile.ParseConfigurationName(projectConfiguration.InnerText, definingProjectPath, 0, solutionConfigurationXml);

                    // Take the defining project global properties and override the configuration and platform.
                    // It's sufficient to only set Configuration and Platform.
                    // But we send everything to maximize the plugins' potential to quickly workaround potential MSBuild issues while the MSBuild fixes flow into VS.
                    var globalProperties = new Dictionary<string, string>(templateGlobalProperties, StringComparer.OrdinalIgnoreCase)
                    {
                        ["Configuration"] = configuration,
                        ["Platform"] = platform
                    };

                    graphEntryPoints.Add(new ProjectGraphEntryPoint(projectPath, globalProperties));
                }

                return graphEntryPoints;
            }
        }

        public async Task HandleBuildResultAsync(
            BuildRequestConfiguration requestConfiguration,
            BuildResult buildResult,
            BuildEventContext buildEventContext,
            CancellationToken cancellationToken)
        {
            if (_projectCachePlugins.IsEmpty)
            {
                return;
            }

            // The ProjectInstance may not be loaded on the in-proc node when the project was built on an
            // out-of-proc worker. VS submits builds by project path (without a ProjectInstance), so the
            // configuration is added to the in-proc cache with _project=null. The worker node loads and
            // evaluates the project locally, but the ProjectInstance is never transferred back — it's too
            // large to serialize across the named pipe (only the BuildResult with target outcomes is returned).
            //
            // This method is reached because ShouldUseCache is shared by two call sites:
            //   1. Pre-build (BuildManager.ExecuteSubmission): decides whether to issue a cache request.
            //      The project isn't evaluated yet, so ShouldUseCache must return true in VS/global-plugin
            //      scenarios without requiring IsLoaded. The cache request path (PostCacheRequest) handles
            //      loading the project itself via EvaluateProjectIfNecessary.
            //   2. Post-build (BuildManager.HandleResult): decides whether to notify cache plugins about
            //      the build result. Here the in-proc config may still have no ProjectInstance if the
            //      project was built on an out-of-proc node.
            //
            // We check IsLoaded rather than Project==null because the Project getter asserts !IsCached
            // and would throw if the configuration happens to be in cached-to-disk state. IsLoaded is
            // a safe read-only check (_project?.IsLoaded == true) with no side effects.
            //
            // Skipping is safe: the build already completed successfully and the cache plugin's
            // HandleProjectFinishedAsync needs a loaded ProjectInstance to determine which plugins
            // apply (via GetProjectCacheDescriptors) and to provide project context to the plugin.
            if (!requestConfiguration.IsLoaded)
            {
                return;
            }

            List<ProjectCacheDescriptor> projectCacheDescriptors;
            // Retrieve the project if it is cached and keep it in memory while determining which plugins apply.
            using (requestConfiguration.AcquireProjectInstanceUsage())
            {
                projectCacheDescriptors = GetProjectCacheDescriptors(requestConfiguration.Project).ToList();
            }

            if (projectCacheDescriptors.Count == 0)
            {
                return;
            }

#if FEATURE_REPORTFILEACCESSES
            if (_componentHost.BuildParameters.ReportFileAccesses)
            {
                _fileAccessManager.WaitForFileAccessReportCompletion(buildResult.GlobalRequestId, cancellationToken);
            }
#endif

            IReadOnlyDictionary<string, string> globalProperties = GetGlobalProperties(requestConfiguration);

            List<string> targets = buildResult.ResultsByTarget?.Keys.ToList() ?? new();
            string? targetNames = string.Join(", ", targets);

            FileAccessContext fileAccessContext = new(requestConfiguration.ProjectFullPath, globalProperties, targets);
#pragma warning disable CS0618 // Type or member is obsolete
            Experimental.ProjectCache.FileAccessContext experimentalFileAccessContext = new(requestConfiguration.ProjectFullPath, globalProperties, targets);
#pragma warning restore CS0618 // Type or member is obsolete

            ElementLocation elementLocation = ElementLocation.Create(requestConfiguration.ProjectFullPath);
            var pluginLogger = new LoggingServiceToPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            var experimentalPluginLogger = new LoggingServiceToExperimentalPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            Task[] tasks = new Task[projectCacheDescriptors.Count];
            int idx = 0;
            foreach (ProjectCacheDescriptor projectCacheDescriptor in projectCacheDescriptors)
            {
                tasks[idx++] = Task.Run(
                    async () =>
                    {
                        if (!_projectCachePlugins.TryGetValue(projectCacheDescriptor, out Lazy<Task<ProjectCachePlugin>>? pluginLazyTask))
                        {
                            // The plugin might not be in the collection if it was never initialized, which can happen if there are multiple plugins
                            // and the first one(s) always handles the cache request so the subsequent one(s) never get lazy initialized.
                            return;
                        }

                        ProjectCachePlugin plugin = await pluginLazyTask.Value;

                        // Rethrow any initialization exception.
                        plugin.InitializationException?.Throw();

                        Assumed.NotNull(plugin.PluginInstance, $"Plugin '{plugin.Name}' instance is null");

                        MSBuildEventSource.Log.ProjectCacheHandleBuildResultStart(plugin.Name, fileAccessContext.ProjectFullPath, targetNames);
                        try
                        {
#pragma warning disable CS0618 // Type or member is obsolete
                            if (plugin.PluginInstance is Experimental.ProjectCache.ProjectCachePluginBase experimentalPlugin)
                            {
                                await experimentalPlugin.HandleProjectFinishedAsync(experimentalFileAccessContext, buildResult, experimentalPluginLogger, cancellationToken);
                            }
                            else if (plugin.PluginInstance is ProjectCachePluginBase currentPlugin)
                            {
                                await currentPlugin.HandleProjectFinishedAsync(fileAccessContext, buildResult, pluginLogger, cancellationToken);
                            }
#pragma warning restore CS0618 // Type or member is obsolete
                        }
                        catch (Exception e) when (e is not ProjectCacheException)
                        {
                            HandlePluginException(e, nameof(ProjectCachePluginBase.HandleProjectFinishedAsync));
                        }
                        finally
                        {
                            MSBuildEventSource.Log.ProjectCacheHandleBuildResultStop(plugin.Name, fileAccessContext.ProjectFullPath, targetNames);
                        }
                    },
                    cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (pluginLogger.HasLoggedErrors)
            {
                ProjectCacheException.ThrowForErrorLoggedInsideTheProjectCache("ProjectCacheHandleBuildResultFailed", fileAccessContext.ProjectFullPath);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;

            if (_projectCachePlugins.IsEmpty)
            {
                return;
            }

            BuildEventContext buildEventContext = BuildEventContext.Invalid;
            IElementLocation elementLocation = ElementLocation.Empty;
            var pluginLogger = new LoggingServiceToPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            var experimentalPluginLogger = new LoggingServiceToExperimentalPluginLoggerAdapter(
                _loggingService,
                buildEventContext,
                elementLocation);

            _loggingService.LogComment(buildEventContext, MessageImportance.Low, "ProjectCacheEndBuild");

            Task[] cleanupTasks = new Task[_projectCachePlugins.Count];
            int idx = 0;
            foreach (KeyValuePair<ProjectCacheDescriptor, Lazy<Task<ProjectCachePlugin>>> kvp in _projectCachePlugins)
            {
                cleanupTasks[idx++] = Task.Run(async () =>
                {
                    ProjectCachePlugin plugin = await kvp.Value.Value;

                    // If there is no instance, the exceptions would have bubbled up already, so skip cleanup for this one.
                    if (plugin.PluginInstance == null)
                    {
                        return;
                    }

#if FEATURE_REPORTFILEACCESSES
                    if (plugin.HandlerRegistration.HasValue)
                    {
                        plugin.HandlerRegistration.Value.Dispose();
                    }
#endif

                    MSBuildEventSource.Log.ProjectCacheEndBuildStart(plugin.Name);
                    try
                    {
#pragma warning disable CS0618 // Type or member is obsolete
                        if (plugin.PluginInstance is Experimental.ProjectCache.ProjectCachePluginBase experimentalPlugin)
                        {
                            await experimentalPlugin.EndBuildAsync(experimentalPluginLogger, CancellationToken.None);
                        }
                        else if (plugin.PluginInstance is ProjectCachePluginBase currentPlugin)
                        {
                            await currentPlugin.EndBuildAsync(pluginLogger, CancellationToken.None);
                        }
#pragma warning restore CS0618 // Type or member is obsolete
                    }
#pragma warning disable CS0618 // Type or member is obsolete
                    catch (Exception e) when (e is not ProjectCacheException && e is not Experimental.ProjectCache.ProjectCacheException)
#pragma warning restore CS0618 // Type or member is obsolete
                    {
                        HandlePluginException(e, nameof(ProjectCachePluginBase.EndBuildAsync));
                    }
                    finally
                    {
                        MSBuildEventSource.Log.ProjectCacheEndBuildStop(plugin.Name);
                    }
                });
            }

            await Task.WhenAll(cleanupTasks).ConfigureAwait(false);

            if (pluginLogger.HasLoggedErrors || experimentalPluginLogger.HasLoggedErrors)
            {
                ProjectCacheException.ThrowForErrorLoggedInsideTheProjectCache("ProjectCacheShutdownFailed");
            }
        }

        private void EnsureNotDisposed()
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(ProjectCacheService));
            }
        }

        private static void HandlePluginException(Exception e, string apiExceptionWasThrownFrom)
        {
            if (ExceptionHandling.IsCriticalException(e))
            {
                throw e;
            }

            ProjectCacheException.ThrowAsUnhandledException(
                e,
                "ProjectCacheException",
                apiExceptionWasThrownFrom);
        }

        private class LoggingServiceToPluginLoggerAdapter : PluginLoggerBase
        {
            private readonly ILoggingService _loggingService;

            private readonly BuildEventContext _buildEventContext;

            private readonly IElementLocation _elementLocation;

            public override bool HasLoggedErrors { get; protected set; }

            public LoggingServiceToPluginLoggerAdapter(
                ILoggingService loggingService,
                BuildEventContext buildEventContext,
                IElementLocation elementLocation)
            {
                _loggingService = loggingService;
                _buildEventContext = buildEventContext;
                _elementLocation = elementLocation;
            }

            public override void LogMessage(string message, MessageImportance? messageImportance = null)
            {
                _loggingService.LogCommentFromText(
                    _buildEventContext,
                    messageImportance ?? MessageImportance.Normal,
                    message);
            }

            public override void LogWarning(string warning)
            {
                _loggingService.LogWarningFromText(
                    _buildEventContext,
                    DiagnosticSubcategory.None,
                    warningCode: null,
                    helpKeyword: null,
                    _elementLocation,
                    warning);
            }

            public override void LogError(string error)
            {
                HasLoggedErrors = true;

                _loggingService.LogErrorFromText(
                    _buildEventContext,
                    DiagnosticSubcategory.None,
                    errorCode: null,
                    helpKeyword: null,
                    _elementLocation,
                    error);
            }
        }

#pragma warning disable CS0618 // Type or member is obsolete
        private class LoggingServiceToExperimentalPluginLoggerAdapter : Experimental.ProjectCache.PluginLoggerBase
#pragma warning restore CS0618 // Type or member is obsolete
        {
            private readonly ILoggingService _loggingService;

            private readonly BuildEventContext _buildEventContext;

            private readonly IElementLocation _elementLocation;

            public override bool HasLoggedErrors { get; protected set; }

            public LoggingServiceToExperimentalPluginLoggerAdapter(
                ILoggingService loggingService,
                BuildEventContext buildEventContext,
                IElementLocation elementLocation)
            {
                _loggingService = loggingService;
                _buildEventContext = buildEventContext;
                _elementLocation = elementLocation;
            }

            public override void LogMessage(string message, MessageImportance? messageImportance = null)
            {
                _loggingService.LogCommentFromText(
                    _buildEventContext,
                    messageImportance ?? MessageImportance.Normal,
                    message);
            }

            public override void LogWarning(string warning)
            {
                _loggingService.LogWarningFromText(
                    _buildEventContext,
                    DiagnosticSubcategory.None,
                    warningCode: null,
                    helpKeyword: null,
                    _elementLocation,
                    warning);
            }

            public override void LogError(string error)
            {
                HasLoggedErrors = true;

                _loggingService.LogErrorFromText(
                    _buildEventContext,
                    DiagnosticSubcategory.None,
                    errorCode: null,
                    helpKeyword: null,
                    _elementLocation,
                    error);
            }
        }
    }
}
