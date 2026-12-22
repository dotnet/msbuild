// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_REPORTFILEACCESSES
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.FileAccess;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared.FileSystem;

namespace Microsoft.Build.FileAccesses
{
    internal sealed class FileAccessManager : IFileAccessManager
    {
        private record Handlers(Action<BuildRequest, FileAccessData> FileAccessHander, Action<BuildRequest, ProcessData> ProcessHandler);

        // Request boundaries travel on the same pipe as the accesses they delimit.
        // NOTE! This is currently Windows-specific and will need to change once this feature is opened up to more scenarios.
        private const string RequestMarkerDirectory = @"\{MSBuildFileAccessRequest}\";

        private IScheduler? _scheduler;
        private IConfigCache? _configCache;

        private LockType _handlersWriteLock = new LockType();
        private Handlers[] _handlers = Array.Empty<Handlers>();
        private string? _tempDirectory;

        // Keyed on global request id
        private readonly ConcurrentDictionary<int, ManualResetEventSlim> _fileAccessCompletionWaitHandles = new();
        private readonly ConcurrentDictionary<int, NodeReportStream> _nodeReportStreams = new();

        public static IBuildComponent CreateComponent(BuildComponentType type)
        {
            ArgumentOutOfRangeException.ThrowIfNotEqual(type, BuildComponentType.FileAccessManager);
            return new FileAccessManager();
        }

        public void InitializeComponent(IBuildComponentHost host)
        {
            _scheduler = host.GetComponent(BuildComponentType.Scheduler) as IScheduler;
            _configCache = host.GetComponent(BuildComponentType.ConfigCache) as IConfigCache;
            _tempDirectory = FileUtilities.EnsureNoTrailingSlash(FileUtilities.TempFileDirectory);
        }

        public void ShutdownComponent()
        {
            _scheduler = null;
            _configCache = null;
            _tempDirectory = null;
            _fileAccessCompletionWaitHandles.Clear();
            _nodeReportStreams.Clear();
        }

        internal NodeReportStream CreateNodeReportStream(int nodeId)
        {
            NodeReportStream stream = new(this);
            _nodeReportStreams[nodeId] = stream;
            return stream;
        }

        internal void RegisterRequest(int nodeId, BuildRequest request) =>
            _nodeReportStreams[nodeId].RegisterRequest(request);

        // Reports forwarded over the node's packet channel retain their existing attribution path.
        public void ReportFileAccess(FileAccessData fileAccessData, int nodeId) =>
            ReportFileAccess(fileAccessData, GetBuildRequest(nodeId));

        private void ReportFileAccess(FileAccessData fileAccessData, BuildRequest? buildRequest)
        {
            // MSBuild's own temporary files are not project inputs. This is not the system temp directory.
            if (buildRequest is not null && (_tempDirectory is null || !fileAccessData.Path.StartsWith(_tempDirectory, FileUtilities.PathComparison)))
            {
                Handlers[] localHandlers = _handlers;
                foreach (Handlers handlers in localHandlers)
                {
                    handlers.FileAccessHander.Invoke(buildRequest, fileAccessData);
                }
            }
        }

        public void ReportProcess(ProcessData processData, int nodeId) =>
            ReportProcess(processData, GetBuildRequest(nodeId));

        private void ReportProcess(ProcessData processData, BuildRequest? buildRequest)
        {
            if (buildRequest is not null)
            {
                Handlers[] localHandlers = _handlers;
                foreach (Handlers handlers in localHandlers)
                {
                    handlers.ProcessHandler.Invoke(buildRequest, processData);
                }
            }
        }

        public HandlerRegistration RegisterHandlers(Action<BuildRequest, FileAccessData> fileAccessHandler, Action<BuildRequest, ProcessData> processHandler)
        {
            lock (_handlersWriteLock)
            {
                Handlers[] newHandlers = new Handlers[_handlers.Length + 1];
                _handlers.CopyTo(newHandlers, 0);

                Handlers addedHandlers = new(fileAccessHandler, processHandler);
                newHandlers[_handlers.Length] = addedHandlers;

                _handlers = newHandlers;

                return new HandlerRegistration(() => UnregisterHandlers(addedHandlers));
            }
        }

        private void UnregisterHandlers(Handlers handlersToRemove)
        {
            lock (_handlersWriteLock)
            {
                Handlers[] newHandlers = new Handlers[_handlers.Length - 1];
                int newHandlersIdx = 0;
                for (int handlersIdx = 0; handlersIdx < _handlers.Length; handlersIdx++)
                {
                    if (_handlers[handlersIdx] != handlersToRemove)
                    {
                        newHandlers[newHandlersIdx] = _handlers[handlersIdx];
                        newHandlersIdx++;
                    }
                }

                _handlers = newHandlers;
            }
        }

