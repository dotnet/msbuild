// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;



#nullable disable

namespace Microsoft.Build.UnitTests
{
    public class ScannerTest
    {
        private MockElementLocation _elementLocation = MockElementLocation.Instance;
        /// <summary>
        /// Tests that we give a useful error position (not 0 for example)
        /// </summary>
        [Fact]
        public void ErrorPosition()
        {
            string[,] tests = {
                { "1==1.1.",                "7",    "AllowAll"},              // Position of second '.'
                { "1==0xFG",                "7",    "AllowAll"},              // Position of G
                { "1==-0xF",                "6",    "AllowAll"},              // Position of x
                { "1234=5678",              "6",    "AllowAll"},              // Position of '5'
                { " ",                      "2",    "AllowAll"},              // Position of End of Input
                { " (",                     "3",    "AllowAll"},              // Position of End of Input
                { " false or  ",            "12",   "AllowAll"},              // Position of End of Input
                { " \"foo",                 "2",    "AllowAll"},              // Position of open quote
                { " @(foo",                 "2",    "AllowAll"},              // Position of @
                { " @(",                    "2",    "AllowAll"},              // Position of @
                { " $",                     "2",    "AllowAll"},              // Position of $
                { " $(foo",                 "2",    "AllowAll"},              // Position of $
                { " $(",                    "2",    "AllowAll"},              // Position of $
                { " $",                     "2",    "AllowAll"},              // Position of $
                { " @(foo)",                "2",    "AllowProperties"},       // Position of @
                { " '@(foo)'",              "3",    "AllowProperties"},       // Position of @
                /* test escaped chars: message shows them escaped so count should include them */
                { "'%24%28x' == '%24(x''",   "21",  "AllowAll"}               // Position of extra quote
            };

            // Some errors are caught by the Parser, not merely by the Lexer/Scanner. So we have to do a full Parse,
            // rather than just calling AdvanceToScannerError(). (The error location is still supplied by the Scanner.)
            for (int i = 0; i < tests.GetLength(0); i++)
            {
                Parser parser = null;
                try
                {
                    parser = new Parser();
                    ParserOptions options = (ParserOptions)Enum.Parse(typeof(ParserOptions), tests[i, 2], true /* case-insensitive */);
                    parser.Parse(tests[i, 0], options, _elementLocation);
                }
                catch (InvalidProjectFileException ex)
                {
                    Console.WriteLine(ex.Message);
                    Assert.Equal(Convert.ToInt32(tests[i, 1]), parser.ErrorPosition);
                }
            }
        }

        /// <summary>
        /// Advance to the point of the lexer error. If the error is only caught by the parser, this isn't useful.
        /// </summary>
        /// <param name="lexer"></param>
        private void AdvanceToScannerError(Scanner lexer)
        {
            while (lexer.Advance() && !lexer.IsNext(TokenKind.EndOfInput))
            {
                ;
            }
        }

        /// <summary>
        /// Tests the special error for "=".
        /// </summary>
        [Fact]
        public void SingleEquals()
        {
            Scanner lexer = new Scanner("a=b", ParserOptions.AllowProperties);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedEqualsInCondition);
            Assert.Equal("b", lexer.ErrorDetail);
        }

        /// <summary>
        /// Tests the special errors for "$(" and "$x" and similar cases
        /// </summary>
        [Fact]
        public void IllFormedProperty()
        {
            Scanner lexer = new Scanner("$(", ParserOptions.AllowProperties);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedPropertyCloseParenthesisInCondition);

