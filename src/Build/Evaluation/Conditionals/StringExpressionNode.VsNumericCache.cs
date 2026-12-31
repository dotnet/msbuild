// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Microsoft.Build.Shared;

namespace Microsoft.Build.Evaluation;

internal sealed partial class StringExpressionNode
{
    /// <summary>
    ///  Holds the numeric Visual Studio version and whether parsing succeeded.
    ///  The separate <see langword="static"/> class and its explicit <see langword="static"/>
    ///  constructor defer parsing until first use and let the CLR initialize the cache safely once.
    /// </summary>
    private static class VsNumericCache
    {
        private static readonly double s_value;
        private static readonly bool s_succeeded;

#pragma warning disable CA1810 // An explicit static constructor preserves strict first-use initialization.
        static VsNumericCache()
        {
            s_succeeded = double.TryParse(
                MSBuildConstants.CurrentVisualStudioVersion,
                NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out s_value);
        }
#pragma warning restore CA1810

        /// <summary>
        ///  Gets the cached numeric Visual Studio version.
        /// </summary>
        /// <param name="result">The cached value.</param>
        /// <returns>
        ///  <see langword="true"/> if parsing succeeded; otherwise, <see langword="false"/>.
        /// </returns>
        public static bool TryGetValue(out double result)
        {
            result = s_value;
            return s_succeeded;
        }
    }
}
