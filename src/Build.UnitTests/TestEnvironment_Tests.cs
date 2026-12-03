// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class TestEnvironment_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppContextSwitchesRestorePriorState(bool initialValue)
    {
        const string SwitchName = "Microsoft.Build.UnitTests.TestEnvironment_Tests.AppContextSwitch";
        AppContext.TryGetSwitch(SwitchName, out _).ShouldBeFalse();

        using (TestEnvironment outer = TestEnvironment.Create(_output))
        {
            outer.SetAppContextSwitch(SwitchName, initialValue);

            using (TestEnvironment inner = TestEnvironment.Create(_output))
            {
                inner.SetAppContextSwitch(SwitchName, !initialValue);
                AppContext.TryGetSwitch(SwitchName, out bool overriddenValue).ShouldBeTrue();
                overriddenValue.ShouldBe(!initialValue);
            }

            AppContext.TryGetSwitch(SwitchName, out bool restoredValue).ShouldBeTrue();
            restoredValue.ShouldBe(initialValue);

            using (TestEnvironment inner = TestEnvironment.Create(_output))
            {
                inner.ClearAppContextSwitch(SwitchName);
                AppContext.TryGetSwitch(SwitchName, out _).ShouldBeFalse();
                inner.SetAppContextSwitch(SwitchName, !initialValue);
            }

            AppContext.TryGetSwitch(SwitchName, out restoredValue).ShouldBeTrue();
            restoredValue.ShouldBe(initialValue);
        }

        AppContext.TryGetSwitch(SwitchName, out _).ShouldBeFalse();
    }
}
