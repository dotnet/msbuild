// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Experimental.BuildCheck;
using Microsoft.Build.Experimental.BuildCheck.Checks;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.Build.UnitTests.BackEnd;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.Logging
{
    /// <summary>
    /// Test the logging service component
    /// </summary>
    public class LoggingService_Tests
    {
        private readonly ITestOutputHelper _output;

        #region Data
        /// <summary>
        /// An already instantiated and initialized service.
        /// This is used so the host object does not need to be
        /// used in every test method.
        /// </summary>
        private LoggingService _initializedService;
        private readonly ITestOutputHelper _output;

        #endregion

        #region Setup

        /// <summary>
        /// This method is run before each test case is run.
        /// We instantiate and initialize a new logging service each time
        /// </summary>
        public LoggingService_Tests(ITestOutputHelper output)
        {
            _output = output;
            InitializeLoggingService();
        }

        #endregion

        #region Test BuildComponent Methods

        /// <summary>
        /// Verify the CreateLogger method create a LoggingService in both Synchronous mode
        /// and Asynchronous mode.
        /// </summary>
        [Fact]
        public void CreateLogger()
        {
            // Generic host which has some default properties set inside of it
            IBuildComponent logServiceComponent = (IBuildComponent)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);

            // Create a synchronous logging service and do some quick checks
            Assert.NotNull(logServiceComponent);
            LoggingService logService = (LoggingService)logServiceComponent;
            Assert.Equal(LoggerMode.Synchronous, logService.LoggingMode);
            Assert.Equal(LoggingServiceState.Instantiated, logService.ServiceState);

            // Create an asynchronous logging service
            logServiceComponent = (IBuildComponent)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            Assert.NotNull(logServiceComponent);
            logService = (LoggingService)logServiceComponent;
            Assert.Equal(LoggerMode.Asynchronous, logService.LoggingMode);
            Assert.Equal(LoggingServiceState.Instantiated, logService.ServiceState);

            // Shutdown logging thread
            logServiceComponent.InitializeComponent(new MockHost());
            logServiceComponent.ShutdownComponent();
            Assert.Equal(LoggingServiceState.Shutdown, logService.ServiceState);
        }

        /// <summary>
        /// Test the IBuildComponent method InitializeComponent, make sure the component gets the parameters it expects
        /// </summary>
        [Fact]
        public void InitializeComponent()
        {
            IBuildComponent logServiceComponent = (IBuildComponent)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);

            BuildParameters parameters = new BuildParameters();
            parameters.MaxNodeCount = 4;
            parameters.OnlyLogCriticalEvents = true;

            IBuildComponentHost loggingHost = new MockHost(parameters);

            // Make sure we are in the Instantiated state before initializing
            Assert.Equal(LoggingServiceState.Instantiated, ((LoggingService)logServiceComponent).ServiceState);

            logServiceComponent.InitializeComponent(loggingHost);

            // Make sure that the parameters in the host are set in the logging service
            LoggingService service = (LoggingService)logServiceComponent;
            Assert.Equal(LoggingServiceState.Initialized, service.ServiceState);
            Assert.Equal(4, service.MaxCPUCount);
            Assert.True(service.OnlyLogCriticalEvents);
        }

        /// <summary>
        /// Verify the correct exception is thrown when a null Component host is passed in
        /// </summary>
        [Fact]
        public void InitializeComponentNullHost()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                IBuildComponent logServiceComponent = (IBuildComponent)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
                logServiceComponent.InitializeComponent(null);
            });
        }
        /// <summary>
        /// Verify an exception is thrown if in initialized is called after the service has been shutdown
        /// </summary>
        [Fact]
        public void InitializeComponentAfterShutdown()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.ShutdownComponent();
                _initializedService.InitializeComponent(new MockHost());
            });
        }
        /// <summary>
        /// Verify the correct exceptions are thrown if the loggers crash
        /// when they are shutdown
        /// </summary>
        [Fact]
        public void ShutDownComponentExceptionsInForwardingLogger()
        {
            // Cause a logger exception in the shutdown of the logger
            string className = "Microsoft.Build.UnitTests.Logging.LoggingService_Tests+ShutdownLoggerExceptionFL";
            Type exceptionType = typeof(LoggerException);
            VerifyShutdownExceptions(null, className, exceptionType);
            Assert.Equal(LoggingServiceState.Shutdown, _initializedService.ServiceState);

            // Cause a general exception which should result in an InternalLoggerException
            className = "Microsoft.Build.UnitTests.Logging.LoggingService_Tests+ShutdownGeneralExceptionFL";
            exceptionType = typeof(InternalLoggerException);
            VerifyShutdownExceptions(null, className, exceptionType);
            Assert.Equal(LoggingServiceState.Shutdown, _initializedService.ServiceState);

            // Cause a StackOverflow exception in the shutdown of the logger
            // this kind of exception should not be caught
            className = "Microsoft.Build.UnitTests.Logging.LoggingService_Tests+ShutdownStackoverflowExceptionFL";
            exceptionType = typeof(StackOverflowException);
            VerifyShutdownExceptions(null, className, exceptionType);

            Assert.Equal(LoggingServiceState.Shutdown, _initializedService.ServiceState);
        }

        /// <summary>
        /// Verify the correct exceptions are thrown when ILoggers
        /// throw exceptions during shutdown
        /// </summary>
        [Fact]
        public void ShutDownComponentExceptionsInLogger()
        {
            LoggerThrowException logger = new LoggerThrowException(true, false, new LoggerException("Hello"));
            VerifyShutdownExceptions(logger, null, typeof(LoggerException));

            logger = new LoggerThrowException(true, false, new Exception("boo"));
            VerifyShutdownExceptions(logger, null, typeof(InternalLoggerException));

            logger = new LoggerThrowException(true, false, new StackOverflowException());
            VerifyShutdownExceptions(logger, null, typeof(StackOverflowException));

            Assert.Equal(LoggingServiceState.Shutdown, _initializedService.ServiceState);
        }

        /// <summary>
        /// Make sure an exception is thrown if shutdown is called
        /// more than once
        /// </summary>
        [Fact]
        public void DoubleShutdown()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.ShutdownComponent();
                _initializedService.ShutdownComponent();
            });
        }
        #endregion

        #region RegisterLogger
        /// <summary>
        /// Verify we get an exception when a null logger is passed in
        /// </summary>
        [Fact]
        public void NullLogger()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.RegisterLogger(null);
            });
        }
        /// <summary>
        /// Verify we get an exception when we try and register a logger
        /// and the system has already shutdown
        /// </summary>
        [Fact]
        public void RegisterLoggerServiceShutdown()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.ShutdownComponent();
                RegularILogger regularILogger = new RegularILogger();
                _initializedService.RegisterLogger(regularILogger);
            });
        }
        /// <summary>
        /// Verify a logger exception when initializing a logger is rethrown
        /// as a logger exception
        /// </summary>
        [Fact]
        public void LoggerExceptionInInitialize()
        {
            Assert.Throws<LoggerException>(() =>
            {
                LoggerThrowException exceptionLogger = new LoggerThrowException(false, true, new LoggerException());
                _initializedService.RegisterLogger(exceptionLogger);
            });
        }
        /// <summary>
        /// Verify a general exception when initializing a logger is wrapped
        /// as a InternalLogger exception
        /// </summary>
        [Fact]
        public void GeneralExceptionInInitialize()
        {
            Assert.Throws<InternalLoggerException>(() =>
            {
                LoggerThrowException exceptionLogger = new LoggerThrowException(false, true, new Exception());
                _initializedService.RegisterLogger(exceptionLogger);
            });
        }

        /// <summary>
        /// Verify a critical exception is not wrapped
        /// </summary>
        [Fact]
        public void ILoggerExceptionInInitialize()
        {
            Assert.Throws<StackOverflowException>(() =>
            {
                LoggerThrowException exceptionLogger = new LoggerThrowException(false, true, new StackOverflowException());
                _initializedService.RegisterLogger(exceptionLogger);
            });
        }

        /// <summary>
        /// Register an good Logger and verify it was registered.
        /// </summary>
        [Fact]
        public void RegisterILoggerAndINodeLoggerGood()
        {
            ConsoleLogger consoleLogger = new ConsoleLogger();
            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterLogger(consoleLogger));
            Assert.True(_initializedService.RegisterLogger(regularILogger));
            Assert.NotNull(_initializedService.RegisteredLoggerTypeNames);

            // Should have 2 central loggers and 1 forwarding logger
            Assert.Equal(3, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.BackEnd.Logging.CentralForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.Logging.ConsoleLogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 1 event sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.RegisteredSinkNames);
        }

        /// <summary>
        /// Try and register the same logger multiple times
        /// </summary>
        [Fact]
        public void RegisterDuplicateLogger()
        {
            ConsoleLogger consoleLogger = new ConsoleLogger();
            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterLogger(consoleLogger));
            Assert.False(_initializedService.RegisterLogger(consoleLogger));
            Assert.True(_initializedService.RegisterLogger(regularILogger));
            Assert.False(_initializedService.RegisterLogger(regularILogger));
            Assert.NotNull(_initializedService.RegisteredLoggerTypeNames);

            Assert.Equal(3, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.BackEnd.Logging.CentralForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.Logging.ConsoleLogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 1 event sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.RegisteredSinkNames);
        }

        #endregion

        #region RegisterDistributedLogger
        /// <summary>
        /// Verify we get an exception when a null logger forwarding logger is passed in
        /// </summary>
        [Fact]
        public void NullForwardingLogger()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.RegisterDistributedLogger(null, null);
            });
        }
        /// <summary>
        /// Verify we get an exception when we try and register a distributed logger
        /// and the system has already shutdown
        /// </summary>
        [Fact]
        public void RegisterDistributedLoggerServiceShutdown()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.ShutdownComponent();
                string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
                LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);
                _initializedService.RegisterDistributedLogger(null, description);
            });
        }
        /// <summary>
        /// Register both a good central logger and a good forwarding logger
        /// </summary>
        [Fact]
        public void RegisterGoodDistributedAndCentralLogger()
        {
            string configurableClassName = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            string distributedClassName = "Microsoft.Build.Logging.DistributedFileLogger";
            LoggerDescription configurableDescription = CreateLoggerDescription(configurableClassName, typeof(ProjectCollection).Assembly.FullName, true);
            LoggerDescription distributedDescription = CreateLoggerDescription(distributedClassName, typeof(ProjectCollection).Assembly.FullName, true);

            DistributedFileLogger fileLogger = new DistributedFileLogger();
            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterDistributedLogger(regularILogger, configurableDescription));
            Assert.True(_initializedService.RegisterDistributedLogger(null, distributedDescription));
            Assert.NotNull(_initializedService.RegisteredLoggerTypeNames);

            // Should have 2 central loggers and 2 forwarding logger
            Assert.Equal(4, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.Logging.ConfigurableForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.Logging.DistributedFileLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.BackEnd.Logging.NullCentralLogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 2 event sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Equal(2, _initializedService.RegisteredSinkNames.Count);
            Assert.Equal(2, _initializedService.LoggerDescriptions.Count);
        }

        /// <summary>
        /// Have a one forwarding logger which forwards build started and finished and have one which does not and a regular logger. Expect the central loggers to all get
        /// one build started and one build finished event only.
        /// </summary>
        [Fact]
        public void RegisterGoodDistributedAndCentralLoggerTestBuildStartedFinished()
        {
            string configurableClassNameA = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            string configurableClassNameB = "Microsoft.Build.Logging.ConfigurableForwardingLogger";

            LoggerDescription configurableDescriptionA = CreateLoggerDescription(configurableClassNameA, typeof(ProjectCollection).Assembly.FullName, true);
            LoggerDescription configurableDescriptionB = CreateLoggerDescription(configurableClassNameB, typeof(ProjectCollection).Assembly.FullName, true);

            RegularILogger regularILoggerA = new RegularILogger();
            RegularILogger regularILoggerB = new RegularILogger();
            RegularILogger regularILoggerC = new RegularILogger();
            Assert.True(_initializedService.RegisterDistributedLogger(regularILoggerA, configurableDescriptionA));
            Assert.True(_initializedService.RegisterDistributedLogger(regularILoggerB, configurableDescriptionB));
            Assert.True(_initializedService.RegisterLogger(regularILoggerC));
            Assert.NotNull(_initializedService.RegisteredLoggerTypeNames);

            _initializedService.LogBuildStarted();
            Assert.Equal(1, regularILoggerA.BuildStartedCount);
            Assert.Equal(1, regularILoggerB.BuildStartedCount);
            Assert.Equal(1, regularILoggerC.BuildStartedCount);

            _initializedService.LogBuildFinished(true);
            Assert.Equal(1, regularILoggerA.BuildFinishedCount);
            Assert.Equal(1, regularILoggerB.BuildFinishedCount);
            Assert.Equal(1, regularILoggerC.BuildFinishedCount);

            // Make sure if we call build started again we only get one other build started event.
            _initializedService.LogBuildStarted();
            Assert.Equal(2, regularILoggerA.BuildStartedCount);
            Assert.Equal(2, regularILoggerB.BuildStartedCount);
            Assert.Equal(2, regularILoggerC.BuildStartedCount);

            // Make sure if we call build finished again we only get one other build finished event.
            _initializedService.LogBuildFinished(true);
            Assert.Equal(2, regularILoggerA.BuildFinishedCount);
            Assert.Equal(2, regularILoggerB.BuildFinishedCount);
            Assert.Equal(2, regularILoggerC.BuildFinishedCount);
        }

        /// <summary>
        /// Try and register a duplicate central logger
        /// </summary>
        [Fact]
        public void RegisterDuplicateCentralLogger()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);

            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterDistributedLogger(regularILogger, description));
            Assert.False(_initializedService.RegisterDistributedLogger(regularILogger, description));

            // Should have 2 central loggers and 1 forwarding logger
            Assert.Equal(2, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.Logging.ConfigurableForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 1 sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.LoggerDescriptions);
        }

        /// <summary>
        /// Try and register a duplicate Forwarding logger
        /// </summary>
        [Fact]
        public void RegisterDuplicateForwardingLoggerLogger()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);

            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterDistributedLogger(regularILogger, description));
            Assert.True(_initializedService.RegisterDistributedLogger(null, description));
            Assert.Equal(4, _initializedService.RegisteredLoggerTypeNames.Count);

            // Verify there are two versions in the type names, one for each description
            int countForwardingLogger = 0;
            foreach (string loggerName in _initializedService.RegisteredLoggerTypeNames)
            {
                if (String.Equals("Microsoft.Build.Logging.ConfigurableForwardingLogger", loggerName, StringComparison.OrdinalIgnoreCase))
                {
                    countForwardingLogger++;
                }
            }

            Assert.Equal(2, countForwardingLogger);
            Assert.Contains("Microsoft.Build.BackEnd.Logging.NullCentralLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 2 sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Equal(2, _initializedService.RegisteredSinkNames.Count);
            Assert.Equal(2, _initializedService.LoggerDescriptions.Count);
        }

        #endregion

        #region RegisterLoggerDescriptions
        /// <summary>
        /// Verify we get an exception when a null description collection is passed in
        /// </summary>
        [Fact]
        public void NullDescriptionCollection()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.InitializeNodeLoggers(null, new EventSourceSink(), 3);
            });
        }
        /// <summary>
        /// Verify we get an exception when an empty description collection is passed in
        /// </summary>
        [Fact]
        public void EmptyDescriptionCollection()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                _initializedService.InitializeNodeLoggers(new List<LoggerDescription>(), new EventSourceSink(), 3);
            });
        }
        /// <summary>
        /// Verify we get an exception when we try and register a description and the component has already shutdown
        /// </summary>
        [Fact]
        public void NullForwardingLoggerSink()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
                LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);
                _initializedService.ShutdownComponent();
                List<LoggerDescription> tempList = new List<LoggerDescription>();
                tempList.Add(description);
                _initializedService.InitializeNodeLoggers(tempList, new EventSourceSink(), 2);
            });
        }
        /// <summary>
        /// Register both a good central logger and a good forwarding logger
        /// </summary>
        [Fact]
        public void RegisterGoodDiscriptions()
        {
            string configurableClassName = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            string distributedClassName = "Microsoft.Build.BackEnd.Logging.CentralForwardingLogger";
            EventSourceSink sink = new EventSourceSink();
            EventSourceSink sink2 = new EventSourceSink();
            List<LoggerDescription> loggerDescriptions = new List<LoggerDescription>();
            loggerDescriptions.Add(CreateLoggerDescription(configurableClassName, typeof(ProjectCollection).Assembly.FullName, true));
            loggerDescriptions.Add(CreateLoggerDescription(distributedClassName, typeof(ProjectCollection).Assembly.FullName, true));

            // Register some descriptions with a sink
            _initializedService.InitializeNodeLoggers(loggerDescriptions, sink, 1);

            // Register the same descriptions with another sink (so we can see that another sink was added)
            _initializedService.InitializeNodeLoggers(loggerDescriptions, sink2, 1);

            // Register the descriptions again with the same sink so we can verify that another sink was not created
            _initializedService.InitializeNodeLoggers(loggerDescriptions, sink, 1);

            Assert.NotNull(_initializedService.RegisteredLoggerTypeNames);

            // Should have 6 forwarding logger. three of each type
            Assert.Equal(6, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.Logging.ConfigurableForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.BackEnd.Logging.CentralForwardingLogger", _initializedService.RegisteredLoggerTypeNames);

            int countForwardingLogger = 0;
            foreach (string loggerName in _initializedService.RegisteredLoggerTypeNames)
            {
                if (String.Equals("Microsoft.Build.Logging.ConfigurableForwardingLogger", loggerName, StringComparison.OrdinalIgnoreCase))
                {
                    countForwardingLogger++;
                }
            }

            // Should be 3, one for each call to RegisterLoggerDescriptions
            Assert.Equal(3, countForwardingLogger);

            countForwardingLogger = 0;
            foreach (string loggerName in _initializedService.RegisteredLoggerTypeNames)
            {
                if (String.Equals("Microsoft.Build.BackEnd.Logging.CentralForwardingLogger", loggerName, StringComparison.OrdinalIgnoreCase))
                {
                    countForwardingLogger++;
                }
            }

            // Should be 3, one for each call to RegisterLoggerDescriptions
            Assert.Equal(3, countForwardingLogger);

            // Should have 2 event sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Equal(2, _initializedService.RegisteredSinkNames.Count);

            // There should not be any (this method is to be called on a child node)
            Assert.Empty(_initializedService.LoggerDescriptions);
        }

        /// <summary>
        /// Try and register a duplicate central logger
        /// </summary>
        [Fact]
        public void RegisterDuplicateDistributedCentralLogger()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);

            RegularILogger regularILogger = new RegularILogger();
            Assert.True(_initializedService.RegisterDistributedLogger(regularILogger, description));
            Assert.False(_initializedService.RegisterDistributedLogger(regularILogger, description));

            // Should have 2 central loggers and 1 forwarding logger
            Assert.Equal(2, _initializedService.RegisteredLoggerTypeNames.Count);
            Assert.Contains("Microsoft.Build.Logging.ConfigurableForwardingLogger", _initializedService.RegisteredLoggerTypeNames);
            Assert.Contains("Microsoft.Build.UnitTests.Logging.LoggingService_Tests+RegularILogger", _initializedService.RegisteredLoggerTypeNames);

            // Should have 1 sink
            Assert.NotNull(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.RegisteredSinkNames);
            Assert.Single(_initializedService.LoggerDescriptions);
        }

        [Fact]
        public void RegisterDistributedLogger_WhenCentralLoggerAlreadyWrappedInReusableLogger_ForwardingLoggerIsRegistered()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";
            LoggerDescription description = CreateLoggerDescription(className, typeof(ProjectCollection).Assembly.FullName, true);

            RegularILogger centralLogger = new RegularILogger();
            ReusableLogger reusableWrapper = new ReusableLogger(centralLogger);
            _initializedService.RegisterLogger(reusableWrapper);

            bool result = _initializedService.RegisterDistributedLogger(centralLogger, description);

            result.ShouldBeTrue("RegisterDistributedLogger should return true when the central logger is already registered only as a ReusableLogger wrapper, not as a direct registration.");

            _initializedService.LoggerDescriptions.ShouldNotBeEmpty("The forwarding logger description must be present so it is propagated to out-of-proc nodes.");
            _initializedService.RegisteredLoggerTypeNames.ShouldContain(
                "Microsoft.Build.Logging.ConfigurableForwardingLogger",
                "The forwarding logger must have been initialized.");
        }

        [Fact]
        public void RegisterDistributedLogger_WhenCentralLoggerAlreadyWrapped_HonorsForwardingLoggerFiltering()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";

            LoggerDescription description = new LoggerDescription(
                className,
                typeof(ProjectCollection).Assembly.FullName,
                null,
                "ErrorEvent",
                LoggerVerbosity.Diagnostic);

            RegularILogger centralLogger = new RegularILogger();
            ReusableLogger reusableWrapper = new ReusableLogger(centralLogger);
            _initializedService.RegisterLogger(reusableWrapper);

            _initializedService.RegisterDistributedLogger(centralLogger, description).ShouldBeTrue();

            BuildEventContext context = new BuildEventContext(1, 2, BuildEventContext.InvalidProjectContextId, BuildEventContext.InvalidProjectContextId, 5, 6);

            BuildMessageEventArgs messageArgs = new("message text", null, "sender", MessageImportance.High)
            {
                BuildEventContext = context,
            };
            BuildErrorEventArgs errorArgs = new("subcategory", "ERR001", "file", 0, 0, 0, 0, "error message", null, "sender")
            {
                BuildEventContext = context,
            };

            _initializedService.LogBuildEvent(messageArgs);
            _initializedService.LogBuildEvent(errorArgs);

            centralLogger.ErrorCount.ShouldBe(1, "The central logger should receive the forwarded error exactly once (no duplicate delivery).");
            centralLogger.MessageCount.ShouldBe(0, "The central logger must not receive events the forwarding logger filtered out.");
        }

        [Fact]
        public void RegisterDistributedLogger_DuplicateCentralViaReusableWrapper_SecondRegistrationRejected()
        {
            string className = "Microsoft.Build.Logging.ConfigurableForwardingLogger";

            LoggerDescription firstForwarder = new LoggerDescription(
                className, typeof(ProjectCollection).Assembly.FullName, null, "ErrorEvent", LoggerVerbosity.Diagnostic);
            LoggerDescription secondForwarder = new LoggerDescription(
                className, typeof(ProjectCollection).Assembly.FullName, null, "ErrorEvent", LoggerVerbosity.Diagnostic);

            RegularILogger centralLogger = new RegularILogger();
            ReusableLogger reusableWrapper = new ReusableLogger(centralLogger);
            _initializedService.RegisterLogger(reusableWrapper);

            _initializedService.RegisterDistributedLogger(centralLogger, firstForwarder).ShouldBeTrue();

            _initializedService.RegisterDistributedLogger(centralLogger, secondForwarder).ShouldBeFalse(
                "A central logger already backing a distributed registration must not be registered again, even when reached through a ReusableLogger wrapper.");

            BuildEventContext context = new BuildEventContext(1, 2, BuildEventContext.InvalidProjectContextId, BuildEventContext.InvalidProjectContextId, 5, 6);
            BuildErrorEventArgs errorArgs = new("subcategory", "ERR001", "file", 0, 0, 0, 0, "error message", null, "sender")
            {
                BuildEventContext = context,
            };

            _initializedService.LogBuildEvent(errorArgs);

            centralLogger.ErrorCount.ShouldBe(1, "The first forwarding logger's sink must still deliver the forwarded error to the central logger exactly once; it must not have been orphaned by the rejected second registration.");
        }
        #endregion

        #region Test Properties
        /// <summary>
        /// Verify the getters and setters for the properties work.
        /// </summary>
        [Fact]
        public void Properties()
        {
            // Test OnlyLogCriticalEvents
            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            Assert.False(loggingService.OnlyLogCriticalEvents); // "Expected only log critical events to be false"
            loggingService.OnlyLogCriticalEvents = true;
            Assert.True(loggingService.OnlyLogCriticalEvents); // "Expected only log critical events to be true"

            // Test LoggingMode
            Assert.Equal(LoggerMode.Synchronous, loggingService.LoggingMode); // "Expected Logging mode to be Synchronous"

            // Test LoggerDescriptions
            Assert.Empty(loggingService.LoggerDescriptions); // "Expected LoggerDescriptions to be empty"

            // Test Number of InitialNodes
            Assert.Equal(1, loggingService.MaxCPUCount);
            loggingService.MaxCPUCount = 5;
            Assert.Equal(5, loggingService.MaxCPUCount);

            // Test MinimumRequiredMessageImportance
            Assert.Equal(MessageImportance.Low, loggingService.MinimumRequiredMessageImportance);
            loggingService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Normal));
            Assert.Equal(MessageImportance.Normal, loggingService.MinimumRequiredMessageImportance);
        }

        #endregion

        #region PacketHandling Tests
        /// <summary>
        /// Verify how a null packet is handled. There should be an InternalErrorException thrown
        /// </summary>
        [Fact]
        public void NullPacketReceived()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
                loggingService.PacketReceived(1, null);
            });
        }
        /// <summary>
        /// Verify when a non logging packet is received.
        /// An invalid operation should be thrown
        /// </summary>
        [Fact]
        public void NonLoggingPacketPacketReceived()
        {
            Assert.Throws<InternalErrorException>(() =>
            {
                LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
                NonLoggingPacket packet = new NonLoggingPacket();
                loggingService.PacketReceived(1, packet);
            });
        }
        /// <summary>
        /// Verify when a logging packet is received the build event is
        /// properly passed to ProcessLoggingEvent
        /// An invalid operation should be thrown
        /// </summary>
        [Fact]
        public void LoggingPacketReceived()
        {
            LoggingServicesLogMethod_Tests.ProcessBuildEventHelper loggingService = (LoggingServicesLogMethod_Tests.ProcessBuildEventHelper)LoggingServicesLogMethod_Tests.ProcessBuildEventHelper.CreateLoggingService(LoggerMode.Synchronous, 1);
            BuildMessageEventArgs messageEvent = new BuildMessageEventArgs("MyMessage", "HelpKeyword", "Sender", MessageImportance.High);
            LogMessagePacket packet = new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(1, messageEvent));
            loggingService.PacketReceived(1, packet);

            BuildMessageEventArgs messageEventFromPacket = loggingService.ProcessedBuildEvent as BuildMessageEventArgs;
            Assert.NotNull(messageEventFromPacket);
            Assert.Equal(messageEventFromPacket, messageEvent); // "Expected messages to match"
        }

        #endregion

        #region WarningsAsErrors Tests

        private static readonly BuildWarningEventArgs BuildWarningEventForTreatAsErrorOrMessageTests = new BuildWarningEventArgs("subcategory", "C94A41A90FFB4EF592BF98BA59BEE8AF", "file", 1, 2, 3, 4, "message", "helpKeyword", "senderName");

        /// <summary>
        /// Verifies that a warning is logged as an error when it's warning code specified.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsErrorWhenSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsErrors = new HashSet<string>
            {
                "123",
                BuildWarningEventForTreatAsErrorOrMessageTests.Code,
                "ABC",
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsErrors);

            BuildErrorEventArgs actualBuildEvent = logger.Errors.ShouldHaveSingleItem();

            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Code, actualBuildEvent.Code);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.File, actualBuildEvent.File);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ProjectFile, actualBuildEvent.ProjectFile);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Subcategory, actualBuildEvent.Subcategory);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.HelpKeyword, actualBuildEvent.HelpKeyword);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Message, actualBuildEvent.Message);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.SenderName, actualBuildEvent.SenderName);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ColumnNumber, actualBuildEvent.ColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndColumnNumber, actualBuildEvent.EndColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndLineNumber, actualBuildEvent.EndLineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.LineNumber, actualBuildEvent.LineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.BuildEventContext, actualBuildEvent.BuildEventContext);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Timestamp, actualBuildEvent.Timestamp);
        }

        /// <summary>
        /// Verifies that a warning is not treated as an error when other warning codes are specified.
        /// </summary>
        [Fact]
        public void NotTreatWarningsAsErrorWhenNotSpecified()
        {
            HashSet<string> warningsAsErrors = new HashSet<string>
            {
                "123",
                "ABC",
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, warningsAsErrors: warningsAsErrors);

            var actualEvent = logger.Warnings.ShouldHaveSingleItem();

            actualEvent.ShouldBe(BuildWarningEventForTreatAsErrorOrMessageTests);
        }

        /// <summary>
        /// Verifies that a warning is not treated as an error when other warning codes are specified.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsErrorWhenAllSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsErrors = new HashSet<string>();

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsErrors);

            logger.Errors.ShouldHaveSingleItem();
        }

        [Fact]
        public void VerifyWarningsPromotedToErrorsAreCounted()
        {
            ILoggingService ls = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            ls.WarningsAsErrors = new HashSet<string>();
            ls.WarningsAsErrors.Add("FOR123");
            BuildWarningEventArgs warningArgs = new("abc", "FOR123", "", 0, 0, 0, 0, "warning message", "keyword", "sender");
            warningArgs.BuildEventContext = new BuildEventContext(1, 2, BuildEventContext.InvalidProjectContextId, BuildEventContext.InvalidProjectContextId, 5, 6);
            ls.LogBuildEvent(warningArgs);
            ls.HasBuildSubmissionLoggedErrors(1).ShouldBeTrue();
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        [InlineData(false, null)]
        [InlineData(true, null)]
        public void BuildCheckErrorsAreCountedBeforeDispatch(bool fromNodePacket, int? submissionId)
        {
            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.InitializeComponent(new MockHost());

            MockLogger logger = new(_output);
            BuildMessageEventArgs trigger = new("Run BuildCheck", null, null, MessageImportance.High);
            BuildCheckResultError error = new(BuildCheckResult.Create(
                CopyAlwaysCheck.SupportedRule, ElementLocation.Empty, "Check.proj", "None", "input.txt"))
            {
                BuildEventContext = submissionId.HasValue
                    ? new BuildEventContext(submissionId.Value, 1, BuildEventContext.InvalidProjectInstanceId,
                        BuildEventContext.InvalidProjectContextId, BuildEventContext.InvalidTargetId, BuildEventContext.InvalidTaskId)
                    : null,
            };
            bool countedBeforeDispatch = false;
            bool deliveredInline = false;

            logger.AdditionalHandlers.Add((_, e) =>
            {
                if (ReferenceEquals(e, trigger))
                {
                    // Like the BuildCheck connector, emit an error while the logging thread is delivering another event.
                    // It cannot dequeue the error until this callback returns.
                    if (fromNodePacket)
                    {
                        int sinkId = loggingService.LoggerDescriptions.Single().LoggerId;
                        loggingService.PacketReceived(2, new LogMessagePacket(new KeyValuePair<int, BuildEventArgs>(sinkId, error)));
                    }
                    else
                    {
                        loggingService.LogBuildEvent(error);
                    }

                    countedBeforeDispatch = loggingService.HasBuildSubmissionLoggedErrors(submissionId ?? BuildEventContext.InvalidSubmissionId);
                    deliveredInline = logger.Errors.Count != 0;
                }
            });

            loggingService.RegisterLogger(logger);
            loggingService.LogBuildEvent(trigger);
            loggingService.WaitForLoggingToProcessEvents();
            loggingService.ShutdownComponent();

            logger.Errors.ShouldHaveSingleItem().ShouldBeSameAs(error);
            countedBeforeDispatch.ShouldBeTrue("submission completion must see errors emitted by BuildCheck even while they are still queued");
            deliveredInline.ShouldBeFalse("error accounting must not make logger callbacks reentrant");
            loggingService.HasBuildSubmissionLoggedErrors(2).ShouldBeFalse();
        }

        /// <summary>
        /// Verifies that a warning is logged as a low importance message when it's warning code is specified.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsMessagesWhenSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsMessages = new HashSet<string>
            {
                "FOO",
                BuildWarningEventForTreatAsErrorOrMessageTests.Code,
                "BAR",
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsMessages: warningsAsMessages);

            BuildMessageEventArgs actualBuildEvent = logger.BuildMessageEvents.ShouldHaveSingleItem();

            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.BuildEventContext, actualBuildEvent.BuildEventContext);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Code, actualBuildEvent.Code);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ColumnNumber, actualBuildEvent.ColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndColumnNumber, actualBuildEvent.EndColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndLineNumber, actualBuildEvent.EndLineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.File, actualBuildEvent.File);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.HelpKeyword, actualBuildEvent.HelpKeyword);
            Assert.Equal(MessageImportance.Low, actualBuildEvent.Importance);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.LineNumber, actualBuildEvent.LineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Message, actualBuildEvent.Message);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ProjectFile, actualBuildEvent.ProjectFile);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.SenderName, actualBuildEvent.SenderName);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Subcategory, actualBuildEvent.Subcategory);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Timestamp, actualBuildEvent.Timestamp);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StructuredConflictWarningTransformationUsesCurrentUICulture(bool treatAsError)
        {
            CultureInfo originalUICulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
                AssemblyConflictWarningEventArgs warning = AssemblyConflictLogger_Tests.CreateEvents().Item2;
                var warnings = new HashSet<string> { warning.Code };

                MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(
                    warning,
                    warningsAsErrors: treatAsError ? warnings : null,
                    warningsAsMessages: treatAsError ? null : warnings);

                BuildEventArgs transformedEvent = treatAsError
                    ? logger.Errors.ShouldHaveSingleItem()
                    : logger.BuildMessageEvents.ShouldHaveSingleItem();
                transformedEvent.Message.ShouldStartWith("détection de conflits non résolus");
                warning.IsMessageMaterialized.ShouldBeFalse();
            }
            finally
            {
                CultureInfo.CurrentUICulture = originalUICulture;
            }
        }

        /// <summary>
        /// Verifies that a warning is not treated as a low importance message when other warning codes are specified.
        /// </summary>
        [Fact]
        public void NotTreatWarningsAsMessagesWhenNotSpecified()
        {
            HashSet<string> warningsAsMessages = new HashSet<string>
            {
                "FOO",
                "BAR",
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, warningsAsMessages: warningsAsMessages);

            logger.Warnings.ShouldHaveSingleItem();
        }

        /// <summary>
        /// Verifies that warnings are treated as an error for a particular project when codes are specified.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsErrorByProjectWhenSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsErrorsForProject = new HashSet<string>
            {
                "123",
                BuildWarningEventForTreatAsErrorOrMessageTests.Code,
                "ABC"
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsErrorsForProject: warningsAsErrorsForProject);

            BuildErrorEventArgs actualBuildEvent = logger.Errors.ShouldHaveSingleItem();

            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Code, actualBuildEvent.Code);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.File, actualBuildEvent.File);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ProjectFile, actualBuildEvent.ProjectFile);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Subcategory, actualBuildEvent.Subcategory);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.HelpKeyword, actualBuildEvent.HelpKeyword);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Message, actualBuildEvent.Message);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.SenderName, actualBuildEvent.SenderName);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ColumnNumber, actualBuildEvent.ColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndColumnNumber, actualBuildEvent.EndColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndLineNumber, actualBuildEvent.EndLineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.LineNumber, actualBuildEvent.LineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.BuildEventContext, actualBuildEvent.BuildEventContext);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Timestamp, actualBuildEvent.Timestamp);
        }

        /// <summary>
        /// Verifies that all warnings are treated as errors for a particular project.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsErrorByProjectWhenAllSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsErrorsForProject = new HashSet<string>();

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsErrorsForProject: warningsAsErrorsForProject);

            logger.Errors.ShouldHaveSingleItem();
        }

        /// <summary>
        /// Verifies that warnings are treated as messages for a particular project.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(1, 1)]
        [InlineData(1, 2)]
        public void TreatWarningsAsMessagesByProjectWhenSpecified(int loggerMode, int nodeId)
        {
            HashSet<string> warningsAsMessagesForProject = new HashSet<string>
            {
                "123",
                BuildWarningEventForTreatAsErrorOrMessageTests.Code,
                "ABC"
            };

            MockLogger logger = GetLoggedEventsWithWarningsAsErrorsOrMessages(BuildWarningEventForTreatAsErrorOrMessageTests, (LoggerMode)loggerMode, nodeId, warningsAsMessagesForProject: warningsAsMessagesForProject);

            BuildMessageEventArgs actualBuildEvent = logger.BuildMessageEvents.ShouldHaveSingleItem();

            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.BuildEventContext, actualBuildEvent.BuildEventContext);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Code, actualBuildEvent.Code);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ColumnNumber, actualBuildEvent.ColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndColumnNumber, actualBuildEvent.EndColumnNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.EndLineNumber, actualBuildEvent.EndLineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.File, actualBuildEvent.File);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.HelpKeyword, actualBuildEvent.HelpKeyword);
            Assert.Equal(MessageImportance.Low, actualBuildEvent.Importance);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.LineNumber, actualBuildEvent.LineNumber);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Message, actualBuildEvent.Message);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.ProjectFile, actualBuildEvent.ProjectFile);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.SenderName, actualBuildEvent.SenderName);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Subcategory, actualBuildEvent.Subcategory);
            Assert.Equal(BuildWarningEventForTreatAsErrorOrMessageTests.Timestamp, actualBuildEvent.Timestamp);
        }

        private MockLogger GetLoggedEventsWithWarningsAsErrorsOrMessages(
            BuildEventArgs buildEvent,
            LoggerMode loggerMode = LoggerMode.Synchronous,
            int nodeId = 1,
            ISet<string> warningsAsErrors = null,
            ISet<string> warningsAsMessages = null,
            ISet<string> warningsAsErrorsForProject = null,
            ISet<string> warningsAsMessagesForProject = null)
        {
            IBuildComponentHost host = new MockHost();

            BuildEventContext buildEventContext = new BuildEventContext(
                submissionId: 0,
                nodeId: 1,
                projectInstanceId: 2,
                projectContextId: -1,
                targetId: -1,
                taskId: -1);

            BuildRequestData buildRequestData = new BuildRequestData("projectFile", new Dictionary<string, string>(), "Current", new[] { "Build" }, null);

            ConfigCache configCache = host.GetComponent(BuildComponentType.ConfigCache) as ConfigCache;

            configCache.AddConfiguration(new BuildRequestConfiguration(buildEventContext.ProjectInstanceId, buildRequestData, buildRequestData.ExplicitlySpecifiedToolsVersion));

            MockLogger logger = new MockLogger();

            ILoggingService loggingService = LoggingService.CreateLoggingService(loggerMode, nodeId);

            ((IBuildComponent)loggingService).InitializeComponent(host);

            loggingService.RegisterLogger(logger);

            BuildEventContext projectStarted = loggingService.LogProjectStarted(buildEventContext, 0, buildEventContext.ProjectInstanceId, BuildEventContext.Invalid, "projectFile", "Build", Enumerable.Empty<DictionaryEntry>(), Enumerable.Empty<DictionaryEntry>());

            if (warningsAsErrorsForProject != null)
            {
                loggingService.AddWarningsAsErrors(projectStarted, warningsAsErrorsForProject);
            }

            if (warningsAsMessagesForProject != null)
            {
                loggingService.AddWarningsAsMessages(projectStarted, warningsAsMessagesForProject);
            }

            loggingService.WarningsAsErrors = warningsAsErrors;
            loggingService.WarningsAsMessages = warningsAsMessages;

            buildEvent.BuildEventContext = projectStarted;

            bool shouldTreatWarningAsError = buildEvent is BuildWarningEventArgs warning
                && loggingService.ShouldTreatWarningAsError(projectStarted, warning.Code);
            loggingService.LogBuildEvent(buildEvent);

            loggingService.LogProjectFinished(projectStarted, "projectFile", true);

            while (logger.ProjectFinishedEvents.Count == 0)
            {
                Thread.Sleep(100);
            }

            ((IBuildComponent)loggingService).ShutdownComponent();

            logger.Errors.Count.ShouldBe(shouldTreatWarningAsError ? 1 : 0);
            return logger;
        }

        #endregion

        #region MinimumRequiredMessageImportance Tests

        [Fact]
        public void ImportanceReflectsConsoleLoggerVerbosity()
        {
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Quiet));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.High - 1);
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Minimal));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.High);
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Normal));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Normal);
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Detailed));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Diagnostic));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
        }

        [Fact]
        public void ImportanceReflectsConfigurableForwardingLoggerVerbosity()
        {
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Quiet));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.High - 1);
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Minimal));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.High);
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Normal));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Normal);
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Detailed));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Diagnostic));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
        }

        [Fact]
        public void ImportanceReflectsCentralForwardingLoggerVerbosity()
        {
            MockHost mockHost = new MockHost();
            ILoggingService node1LoggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            ((IBuildComponent)node1LoggingService).InitializeComponent(mockHost);
            ILoggingService node2LoggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 2);
            ((IBuildComponent)node2LoggingService).InitializeComponent(mockHost);

            // CentralForwardingLogger is always registered in in-proc nodes and it does not affect minimum importance.
            node1LoggingService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Minimal));
            node1LoggingService.RegisterLogger(new CentralForwardingLogger());
            node1LoggingService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.High);

            // CentralForwardingLogger in out-of-proc nodes means that we are forwarding everything and the minimum importance
            // is Low regardless of what other loggers are registered.
            node2LoggingService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Minimal));
            node2LoggingService.RegisterLogger(new CentralForwardingLogger());
            node2LoggingService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
            // Register another ConsoleLogger and verify that minimum importance hasn't changed.
            node2LoggingService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Minimal));
            node2LoggingService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
        }

        [Fact]
        public void ImportanceReflectsUnknownLoggerVerbosity()
        {
            // Minimum message importance is Low (i.e. we're logging everything) even when all registered loggers have
            // Normal verbosity if at least of one them is not on our allowlist.
            _initializedService.RegisterLogger(new ConsoleLogger(LoggerVerbosity.Normal));
            _initializedService.RegisterLogger(new MockLogger() { Verbosity = LoggerVerbosity.Normal });
            _initializedService.RegisterLogger(CreateConfigurableForwardingLogger(LoggerVerbosity.Normal));
            _initializedService.MinimumRequiredMessageImportance.ShouldBe(MessageImportance.Low);
        }
        #endregion

        #region Asynchronous Logging Tests

        [Fact]
        public void AsynchronousLoggingCoalescesUntilBatchThresholdOrDrain()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            using ManualResetEventSlim eventProcessed = new(false);
            TimeSpan timeout = TimeSpan.FromSeconds(10);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.LoggingEventNotificationDelay = Timeout.Infinite;
            loggingService.InitializeComponent(new MockHost());
            MockLogger logger = new(_output);
            logger.AdditionalHandlers.Add((_, _) => eventProcessed.Set());
            loggingService.RegisterLogger(logger);
            Exception loggingException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingException, ex, null);

            try
            {
                SpinWait.SpinUntil(() => loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                for (int i = 0; i < 63; i++)
                {
                    loggingService.ProcessLoggingEvent(new BuildMessageEventArgs($"{i}", null, null, MessageImportance.High));
                }

                SpinWait.SpinUntil(() => !loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                eventProcessed.IsSet.ShouldBeFalse();

                loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("63", null, null, MessageImportance.High));
                eventProcessed.Wait(timeout).ShouldBeTrue();
                SpinWait.SpinUntil(() => loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                logger.BuildMessageEvents.Select(e => e.Message).ShouldBe(Enumerable.Range(0, 64).Select(i => $"{i}"));

                eventProcessed.Reset();
                loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("after drain", null, null, MessageImportance.High));
                SpinWait.SpinUntil(() => !loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                eventProcessed.IsSet.ShouldBeFalse();

                loggingService.WaitForLoggingToProcessEvents();
                eventProcessed.IsSet.ShouldBeTrue();
                logger.BuildMessageEvents.Count.ShouldBe(65);
                logger.BuildMessageEvents[^1].Message.ShouldBe("after drain");
            }
            finally
            {
                loggingService.ShutdownComponent();
            }

            loggingException.ShouldBeNull();
        }

        [Fact]
        public void AsynchronousLoggingShutdownDrainsCoalescedEvents()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            using ManualResetEventSlim eventProcessed = new(false);
            TimeSpan timeout = TimeSpan.FromSeconds(10);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.LoggingEventNotificationDelay = Timeout.Infinite;
            loggingService.InitializeComponent(new MockHost());
            MockLogger logger = new(_output);
            logger.AdditionalHandlers.Add((_, args) =>
            {
                eventProcessed.Set();
                if (args.Message == "initial")
                {
                    loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("follow-up", null, null, MessageImportance.High));
                }
            });
            loggingService.RegisterLogger(logger);
            Exception loggingException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingException, ex, null);

            try
            {
                SpinWait.SpinUntil(() => loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("initial", null, null, MessageImportance.High));
                SpinWait.SpinUntil(() => !loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                eventProcessed.IsSet.ShouldBeFalse();
            }
            finally
            {
                loggingService.ShutdownComponent();
            }

            loggingService.ServiceState.ShouldBe(LoggingServiceState.Shutdown);
            eventProcessed.IsSet.ShouldBeTrue();
            logger.BuildMessageEvents.Select(e => e.Message).ShouldBe(["initial", "follow-up"]);
            loggingException.ShouldBeNull();
        }

        [Fact]
        public void WaitForLoggingToProcessEventsDoesNotTrustStaleIdleSignal()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            using ManualResetEventSlim beforeSignalReset = new(false);
            using ManualResetEventSlim releaseDequeue = new(false);
            using ManualResetEventSlim callbackEntered = new(false);
            using ManualResetEventSlim releaseCallback = new(false);
            using ManualResetEventSlim queueCheckReady = new(false);
            TimeSpan timeout = TimeSpan.FromSeconds(10);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.LoggingEventNotificationDelay = Timeout.Infinite;
            loggingService.InitializeComponent(new MockHost());
            MockLogger logger = new(_output);
            logger.AdditionalHandlers.Add((_, _) =>
            {
                callbackEntered.Set();
                releaseCallback.Wait(timeout).ShouldBeTrue();
            });
            loggingService.RegisterLogger(logger);
            Exception loggingException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingException, ex, null);
            Exception drainException = null;
            Thread waiter = new(() =>
            {
                try
                {
                    loggingService.WaitForLoggingToProcessEvents();
                }
                catch (Exception ex)
                {
                    drainException = ex;
                }
            })
            {
                IsBackground = true
            };

            try
            {
                SpinWait.SpinUntil(() => loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                loggingService.BeforeLoggingQueueSignalReset = () =>
                {
                    loggingService.BeforeLoggingQueueSignalReset = null;
                    beforeSignalReset.Set();
                    releaseDequeue.Wait();
                };
                loggingService.BeforeLoggingQueueEmptyCheck = () =>
                {
                    loggingService.BeforeLoggingQueueEmptyCheck = null;
                    beforeSignalReset.Wait(timeout).ShouldBeTrue();
                    releaseDequeue.Set();
                    callbackEntered.Wait(timeout).ShouldBeTrue();
                    queueCheckReady.Set();
                };

                loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("last event", null, null, MessageImportance.High));
                waiter.Start();
                queueCheckReady.Wait(timeout).ShouldBeTrue();
                loggingService.EventQueueCount.ShouldBe(0);
                waiter.Join(TimeSpan.FromMilliseconds(100)).ShouldBeFalse("Drain returned using a stale idle signal while the last callback was still running.");

                releaseCallback.Set();
                waiter.Join(timeout).ShouldBeTrue();
                logger.BuildMessageEvents.ShouldHaveSingleItem().Message.ShouldBe("last event");
            }
            finally
            {
                loggingService.BeforeLoggingQueueEmptyCheck = null;
                loggingService.BeforeLoggingQueueSignalReset = null;
                releaseDequeue.Set();
                releaseCallback.Set();
                if (waiter.IsAlive)
                {
                    waiter.Join(timeout).ShouldBeTrue();
                }

                loggingService.ShutdownComponent();
            }

            drainException.ShouldBeNull();
            loggingException.ShouldBeNull();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        public void WaitForLoggingToProcessEventsDrainsCallbackGeneratedEvents(int waiterCount)
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            using ManualResetEventSlim initialEntered = new(false);
            using ManualResetEventSlim releaseInitial = new(false);
            using ManualResetEventSlim nestedEntered = new(false);
            using ManualResetEventSlim releaseNested = new(false);
            TimeSpan timeout = TimeSpan.FromSeconds(10);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.LoggingEventNotificationDelay = Timeout.Infinite;
            loggingService.InitializeComponent(new MockHost());
            MockLogger logger = new(_output);
            logger.AdditionalHandlers.Add((_, args) =>
            {
                switch (args.Message)
                {
                    case "initial":
                        initialEntered.Set();
                        releaseInitial.Wait(timeout).ShouldBeTrue();
                        loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("follow-up", null, null, MessageImportance.High));
                        break;
                    case "follow-up":
                        loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("nested", null, null, MessageImportance.High));
                        break;
                    case "nested":
                        nestedEntered.Set();
                        releaseNested.Wait(timeout).ShouldBeTrue();
                        break;
                }
            });
            loggingService.RegisterLogger(logger);

            Exception loggingException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingException, ex, null);

            Thread[] waiters = new Thread[waiterCount];
            for (int i = 0; i < waiters.Length; i++)
            {
                waiters[i] = new Thread(loggingService.WaitForLoggingToProcessEvents) { IsBackground = true };
            }

            try
            {
                SpinWait.SpinUntil(() => loggingService.IsLoggingThreadWaitingForEvents, timeout).ShouldBeTrue();
                loggingService.ProcessLoggingEvent(new BuildMessageEventArgs("initial", null, null, MessageImportance.High));
                foreach (Thread waiter in waiters)
                {
                    waiter.Start();
                    // Hold the initial callback until each flush caller is actually waiting.
                    SpinWait.SpinUntil(
                        () => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        timeout).ShouldBeTrue();
                }

                initialEntered.Wait(timeout).ShouldBeTrue();
                releaseInitial.Set();
                nestedEntered.Wait(timeout).ShouldBeTrue();
                foreach (Thread waiter in waiters)
                {
                    waiter.Join(TimeSpan.FromMilliseconds(100)).ShouldBeFalse("Flush returned while a callback-generated event was still being handled.");
                }

                releaseNested.Set();
                foreach (Thread waiter in waiters)
                {
                    waiter.Join(timeout).ShouldBeTrue();
                }

                logger.BuildMessageEvents.Select(e => e.Message).ShouldBe(["initial", "follow-up", "nested"]);
            }
            finally
            {
                releaseInitial.Set();
                releaseNested.Set();
                foreach (Thread waiter in waiters)
                {
                    if (waiter.IsAlive)
                    {
                        waiter.Join(timeout).ShouldBeTrue();
                    }
                }

                loggingService.ShutdownComponent();
            }

            loggingException.ShouldBeNull();
        }

        [Fact]
        public void AsynchronousLoggingPreservesProducerOrderWithQueueBackpressure()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDLOGGINGQUEUECAPACITY", "4");
            const int ProducerCount = 4;
            const int EventsPerProducer = 32;
            TimeSpan timeout = TimeSpan.FromSeconds(10);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            loggingService.InitializeComponent(new MockHost());
            MockLogger logger = new(_output);
            loggingService.RegisterLogger(logger);
            Exception loggingException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingException, ex, null);

            Thread[] producers = new Thread[ProducerCount];
            Exception[] producerExceptions = new Exception[ProducerCount];
            for (int i = 0; i < producers.Length; i++)
            {
                int producer = i;
                producers[i] = new Thread(() =>
                {
                    try
                    {
                        for (int sequence = 0; sequence < EventsPerProducer; sequence++)
                        {
                            loggingService.ProcessLoggingEvent(new BuildMessageEventArgs($"{producer}:{sequence}", null, null, MessageImportance.High));
                        }
                    }
                    catch (Exception ex)
                    {
                        producerExceptions[producer] = ex;
                    }
                })
                {
                    IsBackground = true
                };
            }

            try
            {
                foreach (Thread producer in producers)
                {
                    producer.Start();
                }

                foreach (Thread producer in producers)
                {
                    producer.Join(timeout).ShouldBeTrue();
                }

                loggingService.WaitForLoggingToProcessEvents();
                logger.BuildMessageEvents.Count.ShouldBe(ProducerCount * EventsPerProducer);
                for (int i = 0; i < ProducerCount; i++)
                {
                    producerExceptions[i].ShouldBeNull();
                    string prefix = $"{i}:";
                    logger.BuildMessageEvents
                        .Where(e => e.Message.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(e => e.Message)
                        .ShouldBe(Enumerable.Range(0, EventsPerProducer).Select(sequence => $"{prefix}{sequence}"));
                }
            }
            finally
            {
                loggingService.ShutdownComponent();
                foreach (Thread producer in producers)
                {
                    if (producer.IsAlive)
                    {
                        producer.Join(timeout).ShouldBeTrue();
                    }
                }
            }

            loggingException.ShouldBeNull();
        }

        #endregion

        #region ProcessLoggingEvent After Shutdown Tests

        /// <summary>
        /// Verify that ProcessLoggingEvent does not crash when called after the
        /// LoggingService has been shut down (asynchronous mode). This reproduces
        /// the race condition where an external callback (e.g., Process.Exited)
        /// tries to log after ShutdownComponent has nullified internal state.
        /// </summary>
        [Fact]
        public void ProcessLoggingEventAfterShutdown_Asynchronous_DoesNotThrow()
        {
            BuildParameters parameters = new BuildParameters();
            parameters.MaxNodeCount = 2;
            MockHost mockHost = new MockHost(parameters);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            ((IBuildComponent)loggingService).InitializeComponent(mockHost);
            loggingService.RegisterLogger(new ConsoleLogger());

            // Shut down the service, which will null out _eventQueue, _dequeueEvent, _enqueueEvent.
            ((IBuildComponent)loggingService).ShutdownComponent();
            loggingService.ServiceState.ShouldBe(LoggingServiceState.Shutdown);

            // Simulate a late callback (e.g., Process.Exited) trying to log after shutdown.
            // This must not throw a NullReferenceException.
            BuildMessageEventArgs lateEvent = new BuildMessageEventArgs("Project cache service process exited", null, null, MessageImportance.Low);
            loggingService.ProcessLoggingEvent(lateEvent);
        }

        /// <summary>
        /// Verify that ProcessLoggingEvent does not crash when called after the
        /// LoggingService has been shut down (synchronous mode).
        /// </summary>
        [Fact]
        public void ProcessLoggingEventAfterShutdown_Synchronous_DoesNotThrow()
        {
            // _initializedService was created in synchronous mode by InitializeLoggingService().
            _initializedService.RegisterLogger(new ConsoleLogger());

            ((IBuildComponent)_initializedService).ShutdownComponent();
            _initializedService.ServiceState.ShouldBe(LoggingServiceState.Shutdown);

            // Late log after shutdown - must not crash.
            BuildMessageEventArgs lateEvent = new BuildMessageEventArgs("Late message after shutdown", null, null, MessageImportance.Low);
            _initializedService.ProcessLoggingEvent(lateEvent);
        }

        /// <summary>
        /// Verify that ProcessLoggingEvent still works normally during an active build
        /// (before shutdown). This ensures the fix does not break regular logging.
        /// </summary>
        [Fact]
        public void ProcessLoggingEventDuringActiveBuild_StillWorks()
        {
            MockLogger mockLogger = new MockLogger();
            _initializedService.RegisterLogger(mockLogger);

            BuildMessageEventArgs messageEvent = new BuildMessageEventArgs("Test message during active build", null, null, MessageImportance.High);
            _initializedService.ProcessLoggingEvent(messageEvent);

            // In synchronous mode, the event is routed immediately.
            mockLogger.BuildMessageEvents.Count.ShouldBe(1);
            mockLogger.BuildMessageEvents[0].Message.ShouldBe("Test message during active build");
        }

        /// <summary>
        /// Verify that concurrent shutdown and ProcessLoggingEvent calls from multiple
        /// threads do not cause a crash (simulates the race condition scenario).
        /// </summary>
        [Fact]
        public void ProcessLoggingEventConcurrentWithShutdown_DoesNotThrow()
        {
            BuildParameters parameters = new BuildParameters();
            parameters.MaxNodeCount = 2;
            MockHost mockHost = new MockHost(parameters);

            LoggingService loggingService = (LoggingService)LoggingService.CreateLoggingService(LoggerMode.Asynchronous, 1);
            ((IBuildComponent)loggingService).InitializeComponent(mockHost);

            loggingService.RegisterLogger(new MockLogger());

            Exception loggingThreadException = null;
            loggingService.OnLoggingThreadException += ex =>
                Interlocked.CompareExchange(ref loggingThreadException, ex, null);

            using ManualResetEvent startSignal = new ManualResetEvent(false);
            Exception caughtException = null;

            // Start a thread that will log events repeatedly.
            Thread logThread = new Thread(() =>
            {
                startSignal.WaitOne();
                for (int i = 0; i < 100; i++)
                {
                    try
                    {
                        BuildMessageEventArgs msg = new BuildMessageEventArgs($"Message {i}", null, null, MessageImportance.Low)
                        {
                            BuildEventContext = new BuildEventContext(0, 0, 0, 0),
                        };
                        loggingService.ProcessLoggingEvent(msg);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.CompareExchange(ref caughtException, ex, null);
                        break;
                    }
                }
            });

            logThread.Start();

            // Signal both threads and immediately shut down from main thread.
            startSignal.Set();
            ((IBuildComponent)loggingService).ShutdownComponent();

            bool joined = logThread.Join(TimeSpan.FromSeconds(10));
            joined.ShouldBeTrue("Logging thread did not terminate within the allotted time.");
            caughtException.ShouldBeNull();
            loggingThreadException.ShouldBeNull();
        }

        #endregion

        #region PrivateMethods

        /// <summary>
        /// Instantiate and Initialize a new loggingService.
        /// This is used by the test setup method to create
        /// a new logging service before each test.
        /// </summary>
        private void InitializeLoggingService()
        {
            BuildParameters parameters = new BuildParameters();
            parameters.MaxNodeCount = 2;
            MockHost mockHost = new MockHost(parameters);

            IBuildComponent logServiceComponent = (IBuildComponent)LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            logServiceComponent.InitializeComponent(mockHost);
            _initializedService = logServiceComponent as LoggingService;
        }

        /// <summary>
        /// Register the correct logger and then call the shutdownComponent method.
        /// This will call shutdown on the loggers, we should expect to see certain exceptions.
        /// </summary>
        /// <param name="logger">Logger to register, this will only be used if className is null</param>
        /// <param name="className">ClassName to instantiate a new distributed logger</param>
        /// <param name="expectedExceptionType">Exception type which is expected to be thrown</param>
        private void VerifyShutdownExceptions(ILogger logger, string className, Type expectedExceptionType)
        {
            InitializeLoggingService();
            if (className != null)
            {
                Assembly thisAssembly = typeof(LoggingService_Tests).Assembly;
                string loggerAssemblyName = thisAssembly.FullName;
                LoggerDescription centralLoggerDescrption = CreateLoggerDescription(className, loggerAssemblyName, true);
                _initializedService.RegisterDistributedLogger(null, centralLoggerDescrption);
            }
            else
            {
                _initializedService.RegisterLogger(logger);
            }

            try
            {
                _initializedService.ShutdownComponent();
                Assert.Fail("No Exceptions Generated");
            }
            catch (Exception e)
            {
                if (e.GetType() != expectedExceptionType)
                {
                    Assert.Fail("Expected a " + expectedExceptionType + " but got a " + e.GetType() + " Stack:" + e.ToString());
                }
            }
        }

        /// <summary>
        /// Create a logger description from the class name and logger assembly
        /// This is used in any test which needs to register a distributed logger.
        /// </summary>
        /// <param name="loggerClassName">Fully qualified class name (don't for get ParentClass+Nestedclass, if nested)</param>
        /// <param name="loggerAssemblyName">Assembly name which contains class</param>
        /// <returns>A logger description which can be registered</returns>
        private LoggerDescription CreateLoggerDescription(string loggerClassName, string loggerAssemblyName, bool forwardAllEvents)
        {
            string eventsToForward = "CustomEvent";

            if (forwardAllEvents)
            {
                eventsToForward = "BuildStartedEvent;BuildFinishedEvent;ProjectStartedEvent;ProjectFinishedEvent;TargetStartedEvent;TargetFinishedEvent;TaskStartedEvent;TaskFinishedEvent;ErrorEvent;WarningEvent;HighMessageEvent;NormalMessageEvent;LowMessageEvent;CustomEvent;CommandLine";
            }

            LoggerDescription centralLoggerDescrption = new LoggerDescription(
                                                                              loggerClassName,
                                                                              loggerAssemblyName,
                                                                              null /*Not needed as we are loading from current assembly*/,
                                                                              eventsToForward,
                                                                              LoggerVerbosity.Diagnostic); /*Not used, but the spirit of the logger is to forward everything so this is the most appropriate verbosity */
            return centralLoggerDescrption;
        }

        /// <summary>
        /// Creates a new <see cref="ConfigurableForwardingLogger"/> with the given verbosity.
        /// </summary>
        private ConfigurableForwardingLogger CreateConfigurableForwardingLogger(LoggerVerbosity verbosity)
        {
            return new ConfigurableForwardingLogger()
            {
                Verbosity = verbosity
            };
        }
        #endregion

        #region HelperClasses

        /// <summary>
        /// A forwarding logger which will throw an exception
        /// </summary>
        public class BaseFLThrowException : LoggerThrowException, IForwardingLogger
        {
            #region Constructor

            /// <summary>
            /// Create a forwarding logger which will throw an exception on initialize or shutdown
            /// </summary>
            /// <param name="throwOnShutdown">Throw exception on shutdown</param>
            /// <param name="throwOnInitialize">Throw exception on initialize</param>
            /// <param name="exception">Exception to throw</param>
            internal BaseFLThrowException(bool throwOnShutdown, bool throwOnInitialize, Exception exception)
                : base(throwOnShutdown, throwOnInitialize, exception)
            {
            }
            #endregion

            #region IForwardingLogger Members

            /// <summary>
            /// Not used, implemented due to interface
            /// </summary>
            /// <value>Notused</value>
            public IEventRedirector BuildEventRedirector
            {
                get;
                set;
            }

            /// <summary>
            /// Not used, implemented due to interface
            /// </summary>
            /// <value>Not used</value>
            public int NodeId
            {
                get;
                set;
            }

            #endregion
        }

        /// <summary>
        /// Forwarding logger which throws a logger exception in the shutdown method.
        /// This is to test the logging service exception handling.
        /// </summary>
        public class ShutdownLoggerExceptionFL : BaseFLThrowException
        {
            /// <summary>
            /// Create a logger which will throw a logger exception
            /// in the shutdown method
            /// </summary>
            public ShutdownLoggerExceptionFL()
                : base(true, false, new LoggerException("Hello"))
            {
            }
        }

        /// <summary>
        /// Forwarding logger which will throw a general exception in the shutdown method
        /// This is used to test the logging service shutdown handling method.
        /// </summary>
        public class ShutdownGeneralExceptionFL : BaseFLThrowException
        {
            /// <summary>
            /// Create a logger which logs a general exception in the shutdown method
            /// </summary>
            public ShutdownGeneralExceptionFL()
                : base(true, false, new Exception("Hello"))
            {
            }
        }

        /// <summary>
        /// Forwarding logger which will throw a StackOverflowException
        /// in the shutdown method. This is to test the shutdown exception handling
        /// </summary>
        public class ShutdownStackoverflowExceptionFL : BaseFLThrowException
        {
            /// <summary>
            /// Create a logger which will throw a StackOverflow exception
            /// in the shutdown method.
            /// </summary>
            public ShutdownStackoverflowExceptionFL()
                : base(true, false, new StackOverflowException())
            {
            }
        }

        /// <summary>
        /// Logger which can throw a defined exception in the initialize or shutdown methods
        /// </summary>
        public class LoggerThrowException : INodeLogger
        {
            #region Constructor

            /// <summary>
            /// Constructor to tell the logger when to throw an exception and what exception
            /// to throw
            /// </summary>
            /// <param name="throwOnShutdown">True, throw the exception when shutdown is called</param>
            /// <param name="throwOnInitialize">True, throw the exception when Initialize is called</param>
            /// <param name="exception">The exception to throw</param>
            internal LoggerThrowException(bool throwOnShutdown, bool throwOnInitialize, Exception exception)
            {
                ExceptionToThrow = exception;
                ThrowExceptionOnShutdown = throwOnShutdown;
                ThrowExceptionOnInitialize = throwOnInitialize;
            }
            #endregion

            #region Properties

            /// <summary>
            /// Not used, implemented due to ILoggerInterface
            /// </summary>
            /// <value>Not used</value>
            public LoggerVerbosity Verbosity
            {
                get;
                set;
            }

            /// <summary>
            /// Not used, implemented due to ILoggerInterface
            /// </summary>
            /// <value>Not used</value>
            public string Parameters
            {
                get;
                set;
            }

            /// <summary>
            /// Should the exception be thrown on the call to shutdown
            /// </summary>
            /// <value>Not used</value>
            protected bool ThrowExceptionOnShutdown
            {
                get;
                set;
            }

            /// <summary>
            /// Should the exception be thrown on the call to initialize
            /// </summary>
            /// <value>Not used</value>
            protected bool ThrowExceptionOnInitialize
            {
                get;
                set;
            }

            /// <summary>
            /// The exception which will be thrown in shutdown or initialize
            /// </summary>
            /// <value>Not used</value>
            protected Exception ExceptionToThrow
            {
                get;
                set;
            }
            #endregion

            #region ILogger Members

            /// <summary>
            /// Initialize the logger, throw an exception
            /// if ThrowExceptionOnInitialize is set
            /// </summary>
            /// <param name="eventSource">Not used</param>
            public void Initialize(IEventSource eventSource)
            {
                if (ThrowExceptionOnInitialize && ExceptionToThrow != null)
                {
                    throw ExceptionToThrow;
                }
            }

            /// <summary>
            /// Shutdown the logger, throw an exception if
            /// ThrowExceptionOnShutdown is set
            /// </summary>
            public void Shutdown()
            {
                if (ThrowExceptionOnShutdown && ExceptionToThrow != null)
                {
                    throw ExceptionToThrow;
                }
            }

            /// <summary>
            /// Initialize using the INodeLogger Interface
            /// </summary>
            /// <param name="eventSource">Not used</param>
            /// <param name="nodeCount">Not used</param>
            public void Initialize(IEventSource eventSource, int nodeCount)
            {
                Initialize(eventSource);
            }
            #endregion
        }

        /// <summary>
        /// Create a regular ILogger to test Registering ILoggers.
        /// </summary>
        public class RegularILogger : ILogger
        {
            #region Properties

            /// <summary>
            /// ParametersForTheLogger
            /// </summary>
            public string Parameters
            {
                get;
                set;
            }

            /// <summary>
            /// Verbosity
            /// </summary>
            public LoggerVerbosity Verbosity
            {
                get;
                set;
            }

            /// <summary>
            /// Number of times build started was logged
            /// </summary>
            internal int BuildStartedCount
            {
                get;
                set;
            }

            /// <summary>
            /// Number of times build finished was logged
            /// </summary>
            internal int BuildFinishedCount
            {
                get;
                set;
            }

            /// <summary>
            /// Number of error events received.
            /// </summary>
            internal int ErrorCount
            {
                get;
                set;
            }

            /// <summary>
            /// Number of message events received.
            /// </summary>
            internal int MessageCount
            {
                get;
                set;
            }

            /// <summary>
            /// Initialize
            /// </summary>
            public void Initialize(IEventSource eventSource)
            {
                eventSource.AnyEventRaised +=
                         LoggerEventHandler;
            }

            /// <summary>
            /// DoNothing
            /// </summary>
            public void Shutdown()
            {
                // do nothing
            }

            /// <summary>
            /// Log the event
            /// </summary>
            internal void LoggerEventHandler(object sender, BuildEventArgs eventArgs)
            {
                if (eventArgs is BuildStartedEventArgs)
                {
                    ++BuildStartedCount;
                }

                if (eventArgs is BuildFinishedEventArgs)
                {
                    ++BuildFinishedCount;
                }

                if (eventArgs is BuildErrorEventArgs)
                {
                    ++ErrorCount;
                }

                if (eventArgs is BuildMessageEventArgs)
                {
                    ++MessageCount;
                }
            }
        }

        /// <summary>
        /// Create a regular ILogger which keeps track of how many of each event were logged
        /// </summary>
        public class TestLogger : ILogger
        {
            /// <summary>
            /// Not Used
            /// </summary>
            /// <value>Not used</value>
            public LoggerVerbosity Verbosity
            {
                get;
                set;
            }

            /// <summary>
            /// Do Nothing
            /// </summary>
            /// <value>Not Used</value>
            public string Parameters
            {
                get;
                set;
            }

            /// <summary>
            /// Do Nothing
            /// </summary>
            /// <param name="eventSource">Not Used</param>
            public void Initialize(IEventSource eventSource)
            {
            }

            /// <summary>
            /// Do Nothing
            /// </summary>
            public void Shutdown()
            {
            }

            #endregion
        }

        /// <summary>
        ///  Create a non logging packet to test the packet handling code
        /// </summary>
        internal sealed class NonLoggingPacket : INodePacket
        {
            #region Members

            /// <summary>
            /// Inform users of the class, this class is a BuildRequest packet
            /// </summary>
            public NodePacketType Type
            {
                get
                {
                    return NodePacketType.BuildRequest;
                }
            }

            /// <summary>
            /// Serialize the packet
            /// </summary>
            public void Translate(ITranslator translator)
            {
                throw new NotImplementedException();
            }

            #endregion
        }
        #endregion
    }
}
