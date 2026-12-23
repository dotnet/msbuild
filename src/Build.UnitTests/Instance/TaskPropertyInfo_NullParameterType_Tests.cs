// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Framework;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests
{
    public class TaskPropertyInfo_NullParameterType_Tests
    {
        // A null parameter type used to crash with a NullReferenceException
        // while computing IsValueTypeOutputParameter; the ctor now rejects it
        // with a clear error, and translation paths degrade unresolved types
        // to object instead of constructing a null-typed property.
        // https://github.com/dotnet/msbuild/issues/13203
        [Fact]
        public void NullParameterTypeIsRejectedWithClearError()
        {
            var exception = Should.Throw<ArgumentNullException>(
                () => new TaskPropertyInfo("P", null, output: false, required: false));

            exception.ParamName.ShouldBe("typeOfParameter");
        }
    }
}
