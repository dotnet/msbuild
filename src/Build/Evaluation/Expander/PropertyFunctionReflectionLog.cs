// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;

namespace Microsoft.Build.Evaluation.Expander;

/// <summary>
///  Writes the log of property-function calls that are invoked by reflection.
/// </summary>
/// <remarks>
///  <para>
///   Used only when the <c>MSBuildLogPropertyFunctionsRequiringReflection</c> environment variable is set.
///   The .NET SDK's <c>EvaluatorFastPathTests</c> compares the logged lines exactly, so their format must
///   not change.
///  </para>
///  <para>
///   This type is not generic so that every <c>Expander&lt;P, I&gt;</c> shares the same lock.
///  </para>
/// </remarks>
internal static class PropertyFunctionReflectionLog
{
    /// <summary>
    ///  The name of the log file, created in the current working directory.
    /// </summary>
    private const string FileName = "PropertyFunctionsRequiringReflection";

    /// <summary>
    ///  Serializes writes from evaluations running on different threads of this process.
    /// </summary>
    private static readonly LockType s_lock = new();

    /// <summary>
    ///  Appends a line describing a property-function call that is about to be invoked by reflection.
    /// </summary>
    /// <param name="receiverType">The type whose member is being invoked.</param>
    /// <param name="methodName">The name of the member being invoked.</param>
    /// <param name="objectInstance">The receiver instance, or <see langword="null"/> for a static call or constructor.</param>
    /// <param name="args">The arguments that will be passed to the reflection invocation.</param>
    public static void LogCall(Type? receiverType, string methodName, object? objectInstance, object?[]? args)
    {
        // Argument types only, e.g. "String, Int32"; null arguments are written as "null".
        string argSignature = args is not null
            ? string.Join(", ", args.Select(a => a?.GetType().Name ?? "null"))
            : string.Empty;

        string line = $"ReceiverType={receiverType?.FullName}; ObjectInstanceType={objectInstance?.GetType().FullName}; MethodName={methodName}({argSignature})\n";

        // In -mt mode, each project thread has its own working directory. Otherwise (null), the bare file
        // name is resolved by File against the process's current directory.
        string logFile = ChangeWaves.AreFeaturesEnabled(ChangeWaves.Wave18_15)
            && FileUtilities.MakeFullPathFromThreadWorkingDirectory(FileName) is AbsolutePath path
                ? (string)path
                : FileName;

        // File.AppendAllText only allows other handles to read the file, so two overlapping writes to the
        // same log file fail with an IOException. The lock prevents that between threads of this process,
        // such as parallel graph evaluation or -mt builds.
        lock (s_lock)
        {
            File.AppendAllText(logFile, line);
        }
    }
}
