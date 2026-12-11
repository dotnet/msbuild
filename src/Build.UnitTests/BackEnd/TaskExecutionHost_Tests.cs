// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.BackEnd;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Engine.UnitTests.TestComparers;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.Debugging;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;
using InvalidProjectFileException = Microsoft.Build.Exceptions.InvalidProjectFileException;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    /// <summary>
    /// The test class for the TaskExecutionHost
    /// </summary>
    [Collection("TelemetryManagerTests")]
    public class TaskExecutionHost_Tests : ITestTaskHost, IBuildEngine2, IDisposable
    {
        private readonly ITestOutputHelper _output;

        /// <summary>
        /// The set of parameters which have been initialized on the task.
        /// </summary>
        private Dictionary<string, object> _parametersSetOnTask;

        /// <summary>
        /// The set of outputs which were read from the task.
        /// </summary>
        private Dictionary<string, object> _outputsReadFromTask;

        /// <summary>
        /// The task execution host
        /// </summary>
        private TaskExecutionHost _host;

        /// <summary>
        /// The mock logging service
        /// </summary>
        private ILoggingService _loggingService;

        /// <summary>
        /// The mock logger
        /// </summary>
        private MockLogger _logger;

        /// <summary>
        /// Array containing one item, used for ITaskItem tests.
        /// </summary>
        private ITaskItem[] _oneItem;

        /// <summary>
        /// Array containing two items, used for ITaskItem tests.
        /// </summary>
        private ITaskItem[] _twoItems;

        /// <summary>
        /// The bucket which receives outputs.
        /// </summary>
        private ItemBucket _bucket;

        /// <summary>
        /// Unused.
        /// </summary>
        public bool IsRunningMultipleNodes
        {
            get { return false; }
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public bool ContinueOnError
        {
            get { throw new NotImplementedException(); }
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public int LineNumberOfTaskNode
        {
            get { throw new NotImplementedException(); }
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public int ColumnNumberOfTaskNode
        {
            get { throw new NotImplementedException(); }
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public string ProjectFileOfTaskNode
        {
            get { throw new NotImplementedException(); }
        }

        /// <summary>
        /// Prepares the environment for the test.
        /// </summary>
        public TaskExecutionHost_Tests(ITestOutputHelper output)
        {
            _output = output;
            InitializeHost();
        }

        /// <summary>
        /// Cleans up after the test
        /// </summary>
        public void Dispose()
        {
            if (_host != null)
            {
                ((IDisposable)_host).Dispose();
            }

            _host = null;
        }

        /// <summary>
        /// Validate that setting parameters with only the required parameters works.
        /// </summary>
        [Fact]
        public void ValidateNoParameters()
        {
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
            parameters["ExecuteReturnParam"] = ("true", ElementLocation.Create("foo.proj"));

            Assert.True(_host.SetTaskParameters(parameters));
            Assert.Single(_parametersSetOnTask);
            Assert.True(_parametersSetOnTask.ContainsKey("ExecuteReturnParam"));
        }

        /// <summary>
        /// Validate that setting no parameters when a required parameter exists fails and throws an exception.
        /// </summary>
        [Fact]
        public void ValidateNoParameters_MissingRequired()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
                _host.SetTaskParameters(parameters);
            });
        }
        /// <summary>
        /// Validate that setting a non-existent parameter fails, but does not throw an exception.
        /// </summary>
        [Fact]
        public void ValidateNonExistentParameter()
        {
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
            parameters["NonExistentParam"] = ("foo", ElementLocation.Create("foo.proj"));
            Assert.False(_host.SetTaskParameters(parameters));
        }

        #region Bool Params

        /// <summary>
        /// Validate that setting a bool param works and sets the right value.
        /// </summary>
        [Fact]
        public void TestSetBoolParam()
        {
            ValidateTaskParameter("BoolParam", "true", true);
        }

        /// <summary>
        /// Validate that setting a bool param works and sets the right value.
        /// </summary>
        [Fact]
        public void TestSetBoolParamFalse()
        {
            ValidateTaskParameter("BoolParam", "false", false);
        }

        /// <summary>
        /// Validate that setting a bool param with an empty value does not cause the parameter to get set.
        /// </summary>
        [Fact]
        public void TestSetBoolParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("BoolParam", "");
        }

        /// <summary>
        /// Validate that setting a bool param with a property which evaluates to nothing does not cause the parameter to get set.
        /// </summary>
        [Fact]
        public void TestSetBoolParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("BoolParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting a bool param with an item which evaluates to nothing does not cause the parameter to get set.
        /// </summary>
        [Fact]
        public void TestSetBoolParamEmptyItem()
        {
            ValidateTaskParameterNotSet("BoolParam", "@(NonExistentItem)");
        }

        #endregion

        #region Bool Array Params

        /// <summary>
        /// Validate that setting a bool array with a single true sets the array to one 'true' value.
        /// </summary>
        [Fact]
        public void TestSetBoolArrayParamOneItem()
        {
            ValidateTaskParameterArray("BoolArrayParam", "true", new bool[] { true });
        }

        /// <summary>
        /// Validate that setting a bool array with a list of two values sets them appropriately.
        /// </summary>
        [Fact]
        public void TestSetBoolArrayParamTwoItems()
        {
            ValidateTaskParameterArray("BoolArrayParam", "false;true", new bool[] { false, true });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetBoolArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("BoolArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetBoolArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("BoolArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetBoolArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("BoolArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region Int Params

        /// <summary>
        /// Validate that setting an int param with a value of 0 causes it to get the correct value.
        /// </summary>
        [Fact]
        public void TestSetIntParamZero()
        {
            ValidateTaskParameter("IntParam", "0", 0);
        }

        /// <summary>
        /// Validate that setting an int param with a value of 1 causes it to get the correct value.
        /// </summary>
        [Fact]
        public void TestSetIntParamOne()
        {
            ValidateTaskParameter("IntParam", "1", 1);
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("IntParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("IntParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntParamEmptyItem()
        {
            ValidateTaskParameterNotSet("IntParam", "@(NonExistentItem)");
        }

        #endregion

        #region Int Array Params

        /// <summary>
        /// Validate that setting an int array with a single value causes it to get a single value.
        /// </summary>
        [Fact]
        public void TestSetIntArrayParamOneItem()
        {
            ValidateTaskParameterArray("IntArrayParam", "0", new int[] { 0 });
        }

        /// <summary>
        /// Validate that setting an int array with a list of values causes it to get the correct values.
        /// </summary>
        [Fact]
        public void TestSetIntArrayParamTwoItems()
        {
            SetTaskParameter("IntArrayParam", "1;0");

            Assert.True(_parametersSetOnTask.ContainsKey("IntArrayParam"));

            Assert.Equal(1, ((int[])_parametersSetOnTask["IntArrayParam"])[0]);
            Assert.Equal(0, ((int[])_parametersSetOnTask["IntArrayParam"])[1]);
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("IntArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("IntArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetIntArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("IntArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region String Params

        /// <summary>
        /// Test that setting a string param sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetStringParam()
        {
            ValidateTaskParameter("StringParam", "0", "0");
        }

        /// <summary>
        /// Test that setting a string param sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetStringParamOne()
        {
            ValidateTaskParameter("StringParam", "1", "1");
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("StringParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("StringParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringParamEmptyItem()
        {
            ValidateTaskParameterNotSet("StringParam", "@(NonExistentItem)");
        }

        #endregion

        #region String Array Params

        /// <summary>
        /// Validate that setting a string array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetStringArrayParam()
        {
            ValidateTaskParameterArray("StringArrayParam", "0", new string[] { "0" });
        }

        /// <summary>
        /// Validate that setting a string array with a list of two values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetStringArrayParamOne()
        {
            ValidateTaskParameterArray("StringArrayParam", "1;0", new string[] { "1", "0" });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("StringArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("StringArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetStringArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("StringArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region AbsolutePath Params

        /// <summary>
        /// Validate that setting an AbsolutePath parameter with a valid absolute path works.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathParam()
        {
            string absolutePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameter("AbsolutePathParam", absolutePath, new AbsolutePath(absolutePath));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("AbsolutePathParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("AbsolutePathParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathParamEmptyItem()
        {
            ValidateTaskParameterNotSet("AbsolutePathParam", "@(NonExistentItem)");
        }

        #endregion

        #region AbsolutePath Array Params

        /// <summary>
        /// Validate that setting an AbsolutePath array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathArrayParam()
        {
            string absolutePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameterArray("AbsolutePathArrayParam", absolutePath, new AbsolutePath[] { new AbsolutePath(absolutePath) });
        }

        /// <summary>
        /// Validate that setting an AbsolutePath array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathArrayParamMultiple()
        {
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp\file1.txt" : "/tmp/file1.txt";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\temp\file2.txt" : "/tmp/file2.txt";
            ValidateTaskParameterArray("AbsolutePathArrayParam", path1 + ";" + path2, new AbsolutePath[] { new AbsolutePath(path1), new AbsolutePath(path2) });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("AbsolutePathArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("AbsolutePathArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetAbsolutePathArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("AbsolutePathArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<T> Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;int&gt; parameter with a valid integer works.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntParam()
        {
            ValidateTaskParameter("TaskItemIntParam", "42", new Microsoft.Build.Framework.TaskItem<int>(42));
        }

        /// <summary>
        /// Validate that setting a TaskItem&lt;string&gt; parameter preserves the item value.
        /// </summary>
        [Fact]
        public void TestSetTaskItemStringParam()
        {
            ValidateTaskParameter("TaskItemStringParam", "value", new Microsoft.Build.Framework.TaskItem<string>("value"));
        }

        /// <summary>
        /// Validate that setting a TaskItem&lt;bool&gt; parameter uses MSBuild boolean parsing.
        /// </summary>
        [Fact]
        public void TestSetTaskItemBoolParam()
        {
            ValidateTaskParameter("TaskItemBoolParam", "yes", new Microsoft.Build.Framework.TaskItem<bool>(true));
        }

        /// <summary>
        /// Validate that parse failures from TaskItem&lt;T&gt; scalar binding are reported as invalid task parameter values.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntParamInvalidValue()
        {
            var parameters = GetStandardParametersDictionary(true);
            parameters["TaskItemIntParam"] = ("not-an-int", ElementLocation.Create("foo.proj"));

            Should.Throw<InvalidProjectFileException>(() => _host.SetTaskParameters(parameters));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemIntParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemIntParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemIntParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<T> Array Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;int&gt; array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParam()
        {
            ValidateTaskParameterArray("TaskItemIntArrayParam", "42", new Microsoft.Build.Framework.TaskItem<int>[] { new Microsoft.Build.Framework.TaskItem<int>(42) });
        }

        /// <summary>
        /// Validate that setting a TaskItem&lt;int&gt; array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParamMultiple()
        {
            ValidateTaskParameterArray("TaskItemIntArrayParam", "10;20;30", new Microsoft.Build.Framework.TaskItem<int>[] {
                new Microsoft.Build.Framework.TaskItem<int>(10),
                new Microsoft.Build.Framework.TaskItem<int>(20),
                new Microsoft.Build.Framework.TaskItem<int>(30)
            });
        }

        /// <summary>
        /// Validate that parse failures from TaskItem&lt;T&gt; array binding are reported as invalid task parameter values.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParamInvalidValue()
        {
            var parameters = GetStandardParametersDictionary(true);
            parameters["TaskItemIntArrayParam"] = ("10;not-an-int", ElementLocation.Create("foo.proj"));

            Should.Throw<InvalidProjectFileException>(() => _host.SetTaskParameters(parameters));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemIntArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemIntArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemIntArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemIntArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region Enum Params

        /// <summary>
        /// Validate that setting an enum parameter binds the string value (case-insensitively) to the enum member.
        /// </summary>
        [Fact]
        public void TestSetEnumParam()
        {
            ValidateTaskParameter("EnumParam", "Second", TaskBuilderTestTask.TestTaskEnum.Second);
        }

        /// <summary>
        /// Validate that enum binding is case-insensitive.
        /// </summary>
        [Fact]
        public void TestSetEnumParamCaseInsensitive()
        {
            ValidateTaskParameter("EnumParam", "first", TaskBuilderTestTask.TestTaskEnum.First);
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetEnumParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("EnumParam", "");
        }

        [Theory]
        [InlineData("EnumParam", "$(NonExistentProperty)")]
        [InlineData("EnumArrayParam", "@(NonExistentItem)")]
        public void NetTaskHostDoesNotRequireConversionWhenExpansionIsEmpty(string parameterName, string value)
        {
            TaskHostTask task = UseNetTaskHost();
            var parameters = GetStandardParametersDictionary(true);
            parameters[parameterName] = (value, ElementLocation.Create("foo.proj"));

            _host.SetTaskParameters(parameters).ShouldBeTrue();
            GetSetParameters(task).ContainsKey(parameterName).ShouldBeFalse();
            task.RequiresParameterConversion.ShouldBeFalse();
        }

        [Fact]
        public void NetTaskHostDoesNotRequireConversionForRequiredEmptyNonInt32EnumArray()
        {
            TaskHostTask task = UseMetadataLoadedNetTaskHost(out LoadedType loadedType);

            loadedType.LoadedViaMetadataLoadContext.ShouldBeTrue();
            loadedType.Properties
                .Single(property => property.Name == nameof(RequiredByteEnumArrayTask.Values))
                .ParameterTypeForExpansion
                .ShouldBe(typeof(string[]));

            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase)
            {
                [nameof(RequiredByteEnumArrayTask.Values)] = ("@(NonExistentItem)", ElementLocation.Create("foo.proj")),
            };

            _host.SetTaskParameters(parameters).ShouldBeTrue();
            GetSetParameters(task)[nameof(RequiredByteEnumArrayTask.Values)]
                .ShouldBeOfType<RequiredByteEnum[]>()
                .ShouldBeEmpty();
            task.RequiresParameterConversion.ShouldBeFalse();
        }

        [Fact]
        public void NetTaskHostRequiresConversionForNonEmptyNonInt32EnumArray()
        {
            TaskHostTask task = UseMetadataLoadedNetTaskHost(out _);
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase)
            {
                [nameof(RequiredByteEnumArrayTask.Values)] = (nameof(RequiredByteEnum.Value), ElementLocation.Create("foo.proj")),
            };

            _host.SetTaskParameters(parameters).ShouldBeTrue();
            task.RequiresParameterConversion.ShouldBeTrue();
            GetSetParameters(task)[nameof(RequiredByteEnumArrayTask.Values)]
                .ShouldBe(new[] { nameof(RequiredByteEnum.Value) });
        }

        [Fact]
        public void NetTaskHostRequiresConversionForRequiredEmptyMultidimensionalNonInt32EnumArray()
        {
            TaskHostTask task = UseMetadataLoadedNetTaskHost(out _, useMatrixParameter: true);
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase)
            {
                [nameof(RequiredByteEnumArrayTask.Matrix)] = ("@(NonExistentItem)", ElementLocation.Create("foo.proj")),
            };

            _host.SetTaskParameters(parameters).ShouldBeTrue();
            task.RequiresParameterConversion.ShouldBeTrue();
        }

        [Fact]
        public void NetTaskHostKeepsLegacyInt32EnumArrayTransport()
        {
            TaskHostTask task = UseNetTaskHost();
            var parameters = GetStandardParametersDictionary(true);
            parameters["EnumArrayParam"] = ("First;Second", ElementLocation.Create("foo.proj"));

            _host.SetTaskParameters(parameters).ShouldBeTrue();
            GetSetParameters(task)["EnumArrayParam"]
                .ShouldBe(new[] { TaskBuilderTestTask.TestTaskEnum.First, TaskBuilderTestTask.TestTaskEnum.Second });
            task.RequiresParameterConversion.ShouldBeFalse();
        }

        [Fact]
        public void PreparedNetTaskHostDoesNotBindFromWorkerMetadataWithoutDescriptor()
        {
            UsePreparedNetTaskHost();

            var failure = Should.Throw<InvalidProjectFileException>(() => _host.SetTaskParameters(GetStandardParametersDictionary(true)));
            failure.ErrorCode.ShouldBe("MSB4062");
            failure.Message.ShouldContain("RemoteTask");
        }

        [Fact]
        public void PreparedNetTaskHostBindsParametersAndOutputsFromPortableDescriptor()
        {
            TaskHostTask task = UsePreparedNetTaskHost();
            _host._UNITTESTONLY_TaskFactoryWrapper = null;
            RemoteTaskDescriptor descriptor = new(
                taskName: "RemoteTask",
                taskTypeName: "Remote.Tasks.RemoteTask",
                assemblyPath: "Remote.Tasks.dll",
                moduleVersionId: "7d17654e-a5c6-40ce-a8c0-7de1de8de88f",
                parameters:
                [
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyEnum",
                        "Remote.Enums.Mode",
                        new RemoteTaskParameterKind.Enum(),
                        RemoteTaskParameterFlags.Required),
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyPath",
                        "System.IO.FileInfo",
                        new RemoteTaskParameterKind.Path(),
                        RemoteTaskParameterFlags.None),
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyPaths",
                        "System.IO.FileInfo[]",
                        new RemoteTaskParameterKind.Path(),
                        RemoteTaskParameterFlags.Vector),
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyCount",
                        "System.Int32",
                        new RemoteTaskParameterKind.Primitive(TypeCode.Int32),
                        RemoteTaskParameterFlags.None),
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyItem",
                        "Example.Tasks.CustomItem",
                        new RemoteTaskParameterKind.CustomItem(),
                        RemoteTaskParameterFlags.None),
                    new RemoteTaskParameterDescriptor(
                        "RemoteOnlyOutput",
                        "System.String",
                        new RemoteTaskParameterKind.String(),
                        RemoteTaskParameterFlags.Output),
                ]);
            typeof(TaskHostTask)
                .GetField("_preparationOutcome", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(task, (TaskHostTask.PreparationOutcome)new TaskHostTask.PreparedRemoteTask(
                    new NodeProviderOutOfProcTaskHost.HostAcquisition.Acquired(null, -1, false), 1, descriptor));

            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase)
            {
                ["RemoteOnlyEnum"] = ("Second", ElementLocation.Create("foo.proj")),
                ["RemoteOnlyPath"] = ("relative.txt", ElementLocation.Create("foo.proj")),
                ["RemoteOnlyPaths"] = ("first.txt;second.txt", ElementLocation.Create("foo.proj")),
                ["RemoteOnlyCount"] = ("42", ElementLocation.Create("foo.proj")),
                ["RemoteOnlyItem"] = ("custom.txt", ElementLocation.Create("foo.proj")),
            };
            _host.SetTaskParameters(parameters).ShouldBeTrue();
            GetSetParameters(task)["RemoteOnlyEnum"].ShouldBe("Second");
            Path.IsPathRooted((string)GetSetParameters(task)["RemoteOnlyPath"]).ShouldBeTrue();
            ((string[])GetSetParameters(task)["RemoteOnlyPaths"])
                .ShouldAllBe(path => Path.IsPathRooted(path));
            GetSetParameters(task)["RemoteOnlyCount"].ShouldBe(42);
            GetSetParameters(task)["RemoteOnlyItem"]
                .ShouldBeAssignableTo<ITaskItem>()
                .ItemSpec.ShouldBe("custom.txt");
            task.RequiresParameterConversion.ShouldBeTrue();

            GetSetParameters(task)["RemoteOnlyOutput"] = new TaskParameter("output-value");
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initial-value"));
            _host.GatherTaskOutputs(
                "RemoteOnlyOutput",
                ElementLocation.Create(".", 1, 1),
                outputTargetIsItem: false,
                "output").ShouldBeTrue();
            _bucket.Lookup.GetProperty("output").EvaluatedValue.ShouldBe("output-value");
        }

        /// <summary>
        /// Validate that setting an enum parameter to a value that does not map to a defined member is an error.
        /// </summary>
        [Fact]
        public void TestSetEnumParamInvalidValue()
        {
            var parameters = GetStandardParametersDictionary(true);
            parameters["EnumParam"] = ("NotADefinedValue", ElementLocation.Create("foo.proj"));

            Should.Throw<InvalidProjectFileException>(() => _host.SetTaskParameters(parameters));
        }

        #endregion

        #region FileInfo Params

        /// <summary>
        /// Validate that setting a FileInfo parameter with a valid file path works.
        /// </summary>
        [Fact]
        public void TestSetFileInfoParam()
        {
            string filePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameter("FileInfoParam", filePath, new FileInfo(filePath));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("FileInfoParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("FileInfoParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoParamEmptyItem()
        {
            ValidateTaskParameterNotSet("FileInfoParam", "@(NonExistentItem)");
        }

        #endregion

        #region FileInfo Array Params

        /// <summary>
        /// Validate that setting a FileInfo array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetFileInfoArrayParam()
        {
            string filePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameterArray("FileInfoArrayParam", filePath, new FileInfo[] { new FileInfo(filePath) });
        }

        /// <summary>
        /// Validate that setting a FileInfo array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetFileInfoArrayParamMultiple()
        {
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp\file1.txt" : "/tmp/file1.txt";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\temp\file2.txt" : "/tmp/file2.txt";
            ValidateTaskParameterArray("FileInfoArrayParam", path1 + ";" + path2, new FileInfo[] { new FileInfo(path1), new FileInfo(path2) });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("FileInfoArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("FileInfoArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetFileInfoArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("FileInfoArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region DirectoryInfo Params

        /// <summary>
        /// Validate that setting a DirectoryInfo parameter with a valid directory path works.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoParam()
        {
            string dirPath = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            ValidateTaskParameter("DirectoryInfoParam", dirPath, new DirectoryInfo(dirPath));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("DirectoryInfoParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("DirectoryInfoParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoParamEmptyItem()
        {
            ValidateTaskParameterNotSet("DirectoryInfoParam", "@(NonExistentItem)");
        }

        #endregion

        #region DirectoryInfo Array Params

        /// <summary>
        /// Validate that setting a DirectoryInfo array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoArrayParam()
        {
            string dirPath = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            ValidateTaskParameterArray("DirectoryInfoArrayParam", dirPath, new DirectoryInfo[] { new DirectoryInfo(dirPath) });
        }

        /// <summary>
        /// Validate that setting a DirectoryInfo array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoArrayParamMultiple()
        {
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\Windows" : "/usr";
            ValidateTaskParameterArray("DirectoryInfoArrayParam", path1 + ";" + path2, new DirectoryInfo[] { new DirectoryInfo(path1), new DirectoryInfo(path2) });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("DirectoryInfoArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("DirectoryInfoArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetDirectoryInfoArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("DirectoryInfoArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<FileInfo> Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;FileInfo&gt; parameter with a valid file path works.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoParam()
        {
            string filePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameter("TaskItemFileInfoParam", filePath, new Microsoft.Build.Framework.TaskItem<FileInfo>(new FileInfo(filePath)));
        }

        [Fact]
        public void NetTaskHostTransportsTaskItemFileInfoAsOrdinaryTaskItem()
        {
            TaskHostTask task = UseNetTaskHost();
            string filePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            var parameters = GetStandardParametersDictionary(true);
            parameters["TaskItemFileInfoParam"] = (filePath, ElementLocation.Create("foo.proj"));

            _host.SetTaskParameters(parameters).ShouldBeTrue();

            task.RequiresParameterConversion.ShouldBeTrue();
            ITaskItem item = GetSetParameters(task)["TaskItemFileInfoParam"].ShouldBeAssignableTo<ITaskItem>();
            item.ItemSpec.ShouldBe(filePath);
            item.ShouldNotBeAssignableTo<ITaskItem<FileInfo>>();
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<FileInfo> Array Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;FileInfo&gt; array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoArrayParam()
        {
            string filePath = NativeMethodsShared.IsWindows ? @"C:\temp\file.txt" : "/tmp/file.txt";
            ValidateTaskParameterArray("TaskItemFileInfoArrayParam", filePath, new Microsoft.Build.Framework.TaskItem<FileInfo>[] { new Microsoft.Build.Framework.TaskItem<FileInfo>(new FileInfo(filePath)) });
        }

        /// <summary>
        /// Validate that setting a TaskItem&lt;FileInfo&gt; array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoArrayParamMultiple()
        {
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp\file1.txt" : "/tmp/file1.txt";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\temp\file2.txt" : "/tmp/file2.txt";
            ValidateTaskParameterArray("TaskItemFileInfoArrayParam", path1 + ";" + path2, new Microsoft.Build.Framework.TaskItem<FileInfo>[] {
                new Microsoft.Build.Framework.TaskItem<FileInfo>(new FileInfo(path1)),
                new Microsoft.Build.Framework.TaskItem<FileInfo>(new FileInfo(path2))
            });
        }

        [Fact]
        public void NetTaskHostTransportsTaskItemFileInfoArrayAsOrdinaryTaskItems()
        {
            TaskHostTask task = UseNetTaskHost();
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp\file1.txt" : "/tmp/file1.txt";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\temp\file2.txt" : "/tmp/file2.txt";
            var parameters = GetStandardParametersDictionary(true);
            parameters["TaskItemFileInfoArrayParam"] = ($"{path1};{path2}", ElementLocation.Create("foo.proj"));

            _host.SetTaskParameters(parameters).ShouldBeTrue();

            task.RequiresParameterConversion.ShouldBeTrue();
            ITaskItem[] items = GetSetParameters(task)["TaskItemFileInfoArrayParam"].ShouldBeOfType<ITaskItem[]>();
            items.Select(item => item.ItemSpec).ShouldBe([path1, path2]);
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemFileInfoArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemFileInfoArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<DirectoryInfo> Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;DirectoryInfo&gt; parameter with a valid directory path works.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoParam()
        {
            string dirPath = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            ValidateTaskParameter("TaskItemDirectoryInfoParam", dirPath, new Microsoft.Build.Framework.TaskItem<DirectoryInfo>(new DirectoryInfo(dirPath)));
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoParam", "@(NonExistentItem)");
        }

        #endregion

        #region TaskItem<DirectoryInfo> Array Params

        /// <summary>
        /// Validate that setting a TaskItem&lt;DirectoryInfo&gt; array with a single value sets the correct value.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoArrayParam()
        {
            string dirPath = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            ValidateTaskParameterArray("TaskItemDirectoryInfoArrayParam", dirPath, new Microsoft.Build.Framework.TaskItem<DirectoryInfo>[] { new Microsoft.Build.Framework.TaskItem<DirectoryInfo>(new DirectoryInfo(dirPath)) });
        }

        /// <summary>
        /// Validate that setting a TaskItem&lt;DirectoryInfo&gt; array with multiple values sets the correct values.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoArrayParamMultiple()
        {
            string path1 = NativeMethodsShared.IsWindows ? @"C:\temp" : "/tmp";
            string path2 = NativeMethodsShared.IsWindows ? @"C:\Windows" : "/usr";
            ValidateTaskParameterArray("TaskItemDirectoryInfoArrayParam", path1 + ";" + path2, new Microsoft.Build.Framework.TaskItem<DirectoryInfo>[] {
                new Microsoft.Build.Framework.TaskItem<DirectoryInfo>(new DirectoryInfo(path1)),
                new Microsoft.Build.Framework.TaskItem<DirectoryInfo>(new DirectoryInfo(path2))
            });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetTaskItemDirectoryInfoArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("TaskItemDirectoryInfoArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region ITaskItem Params

        /// <summary>
        /// Validate that setting an item with an item list evaluating to one item sets the value appropriately, including metadata.
        /// </summary>
        [Fact]
        public void TestSetItemParamSingle()
        {
            ValidateTaskParameterItem("ItemParam", "@(ItemListContainingOneItem)", _oneItem[0]);
        }

        /// <summary>
        /// Validate that setting an item with an item list evaluating to two items sets the value appropriately, including metadata.
        /// </summary>
        [Fact]
        public void TestSetItemParamDouble()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ValidateTaskParameterItems("ItemParam", "@(ItemListContainingTwoItems)", _twoItems);
            });
        }
        /// <summary>
        /// Validate that setting an item with a string results in an item with the evaluated include set to the string.
        /// </summary>
        [Fact]
        public void TestSetItemParamString()
        {
            ValidateTaskParameterItem("ItemParam", "MyItemName");
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("ItemParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a property which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("ItemParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemParamEmptyItem()
        {
            ValidateTaskParameterNotSet("ItemParam", "@(NonExistentItem)");
        }

        #endregion

        #region ITaskItem Array Params

        /// <summary>
        /// Validate that setting an item array using an item list containing one item sets a single item.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamSingle()
        {
            ValidateTaskParameterItems("ItemArrayParam", "@(ItemListContainingOneItem)", _oneItem);
        }

        /// <summary>
        /// Validate that setting an item array using an item list containing two items sets both items.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamDouble()
        {
            ValidateTaskParameterItems("ItemArrayParam", "@(ItemListContainingTwoItems)", _twoItems);
        }

        /// <summary>
        /// Validate that setting an item array with
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamString()
        {
            ValidateTaskParameterItems("ItemArrayParam", "MyItemName");
        }

        /// <summary>
        /// Validate that setting an item array with a list with multiple values creates multiple items.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamTwoStrings()
        {
            ValidateTaskParameterItems("ItemArrayParam", "MyItemName;MyOtherItemName", new string[] { "MyItemName", "MyOtherItemName" });
        }

        /// <summary>
        /// Validate that setting the parameter with an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamEmptyAttribute()
        {
            ValidateTaskParameterNotSet("ItemArrayParam", "");
        }

        /// <summary>
        /// Validate that setting the parameter with a parameter which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamEmptyProperty()
        {
            ValidateTaskParameterNotSet("ItemArrayParam", "$(NonExistentProperty)");
        }

        /// <summary>
        /// Validate that setting the parameter with an item which evaluates to an empty value does not cause it to be set.
        /// </summary>
        [Fact]
        public void TestSetItemArrayParamEmptyItem()
        {
            ValidateTaskParameterNotSet("ItemArrayParam", "@(NonExistentItem)");
        }

        #endregion

        #region Execute Tests

        /// <summary>
        /// Tests that successful execution returns true.
        /// </summary>
        [Fact]
        public void TestExecuteTrue()
        {
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
            parameters["ExecuteReturnParam"] = ("true", ElementLocation.Create("foo.proj"));

            Assert.True(_host.SetTaskParameters(parameters));

            bool executeValue = _host.Execute();

            Assert.True(executeValue);
        }

        /// <summary>
        /// Tests that unsuccessful execution returns false.
        /// </summary>
        [Fact]
        public void TestExecuteFalse()
        {
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
            parameters["ExecuteReturnParam"] = ("false", ElementLocation.Create("foo.proj"));

            Assert.True(_host.SetTaskParameters(parameters));

            bool executeValue = _host.Execute();

            Assert.False(executeValue);
        }

        /// <summary>
        /// Tests that when Execute throws, the exception bubbles up.
        /// </summary>
        [Fact]
        public void TestExecuteThrow()
        {
            Assert.Throws<IndexOutOfRangeException>(() =>
            {
                var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
                parameters["ExecuteReturnParam"] = ("false", ElementLocation.Create("foo.proj"));

                ((TaskBuilderTestTask)_host.TaskInstance).ThrowOnExecute = true;

                Assert.True(_host.SetTaskParameters(parameters));

                _host.Execute();
            });
        }
        #endregion

        #region Bool Outputs

        /// <summary>
        /// Validate that boolean output to an item produces the correct evaluated include.
        /// </summary>
        [Fact]
        public void TestOutputBoolToItem()
        {
            SetTaskParameter("BoolParam", "true");
            ValidateOutputItem("BoolOutput", "True");
        }

        /// <summary>
        /// Validate that boolean output to a property produces the correct evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputBoolToProperty()
        {
            SetTaskParameter("BoolParam", "true");
            ValidateOutputProperty("BoolOutput", "True");
        }

        /// <summary>
        /// Validate that boolean array output to an item  array produces the correct evaluated includes.
        /// </summary>
        [Fact]
        public void TestOutputBoolArrayToItems()
        {
            SetTaskParameter("BoolArrayParam", "false;true");
            ValidateOutputItems("BoolArrayOutput", new string[] { "False", "True" });
        }

        /// <summary>
        /// Validate that boolean array output to an item produces the correct semi-colon-delimited evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputBoolArrayToProperty()
        {
            SetTaskParameter("BoolArrayParam", "false;true");
            ValidateOutputProperty("BoolArrayOutput", "False;True");
        }

        #endregion

        #region Int Outputs

        /// <summary>
        /// Validate that an int output to an item produces the correct evaluated include
        /// </summary>
        [Fact]
        public void TestOutputIntToItem()
        {
            SetTaskParameter("IntParam", "42");
            ValidateOutputItem("IntOutput", "42");
        }

        /// <summary>
        /// Validate that an int output to an property produces the correct evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputIntToProperty()
        {
            SetTaskParameter("IntParam", "42");
            ValidateOutputProperty("IntOutput", "42");
        }

        /// <summary>
        /// Validate that an int array output to an item produces the correct evaluated includes.
        /// </summary>
        [Fact]
        public void TestOutputIntArrayToItems()
        {
            SetTaskParameter("IntArrayParam", "42;99");
            ValidateOutputItems("IntArrayOutput", new string[] { "42", "99" });
        }

        /// <summary>
        /// Validate that an int array output to a property produces the correct semi-colon-delimited evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputIntArrayToProperty()
        {
            SetTaskParameter("IntArrayParam", "42;99");
            ValidateOutputProperty("IntArrayOutput", "42;99");
        }

        #endregion

        #region String Outputs

        /// <summary>
        /// Validate that a string output to an item produces the correct evaluated include.
        /// </summary>
        [Fact]
        public void TestOutputStringToItem()
        {
            SetTaskParameter("StringParam", "FOO");
            ValidateOutputItem("StringOutput", "FOO");
        }

        /// <summary>
        /// Validate that a string output to a property produces the correct evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputStringToProperty()
        {
            SetTaskParameter("StringParam", "FOO");
            ValidateOutputProperty("StringOutput", "FOO");
        }

        /// <summary>
        /// Validate that an empty string output overwrites the property value
        /// </summary>
        [Fact]
        public void TestOutputEmptyStringToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("EmptyStringOutput", String.Empty);
        }

        /// <summary>
        /// Validate that an empty string array output overwrites the property value
        /// </summary>
        [Fact]
        public void TestOutputEmptyStringArrayToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("EmptyStringArrayOutput", String.Empty);
        }

        /// <summary>
        /// A string output returning null should not cause any property set.
        /// </summary>
        [Fact]
        public void TestOutputNullStringToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("NullStringOutput", "initialvalue");
        }

        /// <summary>
        /// A string output returning null should not cause any property set.
        /// </summary>
        [Fact]
        public void TestOutputNullITaskItemToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("NullITaskItemOutput", "initialvalue");
        }

        /// <summary>
        /// A string output returning null should not cause any property set.
        /// </summary>
        [Fact]
        public void TestOutputNullStringArrayToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("NullStringArrayOutput", "initialvalue");
        }

        /// <summary>
        /// A string output returning null should not cause any property set.
        /// </summary>
        [Fact]
        public void TestOutputNullITaskItemArrayToProperty()
        {
            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));
            ValidateOutputProperty("NullITaskItemArrayOutput", "initialvalue");
        }

        /// <summary>
        /// Validate that a string array output to an item produces the correct evaluated includes.
        /// </summary>
        [Fact]
        public void TestOutputStringArrayToItems()
        {
            SetTaskParameter("StringArrayParam", "FOO;bar");
            ValidateOutputItems("StringArrayOutput", new string[] { "FOO", "bar" });
        }

        /// <summary>
        /// Validate that a string array output to a property produces the correct semi-colon-delimited evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputStringArrayToProperty()
        {
            SetTaskParameter("StringArrayParam", "FOO;bar");
            ValidateOutputProperty("StringArrayOutput", "FOO;bar");
        }

        #endregion

        #region Task host value type outputs

        [Fact]
        public void TaskHostValueTypeArrayPreservesNullOutputPropertySemantics()
        {
            TaskHostTask task = UseMetadataLoadedNetTaskHost(out _);
            FileInfo first = new(Path.Combine(Path.GetTempPath(), "a.txt"));
            FileInfo second = new(Path.Combine(Path.GetTempPath(), "b.txt"));

            ValidateTaskHostValueTypeArrayOutputProperty(
                task,
                [first, null, second],
                $"{first.FullName};{second.FullName}");
            ValidateTaskHostValueTypeArrayOutputProperty(
                task,
                [null, null],
                "initialvalue");
            ValidateTaskHostValueTypeArrayOutputProperty(
                task,
                Array.Empty<FileInfo>(),
                string.Empty);
        }

        #endregion

        #region Item Outputs

        /// <summary>
        /// Validate that an item output to an item replicates the item, with metadata
        /// </summary>
        [Fact]
        public void TestOutputItemToItem()
        {
            SetTaskParameter("ItemParam", "@(ItemListContainingOneItem)");
            ValidateOutputItems("ItemOutput", _oneItem);
        }

        /// <summary>
        /// Validate than an item output to a property produces the correct evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputItemToProperty()
        {
            SetTaskParameter("ItemParam", "@(ItemListContainingOneItem)");
            ValidateOutputProperty("ItemOutput", _oneItem[0].ItemSpec);
        }

        /// <summary>
        /// Validate that an item array output to an item replicates the items, with metadata.
        /// </summary>
        [Fact]
        public void TestOutputItemArrayToItems()
        {
            SetTaskParameter("ItemArrayParam", "@(ItemListContainingTwoItems)");
            ValidateOutputItems("ItemArrayOutput", _twoItems);
        }

        /// <summary>
        /// Validate that a null entry in a task item array output is ignored while preserving item order and metadata.
        /// </summary>
        [Fact]
        public void TestOutputItemArrayWithNullToItems()
        {
            SetTaskParameter("ItemArrayParam", "@(ItemListContainingTwoItems)");

            _host.GatherTaskOutputs("ItemArrayWithNullOutput", ElementLocation.Create(".", 1, 1), true, "output").ShouldBeTrue();
            _outputsReadFromTask.ShouldContainKey("ItemArrayWithNullOutput");

            ICollection<ProjectItemInstance> outputItems = _bucket.Lookup.GetItems("output");
            outputItems.Count.ShouldBe(_twoItems.Length);

            int index = 0;
            foreach (ProjectItemInstance outputItem in outputItems)
            {
                TaskItemComparer.Instance.Compare(_twoItems[index], new TaskItem(outputItem)).ShouldBe(0);
                index++;
            }
        }

        /// <summary>
        /// Validate that an item array output to a property produces the correct semi-colon-delimited evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputItemArrayToProperty()
        {
            SetTaskParameter("ItemArrayParam", "@(ItemListContainingTwoItems)");
            ValidateOutputProperty("ItemArrayOutput", String.Concat(_twoItems[0].ItemSpec, ";", _twoItems[1].ItemSpec));
        }

        #endregion

        #region TaskItem<T> Outputs

        /// <summary>
        /// Validate that a TaskItem&lt;int&gt; output to an item produces the correct evaluated include.
        /// </summary>
        [Fact]
        public void TestOutputTaskItemIntToItem()
        {
            SetTaskParameter("TaskItemIntParam", "42");
            ValidateOutputItem("TaskItemIntOutput", "42");
        }

        /// <summary>
        /// Validate that a TaskItem&lt;int&gt; output to a property produces the correct evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputTaskItemIntToProperty()
        {
            SetTaskParameter("TaskItemIntParam", "42");
            ValidateOutputProperty("TaskItemIntOutput", "42");
        }

        /// <summary>
        /// Validate that a TaskItem&lt;int&gt; array output to items produces the correct evaluated includes.
        /// </summary>
        [Fact]
        public void TestOutputTaskItemIntArrayToItems()
        {
            SetTaskParameter("TaskItemIntArrayParam", "42;99");
            ValidateOutputItems("TaskItemIntArrayOutput", new string[] { "42", "99" });
        }

        /// <summary>
        /// Validate that a TaskItem&lt;int&gt; array output to a property produces the correct semi-colon-delimited evaluated value.
        /// </summary>
        [Fact]
        public void TestOutputTaskItemIntArrayToProperty()
        {
            SetTaskParameter("TaskItemIntArrayParam", "42;99");
            ValidateOutputProperty("TaskItemIntArrayOutput", "42;99");
        }

        #endregion

        #region Other Output Tests

        /// <summary>
        /// Attempts to gather outputs into an item list from an string task parameter that
        /// returns an empty string. This should be a no-op.
        /// </summary>
        [Fact]
        public void TestEmptyStringInStringArrayParameterIntoItemList()
        {
            SetTaskParameter("StringArrayParam", "");
            ValidateOutputItems("StringArrayOutput", Array.Empty<ITaskItem>());
        }

        /// <summary>
        /// Attempts to gather outputs into an item list from an string task parameter that
        /// returns an empty string. This should be a no-op.
        /// </summary>
        [Fact]
        public void TestEmptyStringParameterIntoItemList()
        {
            SetTaskParameter("StringParam", "");
            ValidateOutputItems("StringOutput", Array.Empty<ITaskItem>());
        }

        /// <summary>
        /// Attempts to gather outputs from a null task parameter of type "ITaskItem[]".  This should succeed.
        /// </summary>
        [Fact]
        public void TestNullITaskItemArrayParameter()
        {
            ValidateOutputItems("ItemArrayNullOutput", Array.Empty<ITaskItem>());
        }

        /// <summary>
        /// Attempts to gather outputs from a task parameter of type "ArrayList".  This should fail.
        /// </summary>
        [Fact]
        public void TestArrayListParameter()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ValidateOutputItems("ArrayListOutput", Array.Empty<ITaskItem>());
            });
        }
        /// <summary>
        /// Attempts to gather outputs from a non-existent output.  This should fail.
        /// </summary>
        [Fact]
        public void TestNonexistantOutput()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                Assert.False(_host.GatherTaskOutputs("NonExistentOutput", ElementLocation.Create(".", 1, 1), true, "output"));
            });
        }
        /// <summary>
        /// object[] should not be a supported output type.
        /// </summary>
        [Fact]
        public void TestOutputObjectArrayToProperty()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                ValidateOutputProperty("ObjectArrayOutput", "");
            });
        }
        #endregion

        #region Other Tests

        /// <summary>
        /// Test that cleanup for task clears out the task instance.
        /// </summary>
        [Fact]
        public void TestCleanupForTask()
        {
            _host.CleanupForBatch();
            Assert.NotNull((_host as TaskExecutionHost)._UNITTESTONLY_TaskFactoryWrapper);
            _host.CleanupForTask();
            Assert.Null((_host as TaskExecutionHost)._UNITTESTONLY_TaskFactoryWrapper);
        }

        [Fact]
        public void MultiThreadedBuildRejectsUnsupportedFactoryWithAttributedTask()
        {
            using TestEnvironment env = TestEnvironment.Create(_output);
            env.SetEnvironmentVariable("MSBUILDFORCEINLINETASKFACTORIESOUTOFPROC", null);
            using TaskExecutionHost host = new(new MockHost(new BuildParameters { MultiThreaded = true }));
            var factory = new UnsupportedAttributedTaskFactory();
            var loadedType = new LoadedType(
                factory.GetType(),
                AssemblyLoadInfo.Create(null, factory.GetType().Assembly.Location),
                factory.GetType().Assembly,
                typeof(ITaskFactory));
            host._UNITTESTONLY_TaskFactoryWrapper = new TaskFactoryWrapper(
                factory, loadedType, nameof(AttributedFactoryTask), TaskHostParameters.Empty);
            var targetContext = new TargetLoggingContext(
                _loggingService, new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));
            host.InitializeForTask(
                this,
                targetContext,
                CreateTestProject(),
                nameof(AttributedFactoryTask),
                ElementLocation.Create("factory.proj", 1, 1),
                null,
                false,
                "factory.proj",
#if FEATURE_APPDOMAIN
                null,
#endif
                null,
                false,
                CancellationToken.None,
                TaskEnvironmentHelper.CreateForTest());
            host.FindTask(TaskHostParameters.Empty).taskFactoryWrapper.ShouldNotBeNull();

            host.InitializeForBatch(
                new TaskLoggingContext(_loggingService, targetContext.BuildEventContext),
                _bucket,
                TaskHostParameters.Empty,
                scheduledNodeId: 1).ShouldBeFalse();

            factory.CreateTaskCalls.ShouldBe(0);
            _logger.Errors.ShouldHaveSingleItem().Message.ShouldBe(
                ResourceUtilities.FormatResourceStringStripCodeAndKeyword(
                    "CustomTaskFactoryOutOfProcNotSupported",
                    factory.FactoryName,
                    nameof(AttributedFactoryTask)));
        }

        [MSBuildMultiThreadableTask]
        private sealed class AttributedFactoryTask : Utilities.Task
        {
            public override bool Execute() => true;
        }

        private sealed class UnsupportedAttributedTaskFactory : ITaskFactory
        {
            public string FactoryName => nameof(UnsupportedAttributedTaskFactory);
            public Type TaskType => typeof(AttributedFactoryTask);
            public int CreateTaskCalls { get; private set; }

            public bool Initialize(
                string taskName,
                IDictionary<string, TaskPropertyInfo> parameterGroup,
                string taskBody,
                IBuildEngine taskFactoryLoggingHost) => true;

            public TaskPropertyInfo[] GetTaskParameters() => [];

            public ITask CreateTask(IBuildEngine taskFactoryLoggingHost)
            {
                CreateTaskCalls++;
                return new AttributedFactoryTask();
            }

            public void CleanupTask(ITask task)
            {
            }
        }

        /// <summary>
        /// Test that a using task which specifies an invalid assembly produces an exception.
        /// </summary>
        [Fact]
        public void TestTaskResolutionFailureWithUsingTask()
        {
            Assert.Throws<InvalidProjectFileException>(() =>
            {
                using var host = new TaskExecutionHost();
                TargetLoggingContext tlc = new TargetLoggingContext(_loggingService, new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));

                ProjectInstance project = CreateTestProject();
                host.InitializeForTask(
                    this,
                    tlc,
                    project,
                    "TaskWithMissingAssembly",
                    ElementLocation.Create("none", 1, 1),
                    this,
                    false,
                    projectFile: "proj.proj",
#if FEATURE_APPDOMAIN
                    null,
#endif
                    null,
                    false,
                    CancellationToken.None,
                    TaskEnvironmentHelper.CreateForTest());
                host.FindTask(TaskHostParameters.Empty);
                host.InitializeForBatch(new TaskLoggingContext(_loggingService, tlc.BuildEventContext), _bucket, TaskHostParameters.Empty, scheduledNodeId: 1);
            });
        }
        /// <summary>
        /// Test that specifying a task with no using task logs an error, but does not throw.
        /// </summary>
        [Fact]
        public void TestTaskResolutionFailureWithNoUsingTask()
        {
            using var host = new TaskExecutionHost();
            TargetLoggingContext tlc = new TargetLoggingContext(_loggingService, new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));

            ProjectInstance project = CreateTestProject();
            host.InitializeForTask(
                this,
                tlc,
                project,
                "TaskWithNoUsingTask",
                ElementLocation.Create("none", 1, 1),
                this,
                false,
                projectFile: "proj.proj",
#if FEATURE_APPDOMAIN
                null,
#endif
                null,
                false,
                CancellationToken.None,
                TaskEnvironmentHelper.CreateForTest());

            host.FindTask(TaskHostParameters.Empty);
            host.InitializeForBatch(new TaskLoggingContext(_loggingService, tlc.BuildEventContext), _bucket, TaskHostParameters.Empty, scheduledNodeId: 1);
            _logger.AssertLogContains("MSB4036");
        }

        /// <summary>
        /// In a trimmed / Native AOT host, reflective task loading/execution is disabled
        /// (EnableReflectiveTaskExecution is substituted false). FindTask - the leaf that loads a task
        /// factory/type by reflection - must fail observably with a reported project error (MSB4283)
        /// rather than crashing in reflection, so the host can detect the unsupported path and fall back
        /// to a JIT MSBuild.
        /// </summary>
        [Fact]
        public void ReflectiveTaskExecutionDisabledFailsObservably()
        {
            bool switchWasSet = AppContext.TryGetSwitch("Microsoft.Build.EnableReflectiveTaskExecution", out bool originalValue);
            try
            {
                AppContext.SetSwitch("Microsoft.Build.EnableReflectiveTaskExecution", false);

                using var host = new TaskExecutionHost();
                TargetLoggingContext tlc = new TargetLoggingContext(_loggingService, new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));

                ProjectInstance project = CreateTestProject();
                host.InitializeForTask(
                    this,
                    tlc,
                    project,
                    "TaskWithNoUsingTask",
                    ElementLocation.Create("none", 1, 1),
                    this,
                    false,
                    projectFile: "proj.proj",
#if FEATURE_APPDOMAIN
                    null,
#endif
                    null,
                    false,
                    CancellationToken.None,
                    TaskEnvironmentHelper.CreateForTest());

                InvalidProjectFileException exception = Assert.Throws<InvalidProjectFileException>(() => host.FindTask(TaskHostParameters.Empty));
                exception.ErrorCode.ShouldBe("MSB4283");
            }
            finally
            {
                // AppContext switches cannot be returned to "unset"; restore the prior value (the default
                // is enabled when unset) so other tests keep reflective task execution on.
                AppContext.SetSwitch("Microsoft.Build.EnableReflectiveTaskExecution", !switchWasSet || originalValue);
            }
        }

        /// <summary>
        /// https://github.com/dotnet/msbuild/issues/8864
        /// </summary>
        [Fact]
        public void TestTaskDictionaryOutputItems()
        {
            string customTaskPath = Assembly.GetExecutingAssembly().Location;
            MockLogger ml = ObjectModelHelpers.BuildProjectExpectSuccess($"""
                    <Project ToolsVersion=`msbuilddefaulttoolsversion` xmlns=`msbuildnamespace`>
                        <UsingTask TaskName=`TaskThatReturnsDictionaryTaskItem` AssemblyFile=`{customTaskPath}`/>
                        <Target Name=`Build`>
                           <TaskThatReturnsDictionaryTaskItem Key="a" Value="b">
                                <Output TaskParameter="DictionaryTaskItemOutput" ItemName="Outputs"/>
                            </TaskThatReturnsDictionaryTaskItem>
                        </Target>
                    </Project>
                """);
            ml.AssertLogContains("a=b");
        }

        [ActiveIssue("https://github.com/dotnet/msbuild/issues/14459")]
        [Theory]
        [InlineData(typeof(OutOfMemoryException), true)]
        [InlineData(typeof(ArgumentException), false)]
        public void TaskExceptionHandlingTest(Type exceptionType, bool isCritical)
        {
            string testExceptionMessage = "Test Message";
            string customTaskPath = Assembly.GetExecutingAssembly().Location;
            MockLogger ml = new MockLogger() { AllowTaskCrashes = true };

            using TestEnvironment env = TestEnvironment.Create();
            var debugFolder = env.CreateFolder();
            // inject the location for failure logs - not to interact with other tests
            var transientEnvVar = env.SetEnvironmentVariable("MSBUILDDEBUGPATH", debugFolder.Path);
            // Force initing the DebugPath from the env var - as we need it to be unique for those tests.
            // The ProjectCacheTests DataMemberAttribute usages (specifically SuccessfulGraphsWithBuildParameters) lead
            //  to the DebugPath being set before this test runs - and hence the env var is ignored.
            DebugUtils.SetDebugPath();

            ObjectModelHelpers.BuildProjectExpectFailure($"""
                     <Project ToolsVersion=`msbuilddefaulttoolsversion` xmlns=`msbuildnamespace`>
                         <UsingTask TaskName=`TaskThatThrows` AssemblyFile=`{customTaskPath}`/>
                         <Target Name=`Build`>
                            <TaskThatThrows ExceptionType="{exceptionType.ToString()}" ExceptionMessage="{testExceptionMessage}">
                             </TaskThatThrows>
                         </Target>
                     </Project>
                  """,
                ml);
            // 'This is an unhandled exception from a task'
            ml.AssertLogContains("MSB4018");
            // 'An internal failure occurred while running MSBuild'
            ml.AssertLogDoesntContain("MSB1025");
            // 'This is an unhandled error in MSBuild'
            ml.AssertLogDoesntContain(ResourceUtilities.FormatResourceStringIgnoreCodeAndKeyword("UnhandledMSBuildError", string.Empty));
            ml.AssertLogContains(testExceptionMessage);

            File.Exists(DebugUtils.DumpFilePath).ShouldBe(isCritical, $"{DebugUtils.DumpFilePath} expected to exist: {isCritical}");

            if (isCritical)
            {
                FileUtilities.DeleteNoThrow(DebugUtils.DumpFilePath);
            }

            // Reset DebugPath to not affect other tests
            transientEnvVar.Revert();
            DebugUtils.SetDebugPath();
        }

        [Fact]
        public void TestTaskParameterLogging()
        {
            string customTaskPath = Assembly.GetExecutingAssembly().Location;
            MockLogger ml = ObjectModelHelpers.BuildProjectExpectSuccess($"""
                    <Project>
                        <UsingTask TaskName=`TaskThatReturnsDictionaryTaskItem` AssemblyFile=`{customTaskPath}`/>
                        <ItemGroup>
                            <MyItem Include="item1"/>
                            <MyItem Include="item2"/>
                        </ItemGroup>
                        <Target Name=`Build`>
                           <TaskThatReturnsDictionaryTaskItem Key="a" Value="b" AdditionalParameters="@(MyItem)" />
                        </Target>
                    </Project>
                """);

            // Each parameter should be logged as TaskParameterEvent.
            ml.TaskParameterEvents.Count.ShouldBe(3);
            IList<string> messages = ml.TaskParameterEvents.Select(e => e.Message).ToList();
            messages.ShouldContain($"{ItemGroupLoggingHelper.TaskParameterPrefix}Key=a");
            messages.ShouldContain($"{ItemGroupLoggingHelper.TaskParameterPrefix}Value=b");
            messages.ShouldContain($"{ItemGroupLoggingHelper.TaskParameterPrefix}\n    AdditionalParameters=\n        item1\n        item2");

            // Parameters should not be logged as messages.
            messages = ml.BuildMessageEvents.Select(e => e.Message).ToList();
            messages.ShouldNotContain(m => m.StartsWith(ItemGroupLoggingHelper.TaskParameterPrefix));
        }

        #endregion

        #region ITestTaskHost Members
#pragma warning disable xUnit1013

        /// <summary>
        /// Records that a parameter was set on the task.
        /// </summary>
        public void ParameterSet(string parameterName, object valueSet)
        {
            _parametersSetOnTask[parameterName] = valueSet;
        }

        /// <summary>
        /// Records that an output was read from the task.
        /// </summary>
        public void OutputRead(string parameterName, object actualValue)
        {
            _outputsReadFromTask[parameterName] = actualValue;
        }

        #endregion

        #region IBuildEngine2 Members

        /// <summary>
        /// Unused.
        /// </summary>
        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs, string toolsVersion)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public bool BuildProjectFilesInParallel(string[] projectFileNames, string[] targetNames, IDictionary[] globalProperties, IDictionary[] targetOutputsPerProject, string[] toolsVersion, bool useResultsCache, bool unloadProjectsOnCompletion)
        {
            throw new NotImplementedException();
        }

        #endregion

        #region IBuildEngine Members

        /// <summary>
        /// Unused.
        /// </summary>
        public void LogErrorEvent(BuildErrorEventArgs e)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public void LogWarningEvent(BuildWarningEventArgs e)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public void LogMessageEvent(BuildMessageEventArgs e)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public void LogCustomEvent(CustomBuildEventArgs e)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Unused.
        /// </summary>
        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs)
        {
            throw new NotImplementedException();
        }

#pragma warning restore xUnit1013
        #endregion

        #region Validation Routines

        /// <summary>
        /// Initialize the host object
        /// </summary>
        private void InitializeHost()
        {
            _loggingService = LoggingService.CreateLoggingService(LoggerMode.Synchronous, 1);
            _logger = new MockLogger(_output);
            _loggingService.RegisterLogger(_logger);
            _host = new TaskExecutionHost();
            TargetLoggingContext tlc = new TargetLoggingContext(_loggingService, new BuildEventContext(1, 1, BuildEventContext.InvalidProjectContextId, 1));

            // Set up a temporary project and add some items to it.
            ProjectInstance project = CreateTestProject();

            TypeLoader typeLoader = TypeLoader.Create<ITaskFactory>();
#if !FEATURE_ASSEMBLYLOADCONTEXT
            AssemblyLoadInfo loadInfo = AssemblyLoadInfo.Create(Assembly.GetAssembly(typeof(TaskBuilderTestTask.TaskBuilderTestTaskFactory)).FullName, null);
#else
            AssemblyLoadInfo loadInfo = AssemblyLoadInfo.Create(typeof(TaskBuilderTestTask.TaskBuilderTestTaskFactory).FullName, null);
#endif
            LoadedType loadedType = new LoadedType(typeof(TaskBuilderTestTask.TaskBuilderTestTaskFactory), loadInfo, typeof(TaskBuilderTestTask.TaskBuilderTestTaskFactory).Assembly, typeof(ITaskItem));

            TaskBuilderTestTask.TaskBuilderTestTaskFactory taskFactory = new TaskBuilderTestTask.TaskBuilderTestTaskFactory();
            string taskName = "TaskBuilderTestTask";
            (_host as TaskExecutionHost)._UNITTESTONLY_TaskFactoryWrapper = new TaskFactoryWrapper(taskFactory, loadedType, taskName, TaskHostParameters.Empty);
            _host.InitializeForTask(
                this,
                tlc,
                project,
                taskName,
                ElementLocation.Create("none", 1, 1),
                this,
                false,
                projectFile: "proj.proj",
#if FEATURE_APPDOMAIN
                null,
#endif
                null,
                false,
                CancellationToken.None,
                TaskEnvironmentHelper.CreateForTest());

            ProjectTaskInstance taskInstance = project.Targets["foo"].Tasks.First();
            TaskLoggingContext talc = tlc.LogTaskBatchStarted(".", taskInstance, typeof(TaskBuilderTestTask.TaskBuilderTestTaskFactory).Assembly.GetName().FullName);

            ItemDictionary<ProjectItemInstance> itemsByName = new ItemDictionary<ProjectItemInstance>();

            ProjectItemInstance item = new ProjectItemInstance(project, "ItemListContainingOneItem", "a.cs", ".");
            item.SetMetadata("Culture", "fr-fr");
            itemsByName.Add(item);
            _oneItem = new ITaskItem[] { new TaskItem(item) };

            item = new ProjectItemInstance(project, "ItemListContainingTwoItems", "b.cs", ".");
            ProjectItemInstance item2 = new ProjectItemInstance(project, "ItemListContainingTwoItems", "c.cs", ".");
            item.SetMetadata("HintPath", "c:\\foo");
            item2.SetMetadata("HintPath", "c:\\bar");
            itemsByName.Add(item);
            itemsByName.Add(item2);
            _twoItems = new ITaskItem[] { new TaskItem(item), new TaskItem(item2) };

            _bucket = new ItemBucket(FrozenSet<string>.Empty, new Dictionary<string, string>(), new Lookup(itemsByName, new PropertyDictionary<ProjectPropertyInstance>()), 0);
            _bucket.Initialize(null);
            _host.FindTask(TaskHostParameters.Empty);
            _host.InitializeForBatch(talc, _bucket, TaskHostParameters.Empty, scheduledNodeId: 1);
            _parametersSetOnTask = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            _outputsReadFromTask = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateOutputItem(string outputName, string value)
        {
            Assert.True(_host.GatherTaskOutputs(outputName, ElementLocation.Create(".", 1, 1), true, "output"));
            Assert.True(_outputsReadFromTask.ContainsKey(outputName));

            Assert.Single(_bucket.Lookup.GetItems("output"));
            Assert.Equal(value, _bucket.Lookup.GetItems("output").First().EvaluatedInclude);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateOutputItems(string outputName, string[] values)
        {
            Assert.True(_host.GatherTaskOutputs(outputName, ElementLocation.Create(".", 1, 1), true, "output"));
            Assert.True(_outputsReadFromTask.ContainsKey(outputName));

            Assert.Equal(values.Length, _bucket.Lookup.GetItems("output").Count);
            for (int i = 0; i < values.Length; i++)
            {
                Assert.Equal(values[i], _bucket.Lookup.GetItems("output").ElementAt(i).EvaluatedInclude);
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateOutputItems(string outputName, ITaskItem[] values)
        {
            Assert.True(_host.GatherTaskOutputs(outputName, ElementLocation.Create(".", 1, 1), true, "output"));
            Assert.True(_outputsReadFromTask.ContainsKey(outputName));

            Assert.Equal(values.Length, _bucket.Lookup.GetItems("output").Count);
            for (int i = 0; i < values.Length; i++)
            {
                Assert.Equal(0, TaskItemComparer.Instance.Compare(values[i], new TaskItem(_bucket.Lookup.GetItems("output").ElementAt(i))));
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateOutputProperty(string outputName, string value)
        {
            Assert.True(_host.GatherTaskOutputs(outputName, ElementLocation.Create(".", 1, 1), false, "output"));
            Assert.True(_outputsReadFromTask.ContainsKey(outputName));

            Assert.NotNull(_bucket.Lookup.GetProperty("output"));
            Assert.Equal(value, _bucket.Lookup.GetProperty("output").EvaluatedValue);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameter(string parameterName, string value, object expectedValue)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            object actualValue = _parametersSetOnTask[parameterName];

            // Special handling for FileInfo and DirectoryInfo - compare FullName instead of object equality
            if (expectedValue is FileInfo expectedFileInfo && actualValue is FileInfo actualFileInfo)
            {
                Assert.Equal(expectedFileInfo.FullName, actualFileInfo.FullName);
            }
            else if (expectedValue is DirectoryInfo expectedDirInfo && actualValue is DirectoryInfo actualDirInfo)
            {
                Assert.Equal(expectedDirInfo.FullName, actualDirInfo.FullName);
            }
            // Special handling for TaskItem<FileInfo> and TaskItem<DirectoryInfo> - compare FullName through ItemSpec
            else if (expectedValue is ITaskItem<FileInfo> expectedTaskItemFileInfo && actualValue is ITaskItem<FileInfo> actualTaskItemFileInfo)
            {
                Assert.Equal(expectedTaskItemFileInfo.Value.FullName, actualTaskItemFileInfo.Value.FullName);
            }
            else if (expectedValue is ITaskItem<DirectoryInfo> expectedTaskItemDirInfo && actualValue is ITaskItem<DirectoryInfo> actualTaskItemDirInfo)
            {
                Assert.Equal(expectedTaskItemDirInfo.Value.FullName, actualTaskItemDirInfo.Value.FullName);
            }
            else
            {
                Assert.Equal(expectedValue, actualValue);
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterItem(string parameterName, string value)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            ITaskItem actualItem = _parametersSetOnTask[parameterName] as ITaskItem;
            Assert.Equal(value, actualItem.ItemSpec);
            Assert.Equal(BuiltInMetadata.MetadataCount, actualItem.MetadataCount);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterItem(string parameterName, string value, ITaskItem expectedItem)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            ITaskItem actualItem = _parametersSetOnTask[parameterName] as ITaskItem;
            Assert.Equal(0, TaskItemComparer.Instance.Compare(expectedItem, actualItem));
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterItems(string parameterName, string value)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            ITaskItem[] actualItems = _parametersSetOnTask[parameterName] as ITaskItem[];
            Assert.Single(actualItems);
            Assert.Equal(value, actualItems[0].ItemSpec);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterItems(string parameterName, string value, ITaskItem[] expectedItems)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            ITaskItem[] actualItems = _parametersSetOnTask[parameterName] as ITaskItem[];
            Assert.Equal(expectedItems.Length, actualItems.Length);

            for (int i = 0; i < expectedItems.Length; i++)
            {
                Assert.Equal(0, TaskItemComparer.Instance.Compare(expectedItems[i], actualItems[i]));
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterItems(string parameterName, string value, string[] expectedItems)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            ITaskItem[] actualItems = _parametersSetOnTask[parameterName] as ITaskItem[];
            Assert.Equal(expectedItems.Length, actualItems.Length);

            for (int i = 0; i < expectedItems.Length; i++)
            {
                Assert.Equal(expectedItems[i], actualItems[i].ItemSpec);
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterArray(string parameterName, string value, object expectedValue)
        {
            SetTaskParameter(parameterName, value);

            Assert.True(_parametersSetOnTask.ContainsKey(parameterName));

            Array expectedArray = expectedValue as Array;
            Array actualArray = _parametersSetOnTask[parameterName] as Array;

            Assert.Equal(expectedArray.Length, actualArray.Length);
            for (int i = 0; i < expectedArray.Length; i++)
            {
                object expected = expectedArray.GetValue(i);
                object actual = actualArray.GetValue(i);

                // Special handling for FileInfo and DirectoryInfo - compare FullName instead of object equality
                if (expected is FileInfo expectedFileInfo && actual is FileInfo actualFileInfo)
                {
                    Assert.Equal(expectedFileInfo.FullName, actualFileInfo.FullName);
                }
                else if (expected is DirectoryInfo expectedDirInfo && actual is DirectoryInfo actualDirInfo)
                {
                    Assert.Equal(expectedDirInfo.FullName, actualDirInfo.FullName);
                }
                // Special handling for TaskItem<FileInfo> and TaskItem<DirectoryInfo> - compare FullName through ItemSpec
                else if (expected is ITaskItem<FileInfo> expectedTaskItemFileInfo && actual is ITaskItem<FileInfo> actualTaskItemFileInfo)
                {
                    Assert.Equal(expectedTaskItemFileInfo.Value.FullName, actualTaskItemFileInfo.Value.FullName);
                }
                else if (expected is ITaskItem<DirectoryInfo> expectedTaskItemDirInfo && actual is ITaskItem<DirectoryInfo> actualTaskItemDirInfo)
                {
                    Assert.Equal(expectedTaskItemDirInfo.Value.FullName, actualTaskItemDirInfo.Value.FullName);
                }
                else
                {
                    Assert.Equal(expected, actual);
                }
            }
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void ValidateTaskParameterNotSet(string parameterName, string value)
        {
            SetTaskParameter(parameterName, value);
            Assert.False(_parametersSetOnTask.ContainsKey(parameterName));
        }

        #endregion

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private void SetTaskParameter(string parameterName, string value)
        {
            var parameters = GetStandardParametersDictionary(true);
            parameters[parameterName] = (value, ElementLocation.Create("foo.proj"));
            bool success = _host.SetTaskParameters(parameters);
            Assert.True(success);
        }

        /// <summary>
        /// Helper method for tests
        /// </summary>
        private Dictionary<string, (string, ElementLocation)> GetStandardParametersDictionary(bool returnParam)
        {
            var parameters = new Dictionary<string, (string, ElementLocation)>(StringComparer.OrdinalIgnoreCase);
            parameters["ExecuteReturnParam"] = (returnParam ? "true" : "false", ElementLocation.Create("foo.proj"));
            return parameters;
        }

        private TaskHostTask UsePreparedNetTaskHost()
            => UseNetTaskHost(new PreparedExternalTaskPlan(
                new TaskHostParameters("NET", architecture: null),
                "RemoteTask",
                "Remote.Tasks.dll",
                new TaskAssemblyReference.FilePath("Remote.Tasks.dll")));

        private TaskHostTask UseNetTaskHost(ExternalTaskPlan? plan = null)
        {
            var taskHostParameters = new TaskHostParameters(
                "NET",
                architecture: null,
                dotnetHostPath: null,
                msBuildAssemblyPath: null);
            LoadedType loadedType = _host._UNITTESTONLY_TaskFactoryWrapper.TaskFactoryLoadedType;
            var task = new TaskHostTask(
                ElementLocation.Create("foo.proj"),
                taskLoggingContext: null,
                buildComponentHost: null,
                plan: plan ?? LegacyExternalTaskPlan.FromTaskType(taskHostParameters, loadedType.Type, loadedType.Assembly.AssemblyLocation),
                allowNodeReuse: false,
                forwardConsoleOutput: false,
                projectFile: "proj.proj",
#if FEATURE_APPDOMAIN
                appDomainSetup: null,
#endif
                hostServices: null,
                scheduledNodeId: 1,
                taskEnvironment: TaskEnvironmentHelper.CreateForTest());
            typeof(TaskExecutionHost)
                .GetProperty(nameof(TaskExecutionHost.TaskInstance), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(_host, task);
            return task;
        }

        private void ValidateTaskHostValueTypeArrayOutputProperty(
            TaskHostTask task,
            FileInfo[] output,
            string expectedPropertyValue)
        {
            TaskParameter parameter = new(output);
            ((ITranslatable)parameter).Translate(TranslationHelpers.GetWriteTranslator());
            GetSetParameters(task)[nameof(RequiredByteEnumArrayTask.Files)] =
                TaskParameter.FactoryForDeserialization(TranslationHelpers.GetReadTranslator());

            _bucket.Lookup.SetProperty(ProjectPropertyInstance.Create("output", "initialvalue"));

            _host.GatherTaskOutputs(
                nameof(RequiredByteEnumArrayTask.Files),
                ElementLocation.Create(".", 1, 1),
                outputTargetIsItem: false,
                "output").ShouldBeTrue();
            _bucket.Lookup.GetProperty("output").EvaluatedValue.ShouldBe(expectedPropertyValue);
        }

        private TaskHostTask UseMetadataLoadedNetTaskHost(
            out LoadedType loadedType,
            bool useMatrixParameter = false)
        {
            loadedType = TypeLoader.Create<ITask>().Load(
                typeof(RequiredByteEnumArrayTask).FullName,
                AssemblyLoadInfo.Create(null, typeof(RequiredByteEnumArrayTask).Assembly.Location),
                logWarning: (_, _) => { },
                useTaskHost: true,
                taskHostParamsMatchCurrentProc: false);
            loadedType.ShouldNotBeNull();

            var factory = new RequiredByteEnumArrayTaskFactory(useMatrixParameter);
            _host._UNITTESTONLY_TaskFactoryWrapper = new TaskFactoryWrapper(
                factory,
                loadedType,
                nameof(RequiredByteEnumArrayTask),
                TaskHostParameters.Empty);

            return UseNetTaskHost();
        }

        private static IDictionary<string, object> GetSetParameters(TaskHostTask task) =>
            (IDictionary<string, object>)typeof(TaskHostTask)
                .GetField("_setParameters", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(task);

        private sealed class RequiredByteEnumArrayTaskFactory : ITaskFactory
        {
            private readonly bool _useMatrixParameter;

            public RequiredByteEnumArrayTaskFactory(bool useMatrixParameter = false)
            {
                _useMatrixParameter = useMatrixParameter;
            }

            public string FactoryName => nameof(RequiredByteEnumArrayTaskFactory);

            public Type TaskType => typeof(RequiredByteEnumArrayTask);

            public bool Initialize(
                string taskName,
                IDictionary<string, TaskPropertyInfo> parameterGroup,
                string taskBody,
                IBuildEngine taskFactoryLoggingHost) => true;

            public TaskPropertyInfo[] GetTaskParameters()
            {
                if (_useMatrixParameter)
                {
                    return [CreateTaskPropertyInfo(nameof(RequiredByteEnumArrayTask.Matrix))];
                }

                return
                [
                    CreateTaskPropertyInfo(nameof(RequiredByteEnumArrayTask.Values)),
                    CreateTaskPropertyInfo(nameof(RequiredByteEnumArrayTask.Files)),
                ];
            }

            public ITask CreateTask(IBuildEngine taskFactoryLoggingHost) => new RequiredByteEnumArrayTask();

            public void CleanupTask(ITask task)
            {
            }

            private static TaskPropertyInfo CreateTaskPropertyInfo(string propertyName)
            {
                PropertyInfo property = typeof(RequiredByteEnumArrayTask).GetProperty(propertyName);
                return new TaskPropertyInfo(
                    property.Name,
                    property.PropertyType,
                    property.GetCustomAttributes(typeof(OutputAttribute), inherit: true).Length > 0,
                    property.GetCustomAttributes(typeof(RequiredAttribute), inherit: true).Length > 0);
            }
        }

        /// <summary>
        /// Creates a test project.
        /// </summary>
        /// <returns>The project.</returns>
        private ProjectInstance CreateTestProject()
        {
            string projectFileContents = ObjectModelHelpers.CleanupFileContents(@"
                <Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'>
                    <UsingTask TaskName='TaskWithMissingAssembly' AssemblyName='madeup' />
                    <ItemGroup>
                        <Compile Include='b.cs' />
                        <Compile Include='c.cs' />
                    </ItemGroup>

                    <ItemGroup>
                        <Reference Include='System' />
                    </ItemGroup>

                    <Target Name='Empty' />

                    <Target Name='Skip' Inputs='testProject.proj' Outputs='testProject.proj' />

                    <Target Name='Error' >
                        <ErrorTask1 ContinueOnError='True'/>
                        <ErrorTask2 ContinueOnError='False'/>
                        <ErrorTask3 />
                        <OnError ExecuteTargets='Foo'/>
                        <OnError ExecuteTargets='Bar'/>
                    </Target>

                    <Target Name='Foo' Inputs='foo.cpp' Outputs='foo.o'>
                        <FooTask1/>
                    </Target>

                    <Target Name='Bar'>
                        <BarTask1/>
                    </Target>

                    <Target Name='Baz' DependsOnTargets='Bar'>
                        <BazTask1/>
                        <BazTask2/>
                    </Target>

                    <Target Name='Baz2' DependsOnTargets='Bar;Foo'>
                        <Baz2Task1/>
                        <Baz2Task2/>
                        <Baz2Task3/>
                    </Target>

                    <Target Name='DepSkip' DependsOnTargets='Skip'>
                        <DepSkipTask1/>
                        <DepSkipTask2/>
                        <DepSkipTask3/>
                    </Target>

                    <Target Name='DepError' DependsOnTargets='Foo;Skip;Error'>
                        <DepSkipTask1/>
                        <DepSkipTask2/>
                        <DepSkipTask3/>
                    </Target>

                </Project>
                ");

            using ProjectFromString projectFromString = new(projectFileContents);
            Project project = projectFromString.Project;
            return project.CreateProjectInstance();
        }
    }

    public enum RequiredByteEnum : byte
    {
        Value,
    }

    public sealed class RequiredByteEnumArrayTask : ITask
    {
        [Required]
        public RequiredByteEnum[] Values { get; set; }

        [Required]
        public RequiredByteEnum[,] Matrix { get; set; }

        [Output]
        public FileInfo[] Files { get; set; }

        public IBuildEngine BuildEngine { get; set; }

        public ITaskHost HostObject { get; set; }

        public bool Execute() => true;
    }
}
