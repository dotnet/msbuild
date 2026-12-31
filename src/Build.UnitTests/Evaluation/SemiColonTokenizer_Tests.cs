// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Evaluation;
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests.Evaluation
{
    public class SemiColonTokenizer_Tests
    {
        [Theory]
        [InlineData("", new string[0], new string[0])]
        [InlineData(";", new string[0], new[] { ";" })]
        [InlineData(";;", new string[0], new[] { ";", ";" })]
        [InlineData(" ; ; ", new string[0], new[] { " ", ";", " ", ";", " " })]
        [InlineData("First", new[] { "First" }, new[] { "First" })]
        [InlineData("First;", new[] { "First" }, new[] { "First", ";" })]
        [InlineData("First;Second", new[] { "First", "Second" }, new[] { "First", ";", "Second" })]
        [InlineData("First;Second;Third", new[] { "First", "Second", "Third" }, new[] { "First", ";", "Second", ";", "Third" })]
        [InlineData(
            " First ;\tSecond\t;\nThird\n",
            new[] { "First", "Second", "Third" },
            new[] { " First ", ";", "\tSecond\t", ";", "\nThird\n" })]
        [InlineData(
            "@(foo->'xxx;xxx');@(foo, 'xxx;xxx');@(foo->'xxx;xxx', 'xxx;xxx')",
            new[] { "@(foo->'xxx;xxx')", "@(foo, 'xxx;xxx')", "@(foo->'xxx;xxx', 'xxx;xxx')" },
            new[] { "@(foo->'xxx;xxx')", ";", "@(foo, 'xxx;xxx')", ";", "@(foo->'xxx;xxx', 'xxx;xxx')" })]
        public void TokenizeExpression(string expression, string[] expectedTokens, string[] expectedLosslessTokens)
        {
            new SemiColonTokenizer(expression).ShouldBe(expectedTokens);

            var tokenizer = new SemiColonTokenizer(expression, lossless: true);
            tokenizer.ShouldBe(expectedLosslessTokens);
            string.Concat(tokenizer).ShouldBe(expression);
        }
    }
}