            lexer = new Scanner("$x", ParserOptions.AllowProperties);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedPropertyOpenParenthesisInCondition);
        }

        /// <summary>
        ///  Verifies that whitespace errors in property references report a 1-based position.
        /// </summary>
        [Theory]
        [InlineData("$(x )", 4)]
        [InlineData("$( x)", 3)]
        [InlineData("$([MSBuild]::DoSomething($(space ))", 33)]
        [InlineData("$([MSBuild]::DoSomething($(_space ))", 34)]
        public void SpaceProperty(string pattern, int errorPosition)
        {
            Scanner lexer = new Scanner(pattern, ParserOptions.AllowProperties);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedPropertySpaceInCondition);
            lexer.ErrorPosition.ShouldBe(errorPosition);
        }

        [Theory]
        [InlineData("%", ResourceNames.IllFormedItemMetadataCloseParenthesisInCondition, "MSB4291", 1, null)]
        [InlineData("%(", ResourceNames.IllFormedItemMetadataCloseParenthesisInCondition, "MSB4291", 1, null)]
        [InlineData(" %(Identity", ResourceNames.IllFormedItemMetadataCloseParenthesisInCondition, "MSB4291", 2, null)]
        [InlineData(" %x", ResourceNames.IllFormedItemMetadataOpenParenthesisInCondition, "MSB4292", 2, "x")]
        [InlineData("%(x )", ResourceNames.IllFormedItemMetadataSpaceInCondition, "MSB4293", 4, " ")]
        [InlineData("%( x)", ResourceNames.IllFormedItemMetadataSpaceInCondition, "MSB4293", 3, " ")]
        [InlineData("%(x\t)", ResourceNames.IllFormedItemMetadataSpaceInCondition, "MSB4293", 4, "\t")]
        public void IllFormedItemMetadata(string expression, string resourceName, string errorCode, int errorPosition, string unexpectedlyFound)
        {
            Scanner scanner = new(expression, ParserOptions.AllowAll);
            AdvanceToScannerError(scanner);

            scanner.HasError.ShouldBeTrue();
            scanner.ErrorResource.ShouldBe(resourceName);
            scanner.ErrorPosition.ShouldBe(errorPosition);
            scanner.ErrorDetail.ShouldBe(unexpectedlyFound ?? Scanner.EndOfInputText);

            InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(
                () => new Parser().Parse(expression, ParserOptions.AllowAll, _elementLocation));
            exception.ErrorCode.ShouldBe(errorCode);
            exception.Message.ShouldContain(ResourceUtilities.FormatResourceStringStripCodeAndKeyword(
                resourceName, expression, errorPosition, scanner.ErrorDetail));
        }

        /// <summary>
        ///  Verifies that disallowed item metadata references report the 1-based position of the metadata name.
        /// </summary>
        [Theory]
        [InlineData("%(Foo) == ''", ResourceNames.CustomMetadataNotAllowedInThisConditional, "MSB4191", 3, "Foo")]
        [InlineData("'%(Foo)' == ''", ResourceNames.CustomMetadataNotAllowedInThisConditional, "MSB4191", 4, "Foo")]
        [InlineData("%(a.b) == ''", ResourceNames.CustomMetadataNotAllowedInThisConditional, "MSB4191", 5, "b")]
        [InlineData("%(Filename) == ''", ResourceNames.BuiltInMetadataNotAllowedInThisConditional, "MSB4190", 3, "Filename")]
        [InlineData("'%(a.Filename)' == ''", ResourceNames.BuiltInMetadataNotAllowedInThisConditional, "MSB4190", 6, "Filename")]
        [InlineData("'%(x", ResourceNames.CustomMetadataNotAllowedInThisConditional, "MSB4191", 4, "x")]
        public void ItemMetadataNotAllowed(string expression, string resourceName, string errorCode, int errorPosition, string metadataName)
        {
            Scanner scanner = new(expression, ParserOptions.AllowProperties);
            AdvanceToScannerError(scanner);

            scanner.HasError.ShouldBeTrue();
            scanner.ErrorResource.ShouldBe(resourceName);
            scanner.ErrorPosition.ShouldBe(errorPosition);
            scanner.ErrorDetail.ShouldBe(metadataName);

            InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(
                () => new Parser().Parse(expression, ParserOptions.AllowProperties, _elementLocation));
            exception.ErrorCode.ShouldBe(errorCode);
            exception.Message.ShouldContain(ResourceUtilities.FormatResourceStringStripCodeAndKeyword(
                resourceName, expression, errorPosition, metadataName));
        }

        /// <summary>
        /// Tests the space not next to end so no errors case
        /// </summary>
        [Theory]
        [InlineData("$(x.StartsWith( 'y' ))")]
        [InlineData("$(x.StartsWith ('y'))")]
        [InlineData("$( x.StartsWith( $(SpacelessProperty) ) )")]
        [InlineData("$( x.StartsWith( $(_SpacelessProperty) ) )")]
        [InlineData("$(x.StartsWith('Foo', StringComparison.InvariantCultureIgnoreCase))")]
        public void SpaceInMiddleOfProperty(string pattern)
        {
            Scanner lexer = new Scanner(pattern, ParserOptions.AllowProperties);
            AdvanceToScannerError(lexer);
            lexer.HasError.ShouldBeFalse();
        }

        /// <summary>
        /// Tests the special errors for "@(" and "@x" and similar cases.
        /// </summary>
        [Fact]
        public void IllFormedItemList()
        {
            Scanner lexer = new Scanner("@(", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListCloseParenthesisInCondition);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("@x", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListOpenParenthesisInCondition);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("@(x", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListCloseParenthesisInCondition);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("@(x->'%(y)", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListQuoteInCondition);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("@(x->'%(y)', 'x", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListQuoteInCondition);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("@(x->'%(y)', 'x'", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedItemListCloseParenthesisInCondition);
            Assert.Null(lexer.ErrorDetail);
        }

        /// <summary>
        /// Tests the special error for unterminated quotes.
        /// Note, scanner only understands single quotes.
        /// </summary>
        [Fact]
        public void IllFormedQuotedString()
        {
            Scanner lexer = new Scanner("false or 'abc", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedQuotedStringInCondition);
            lexer.ErrorPosition.ShouldBe(10);
            Assert.Null(lexer.ErrorDetail);

            lexer = new Scanner("\'", ParserOptions.AllowAll);
            AdvanceToScannerError(lexer);
            lexer.ErrorResource.ShouldBe(ResourceNames.IllFormedQuotedStringInCondition);
            lexer.ErrorPosition.ShouldBe(1);
            Assert.Null(lexer.ErrorDetail);
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void NumericSingleTokenTests()
        {
            Scanner lexer = new Scanner("1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("1234", lexer.CurrentToken.Text);

            lexer = new Scanner("-1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("-1234", lexer.CurrentToken.Text);

            lexer = new Scanner("+1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("+1234", lexer.CurrentToken.Text);

            lexer = new Scanner("1234.1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("1234.1234", lexer.CurrentToken.Text);

            lexer = new Scanner(".1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal(".1234", lexer.CurrentToken.Text);

            lexer = new Scanner("1234.", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("1234.", lexer.CurrentToken.Text);
            lexer = new Scanner("0x1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("0x1234", lexer.CurrentToken.Text);
            lexer = new Scanner("0X1234abcd", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("0X1234abcd", lexer.CurrentToken.Text);
            lexer = new Scanner("0x1234ABCD", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            Assert.Equal("0x1234ABCD", lexer.CurrentToken.Text);
        }

        /// <summary>
        ///  Verifies where a numeric token ends, including malformed numbers that are only rejected later, when the value is converted.
        /// </summary>
        [Theory]
        [InlineData("1.2.3", "1.2.3", (int)TokenKind.EndOfInput, null)]
        [InlineData("1..2", "1..2", (int)TokenKind.EndOfInput, null)]
        [InlineData("1..", "1..", (int)TokenKind.EndOfInput, null)]
        [InlineData("..5", "..5", (int)TokenKind.EndOfInput, null)]
        [InlineData(".", ".", (int)TokenKind.EndOfInput, null)]
        [InlineData("...", "...", (int)TokenKind.EndOfInput, null)]
        [InlineData("-1.2.3", "-1.2.3", (int)TokenKind.EndOfInput, null)]
        [InlineData("+.5", "+.5", (int)TokenKind.EndOfInput, null)]
        [InlineData("-", "-", (int)TokenKind.EndOfInput, null)]
        [InlineData("+-1", "+", (int)TokenKind.Numeric, "-1")]
        [InlineData("1.2-3", "1.2", (int)TokenKind.Numeric, "-3")]
        [InlineData("1.2a", "1.2", (int)TokenKind.String, "a")]
        [InlineData("1.2 == 3", "1.2", (int)TokenKind.EqualTo, null)]
        [InlineData("\u0661\u0662.\u0663", "\u0661\u0662.\u0663", (int)TokenKind.EndOfInput, null)]
        [InlineData("0x", "0", (int)TokenKind.String, "x")]
        [InlineData("0xG", "0x", (int)TokenKind.String, "G")]
        [InlineData("0x1.2", "0x1", (int)TokenKind.Numeric, ".2")]
        public void NumericTokenBoundaries(string expression, string expectedNumber, int expectedNextType, string expectedNextString)
        {
            Scanner scanner = new(expression, ParserOptions.AllowAll);

            scanner.Advance().ShouldBeTrue();
            scanner.IsNext(TokenKind.Numeric).ShouldBeTrue();
            scanner.CurrentToken.Text.ShouldBe(expectedNumber);

            scanner.Advance().ShouldBeTrue();
            scanner.IsNext((TokenKind)expectedNextType).ShouldBeTrue();

            if (expectedNextString is not null)
            {
                scanner.CurrentToken.Text.ShouldBe(expectedNextString);
            }
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void PropsStringsAndBooleanSingleTokenTests()
        {
            Scanner lexer = new Scanner("$(foo)", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Property));
            lexer = new Scanner("@(foo)", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.ItemList));
            lexer = new Scanner("abcde", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.String));
            Assert.Equal("abcde", lexer.CurrentToken.Text);

            lexer = new Scanner("'abc-efg'", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.String));
            Assert.Equal("abc-efg", lexer.CurrentToken.Text);

            lexer = new Scanner("and", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.And));
            Assert.Equal("and", lexer.CurrentToken.Text);
            lexer = new Scanner("or", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Or));
            Assert.Equal("or", lexer.CurrentToken.Text);
            lexer = new Scanner("AnD", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.And));
            Assert.Equal(Token.And.Text, lexer.CurrentToken.Text);
            lexer = new Scanner("Or", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Or));
            Assert.Equal(Token.Or.Text, lexer.CurrentToken.Text);
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void SimpleSingleTokenTests()
        {
            Scanner lexer = new Scanner("(", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.LeftParenthesis));
            lexer = new Scanner(")", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.RightParenthesis));
            lexer = new Scanner(",", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Comma));
            lexer = new Scanner("==", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.EqualTo));
            lexer = new Scanner("!=", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.NotEqualTo));
            lexer = new Scanner("<", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.LessThan));
            lexer = new Scanner(">", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.GreaterThan));
            lexer = new Scanner("<=", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.LessThanOrEqualTo));
            lexer = new Scanner(">=", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.GreaterThanOrEqualTo));
            lexer = new Scanner("!", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Not));
        }


        /// <summary>
        /// </summary>
        [Fact]
        public void StringEdgeTests()
        {
            Scanner lexer = new Scanner("@(Foo, ' ')", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("'@(Foo, ' ')'", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ExpandableString));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("'%40(( '", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ExpandableString));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("'@(Complex_ItemType-123, ';')' == ''", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ExpandableString));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void FunctionTests()
        {
            Scanner lexer = new Scanner("Foo()", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( 1 )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( $(Property) )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( @(ItemList) )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( simplestring )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( 'Not a Simple String' )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( 'Not a Simple String', 1234 )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( $(Property), 'Not a Simple String', 1234 )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));

            lexer = new Scanner("Foo( @(ItemList), $(Property), simplestring, 'Not a Simple String', 1234 )", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Function));
            Assert.Equal("Foo", lexer.CurrentToken.Text);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LeftParenthesis));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Comma));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.RightParenthesis));
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void ComplexTests1()
        {
            Scanner lexer = new Scanner("'String with a $(Property) inside'", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ExpandableString));
            Assert.Equal("String with a $(Property) inside", lexer.CurrentToken.Text);

            lexer = new Scanner("'String with an embedded \\' in it'", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            // Assert.AreEqual(String.Compare("String with an embedded ' in it", lexer.CurrentToken.Text), 0);

            lexer = new Scanner("'String with a $(Property) inside'", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ExpandableString));
            Assert.Equal("String with a $(Property) inside", lexer.CurrentToken.Text);

            lexer = new Scanner("@(list, ' ')", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.Equal("@(list, ' ')", lexer.CurrentToken.Text);

            lexer = new Scanner("@(files->'%(Filename)')", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.Equal("@(files->'%(Filename)')", lexer.CurrentToken.Text);
        }

        /// <summary>
        /// </summary>
        [Fact]
        public void ComplexTests2()
        {
            Scanner lexer = new Scanner("1234", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());

            lexer = new Scanner("'abc-efg'==$(foo)", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.String));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.EqualTo));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.Property));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("$(debug)!=true", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Property));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.NotEqualTo));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.String));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("$(VERSION)<5", ParserOptions.AllowAll);
            Assert.True(lexer.Advance());
            Assert.True(lexer.IsNext(TokenKind.Property));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.LessThan));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.Numeric));
            lexer.Advance();
            Assert.True(lexer.IsNext(TokenKind.EndOfInput));
        }

        /// <summary>
        /// Tests all tokens with no whitespace and whitespace.
        /// </summary>
        [Fact]
        public void WhitespaceTests()
        {
            Scanner lexer;
            Console.WriteLine("here");
            lexer = new Scanner("$(DEBUG) and $(FOO)", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.And));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));

            lexer = new Scanner("1234$(DEBUG)0xabcd@(foo)asdf<>'foo'<=false>=true==1234!=", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LessThan));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.GreaterThan));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LessThanOrEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.GreaterThanOrEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.NotEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));

            lexer = new Scanner("   1234    $(DEBUG)    0xabcd  \n@(foo)    \nasdf  \n<     \n>     \n'foo'  \n<=    \nfalse     \n>=    \ntrue  \n== \n 1234    \n!=     ", ParserOptions.AllowAll);
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Property));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.ItemList));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LessThan));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.GreaterThan));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.LessThanOrEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.GreaterThanOrEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.String));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.Numeric));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.NotEqualTo));
            Assert.True(lexer.Advance() && lexer.IsNext(TokenKind.EndOfInput));
        }

        /// <summary>
        /// Tests the parsing of item lists.
        /// </summary>
        [Fact]
        public void ItemListTests()
        {
            Scanner lexer = new Scanner("@(foo)", ParserOptions.AllowProperties);
            Assert.False(lexer.Advance());
            lexer.ErrorResource.ShouldBe(ResourceNames.ItemListNotAllowedInThisConditional);
            lexer.ErrorPosition.ShouldBe(1);

            lexer = new Scanner("1234 '@(foo)'", ParserOptions.AllowProperties);
            Assert.True(lexer.Advance());
            Assert.False(lexer.Advance());
            lexer.ErrorResource.ShouldBe(ResourceNames.ItemListNotAllowedInThisConditional);
            lexer.ErrorPosition.ShouldBe(7);

            lexer = new Scanner("'1234 @(foo)'", ParserOptions.AllowProperties);
            Assert.False(lexer.Advance());
            lexer.ErrorResource.ShouldBe(ResourceNames.ItemListNotAllowedInThisConditional);
            lexer.ErrorPosition.ShouldBe(7);
        }

        /// <summary>
        /// Tests that shouldn't work.
        /// </summary>
        [Fact]
        public void NegativeTests()
        {
            Scanner lexer = new Scanner("'$(DEBUG) == true", ParserOptions.AllowAll);
            Assert.False(lexer.Advance());
        }
    }
}
