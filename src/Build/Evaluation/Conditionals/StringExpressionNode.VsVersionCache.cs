// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Shared;

namespace Microsoft.Build.Evaluation;

internal sealed partial class StringExpressionNode
{
    /// <summary>
    ///  Holds the parsed Visual Studio version and whether parsing succeeded.
    ///  The separate <see langword="static"/> class and its explicit <see langword="static"/>
    ///  constructor defer parsing until first use and let the CLR initialize the cache safely once.
    /// </summary>
    private static class VsVersionCache
    {
        private static readonly ConditionVersion s_value;
        private static readonly bool s_succeeded;

#pragma warning disable CA1810 // An explicit static constructor preserves strict first-use initialization.
        static VsVersionCache()
        {
            s_succeeded = ConditionVersion.TryParse(MSBuildConstants.CurrentVisualStudioVersion, out s_value);
        }
#pragma warning restore CA1810

        /// <summary>
        ///  Gets the cached parsed Visual Studio version.
        /// </summary>
        /// <param name="result">The cached value.</param>
        /// <returns>
        ///  <see langword="true"/> if parsing succeeded; otherwise, <see langword="false"/>.
        /// </returns>
        public static bool TryGetValue(out ConditionVersion result)
        {
            result = s_value;
            return s_succeeded;
        }
    }
}