        // The [SupportedOSPlatform] attribute is a safeguard to ensure that the comment on RequestMarkerDirectory regarding being Windows-only gets addressed.
        // [SupportedOSPlatform] doesn't apply to fields, so using it here as a reasonable proxy.
        [SupportedOSPlatform("windows")]
        internal static void WriteRequestMarker(RequestMarker marker, int globalRequestId) =>
            _ = FileSystems.Default.FileExists(GetRequestMarkerPath(marker, globalRequestId));

        internal static string GetRequestMarkerPath(RequestMarker marker, int globalRequestId) =>
            $"{BuildParameters.StartupDirectory[0]}:{RequestMarkerDirectory}{(char)marker}{globalRequestId.ToString(CultureInfo.InvariantCulture)}";

        public void WaitForFileAccessReportCompletion(int globalRequestId, CancellationToken cancellationToken)
        {
            ManualResetEventSlim handle = _fileAccessCompletionWaitHandles.GetOrAdd(globalRequestId, static _ => new ManualResetEventSlim());
            if (!handle.IsSet)
            {
                handle.Wait(cancellationToken);
            }

            // Try to keep the collection clean. A request should not need to be completed twice.
            _fileAccessCompletionWaitHandles.TryRemove(globalRequestId, out _);
        }

        private BuildRequest? GetBuildRequest(int nodeId)
        {
            Assumed.True(_scheduler != null && _configCache != null, "Component has not been initialized");

            // Note: If the node isn't executing anything it may be accessing binaries required to run, eg. the MSBuild binaries
            return _scheduler!.GetExecutingRequestByNode(nodeId);
        }

        internal enum RequestMarker
        {
            Activate = 'A',
            Block = 'B',
            Complete = 'C',
        }

        internal sealed class NodeReportStream(FileAccessManager manager)
        {
            // The main node registers requests in packet send order. Only the sandbox pipe reader consumes them
            // and updates the active/suspended requests, so it never observes changes ahead of queued reports.
            private readonly ConcurrentQueue<BuildRequest> _pendingRequests = new();
            private readonly Dictionary<int, BuildRequest> _startedRequests = new();
            private BuildRequest? _activeRequest;

            internal void RegisterRequest(BuildRequest request) => _pendingRequests.Enqueue(request);

            internal void ReportFileAccess(FileAccessData fileAccessData)
            {
                string path = fileAccessData.Path;
                if (path.Length <= 3 || path[3] != '{' || path[1] != ':' ||
                    !path.AsSpan(2).StartsWith(RequestMarkerDirectory.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    manager.ReportFileAccess(fileAccessData, _activeRequest);
                    return;
                }

                int markerIndex = 2 + RequestMarkerDirectory.Length;
                if (path.Length <= markerIndex + 1 ||
                    !int.TryParse(path.Substring(markerIndex + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int requestId))
                {
                    return;
                }

                RequestMarker marker = (RequestMarker)path[markerIndex];
                switch (marker)
                {
                    case RequestMarker.Activate:
                        if (_startedRequests.TryGetValue(requestId, out BuildRequest? startedRequest))
                        {
                            _activeRequest = startedRequest;
                        }
                        else if (_pendingRequests.TryPeek(out BuildRequest? pendingRequest) && pendingRequest.GlobalRequestId == requestId)
                        {
                            _pendingRequests.TryDequeue(out _);
                            _startedRequests.Add(requestId, pendingRequest);
                            _activeRequest = pendingRequest;
                        }

                        break;

                    case RequestMarker.Block:
                    case RequestMarker.Complete:
                        if (_activeRequest?.GlobalRequestId == requestId)
                        {
                            _activeRequest = null;
                        }

                        if (marker == RequestMarker.Complete)
                        {
                            _startedRequests.Remove(requestId);
                            manager._fileAccessCompletionWaitHandles.GetOrAdd(requestId, static _ => new ManualResetEventSlim()).Set();
                        }

                        break;
                }
            }

            internal void ReportProcess(ProcessData processData) => manager.ReportProcess(processData, _activeRequest);
        }

        internal readonly struct HandlerRegistration : IDisposable
        {
            private readonly Action _unregisterAction;

            public HandlerRegistration(Action unregisterAction)
            {
                _unregisterAction = unregisterAction;
            }

            public void Dispose()
            {
                _unregisterAction();
            }
        }
    }
}
#endif
