// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.BackEnd
{
    public sealed class PrecomputeConfiguration_Tests
    {
        [Fact]
        public void HashIsStableAcrossGlobalPropertyOrder()
        {
            var first = new Precompute.Configuration(
                1,
                GetInMemoryPath("hash.proj"),
                "Current",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["First"] = "one",
                    ["Second"] = "two",
                },
                []);
            var second = new Precompute.Configuration(
                2,
                GetInMemoryPath("hash.proj"),
                "current",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["second"] = "two",
                    ["first"] = "one",
                },
                []);

            second.Hash.ShouldBe(first.Hash);
        }

        private static string GetInMemoryPath(string fileName) =>
            Path.Combine(
                NativeMethodsShared.IsWindows ? @"C:\in-memory-precompute" : "/in-memory-precompute",
                fileName);
    }
}
