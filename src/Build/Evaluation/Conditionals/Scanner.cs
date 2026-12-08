// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.Evaluation
{
    /// <summary>
    /// Class:       Scanner
    /// This class does the scanning of the input and returns tokens.
    /// The usage pattern is:
    ///    Scanner s = new Scanner(expression, CultureInfo)
    ///    do {
    ///      s.Advance();
    ///    while (s.IsNext(Token.EndOfInput));
    ///
    ///  After Advance() is called, you can get the current token (s.CurrentToken),
    ///  check it's type (s.IsNext()), get the string for it (s.NextString()).
    /// </summary>
    internal sealed class Scanner
    {
        private string _expression;
        private int _parsePoint;
        private Token _lookahead;
        private int _errorPosition;
        // Optional text to include with the scanner error.
        private string _errorDetail = null;
        private ParserOptions _options;
        private string _errorResource = null;
        private static string s_endOfInput = null;

        /// <summary>
        /// Lazily format resource string to help avoid (in some perf critical cases) even loading
        /// resources at all.
        /// </summary>
        private string EndOfInput
        {
            get
            {
                if (s_endOfInput == null)
                {
                    s_endOfInput = ResourceUtilities.GetResourceString(ResourceNames.EndOfInputTokenName);
                }

                return s_endOfInput;
            }
        }

        //
        // Constructor takes the string to parse and the culture.
        //
        internal Scanner(string expressionToParse, ParserOptions options)
        {
            // We currently have no support (and no scenarios) for disallowing property references
            // in Conditions.
            Assumed.True((options & ParserOptions.AllowProperties) != 0, "Properties should always be allowed.");

            _expression = expressionToParse;
            _parsePoint = 0;
            _errorPosition = -1; // invalid
            _options = options;
        }

        internal bool IsNext(Token.TokenType type)
        {
            return _lookahead.IsToken(type);
        }

        internal string IsNextString()
        {
            return _lookahead.String;
        }

        internal Token CurrentToken
        {
            get { return _lookahead; }
        }

        /// <summary>
        ///  Gets the name of the resource string for the error that the scanner recorded, or <see langword="null"/>
        ///  if no error has been recorded.
        /// </summary>
        /// <remarks>
        ///  The scanner knows the most about what went wrong, such as an unexpected character or an ill-formed
        ///  operator, so the parser uses this resource to report the error.
        /// </remarks>
        internal string ErrorResource => _errorResource;

        /// <summary>
        ///  Gets the one-based position in the expression to report with an error, or -1 if
        ///  <see cref="Advance"/> has not been called.
        /// </summary>
        internal int ErrorPosition => _errorPosition;

        /// <summary>
        ///  Gets optional text to include with the scanner error, such as an unexpected character or metadata name.
        /// </summary>
        internal string ErrorDetail => _errorDetail;

        /// <summary>
        ///  Gets a value indicating whether the scanner has recorded an error.
        /// </summary>
        internal bool HasError => _errorResource is not null;

        /// <summary>
        ///  Records a scanner error, optionally updating its detail text.
        /// </summary>
        /// <param name="resource">The name of the error message resource.</param>
        /// <param name="position">The error position to report.</param>
        /// <param name="detail">Optional detail text for the error, or <see langword="null"/> to leave the existing value unchanged.</param>
        private void SetError(string resource, int position, string detail = null)
        {
            _errorPosition = position;
            _errorResource = resource;

            if (detail is not null)
            {
                _errorDetail = detail;
            }
        }

        /// <summary>
        /// Advance
        /// returns true on successful advance
        ///     and false on an erroneous token
        ///
        /// Doesn't return error until the bogus input is encountered.
        /// Advance() returns true even after EndOfInput is encountered.
        /// </summary>
        internal bool Advance()
        {
            if (HasError)
            {
                return false;
            }

            if (_lookahead?.IsToken(Token.TokenType.EndOfInput) == true)
            {
                return true;
            }

            SkipWhiteSpace();

            // Update error position after skipping whitespace
            _errorPosition = _parsePoint + 1;

            if (_parsePoint >= _expression.Length)
            {
                _lookahead = Token.EndOfInput;
            }
            else
            {
                switch (_expression[_parsePoint])
                {
                    case ',':
                        _lookahead = Token.Comma;
                        _parsePoint++;
                        break;
                    case '(':
                        _lookahead = Token.LeftParenthesis;
                        _parsePoint++;
                        break;
                    case ')':
                        _lookahead = Token.RightParenthesis;
                        _parsePoint++;
                        break;
                    case '$':
                        if (!ParseProperty())
                        {
                            return false;
                        }

                        break;
                    case '%':
                        if (!ParseItemMetadata())
                        {
                            return false;
                        }

                        break;
                    case '@':
                        int start = _parsePoint;
                        // If the caller specified that he DOESN'T want to allow item lists ...
                        if ((_options & ParserOptions.AllowItemLists) == 0)
                        {
                            if ((_parsePoint + 1) < _expression.Length && _expression[_parsePoint + 1] == '(')
                            {
                                SetError(ResourceNames.ItemListNotAllowedInThisConditional, start + 1);
                                return false;
                            }
                        }
                        if (!ParseItemList())
                        {
                            return false;
                        }

                        break;
                    case '!':
                        // negation and not-equal
                        if ((_parsePoint + 1) < _expression.Length && _expression[_parsePoint + 1] == '=')
                        {
                            _lookahead = Token.NotEqualTo;
                            _parsePoint += 2;
                        }
                        else
                        {
                            _lookahead = Token.Not;
                            _parsePoint++;
                        }
                        break;
                    case '>':
                        // gt and gte
                        if ((_parsePoint + 1) < _expression.Length && _expression[_parsePoint + 1] == '=')
                        {
                            _lookahead = Token.GreaterThanOrEqualTo;
                            _parsePoint += 2;
                        }
                        else
                        {
                            _lookahead = Token.GreaterThan;
                            _parsePoint++;
                        }
                        break;
                    case '<':
                        // lt and lte
                        if ((_parsePoint + 1) < _expression.Length && _expression[_parsePoint + 1] == '=')
                        {
                            _lookahead = Token.LessThanOrEqualTo;
                            _parsePoint += 2;
                        }
                        else
                        {
                            _lookahead = Token.LessThan;
                            _parsePoint++;
                        }
                        break;
                    case '=':
                        if ((_parsePoint + 1) < _expression.Length && _expression[_parsePoint + 1] == '=')
                        {
                            _lookahead = Token.EqualTo;
                            _parsePoint += 2;
                        }
                        else
                        {
                            string errorDetail = (_parsePoint + 1) < _expression.Length
                                ? Convert.ToString(_expression[_parsePoint + 1], CultureInfo.InvariantCulture)
                                : EndOfInput;

                            // expression[parsePoint + 1], counting from 1
                            SetError(ResourceNames.IllFormedEqualsInCondition, _parsePoint + 2, errorDetail);
                            _parsePoint++;
                            return false;
                        }
                        break;
                    case '\'':
                        if (!ParseQuotedString())
                        {
                            return false;
                        }

                        break;
                    default:
                        // Simple strings, function calls, decimal numbers, hex numbers
                        if (!ParseRemaining())
                        {
                            return false;
                        }

                        break;
                }
            }
            return true;
        }

        /// <summary>
        /// Scans a property or item metadata expression for invalid whitespace.
        /// </summary>
        /// <returns>
        ///  <see langword="true"/> if no invalid whitespace was found; otherwise, <see langword="false"/>.
        /// </returns>
        /// <remarks>
        ///  Scanning starts at <see cref="_parsePoint"/>. On success, <see cref="_parsePoint"/> is set to the closing
        ///  parenthesis or the end of the input if the parenthesis is missing. On failure, it is set to the invalid
        ///  whitespace position.
        /// </remarks>
        private bool TryScanToClosingParenthesis()
        {
            int length = _expression.Length;

            // Callers must start scanning at "(" unless input ends after "$" or "%".
            Debug.Assert(
                _parsePoint == length || _expression[_parsePoint] == '(',
                "Property and item metadata scans must start at '('.");

            int index = _parsePoint;

            // Parenthesis depth at this level. The first '(' brings it to 1; it returns to 0 at the matching ')'.
            int nestLevel = 0;

            // Index of the *last* whitespace seen at this level, or -1 if none. Whitespace inside a nested
            // $(...) is skipped by the recursive call and never recorded here.
            int whitespaceIndex = -1;

            // Set once a character that can't appear in a property or metadata name is found, such as '.',
            // ',', or '$'. Whitespace is only invalid in a simple name like "$(Foo Bar)"; it's allowed in
            // expressions such as "$(Foo.Bar(1, 2))". Once set, it stays set, so later checks are skipped.
            bool nonNameCharacterFound = false;

            unsafe
            {
                fixed (char* chars = _expression)
                {
                    while (index < length)
                    {
                        char ch = chars[index];
                        if (ch == '(')
                        {
                            nestLevel++;
                        }
                        else if (ch == ')')
                        {
                            nestLevel--;

                            // The matching ')' ends this reference. Whitespace can only be judged here, once the whole
                            // reference has been seen. If it's a simple name containing whitespace, report the last
                            // whitespace position; otherwise, stop at this ')'.
                            if (nestLevel == 0)
                            {
                                if (whitespaceIndex >= 0 && !nonNameCharacterFound)
                                {
                                    _parsePoint = whitespaceIndex;
                                    return false;
                                }

                                _parsePoint = index;
                                return true;
                            }
                        }
                        else if (ch == '$' && index < length - 1 && chars[index + 1] == '(')
                        {
                            // Nested property reference. '$' isn't a name character, so mark it here since this
                            // branch bypasses the name check below.
                            nonNameCharacterFound = true;

                            // Scan the nested reference from its '('. On failure, _parsePoint already holds the
                            // nested error position, so return without changing it. On success, _parsePoint is at
                            // the nested ')', and the index++ below moves past it.
                            _parsePoint = index + 1;
                            if (!TryScanToClosingParenthesis())
                            {
                                return false;
                            }

                            index = _parsePoint;
                        }
                        else if (char.IsWhiteSpace(ch))
                        {
                            // Overwritten on each match, so this ends up holding the last whitespace position.
                            whitespaceIndex = index;
                        }
                        else if (!nonNameCharacterFound && !XmlUtilities.IsValidSubsequentElementNameCharacter(ch))
                        {
                            nonNameCharacterFound = true;
                        }

                        index++;
                    }
                }
            }

            // Input ended before the matching ')'. Return true and let the caller report the missing closing
            // parenthesis. _parsePoint may be past the end: after an unclosed nested scan, the outer index++
            // can leave it at length + 1.
            _parsePoint = index;
            return true;
        }

        /// <summary>
        /// Parses a string of the form $(propertyname).
        /// </summary>
        /// <returns></returns>
        private bool ParseProperty()
        {
            int start = _parsePoint; // set start so that we include "$("
            _parsePoint++;

            if (_parsePoint < _expression.Length && _expression[_parsePoint] != '(')
            {
                SetError(
                    ResourceNames.IllFormedPropertyOpenParenthesisInCondition,
                    start + 1,
                    Convert.ToString(_expression[_parsePoint], CultureInfo.InvariantCulture));
                return false;
            }

            if (!TryScanToClosingParenthesis())
            {
                SetError(
                    ResourceNames.IllFormedPropertySpaceInCondition,
                    _parsePoint,
                    Convert.ToString(_expression[_parsePoint], CultureInfo.InvariantCulture));
                return false;
            }

            // Maybe we need to generate an error for invalid characters in property name?
            // For now, just wait and let the property evaluation handle the error case.
            if (_parsePoint >= _expression.Length)
            {
                SetError(ResourceNames.IllFormedPropertyCloseParenthesisInCondition, start + 1, EndOfInput);
                return false;
            }

            _parsePoint++;
            string propertyExpression = _expression.Substring(start, _parsePoint - start);
            _lookahead = new Token(Token.TokenType.Property, propertyExpression);
            return true;
        }

        /// <summary>
        /// Parses a string of the form %(itemmetadataname).
        /// </summary>
        /// <returns></returns>
        private bool ParseItemMetadata()
        {
            int start = _parsePoint; // set start so that we include "%("
            _parsePoint++;

            if (_parsePoint < _expression.Length && _expression[_parsePoint] != '(')
            {
                SetError(
                    ResourceNames.IllFormedItemMetadataOpenParenthesisInCondition,
                    start + 1,
                    Convert.ToString(_expression[_parsePoint], CultureInfo.InvariantCulture));
                return false;
            }

            if (!TryScanToClosingParenthesis())
            {
                SetError(
                    ResourceNames.IllFormedItemMetadataSpaceInCondition,
                    _parsePoint,
                    Convert.ToString(_expression[_parsePoint], CultureInfo.InvariantCulture));
                return false;
            }

            // Maybe we need to generate an error for invalid characters in metadata name?
            // For now, just wait and let the metadata evaluation handle the error case.
            if (_parsePoint >= _expression.Length)
            {
                SetError(ResourceNames.IllFormedItemMetadataCloseParenthesisInCondition, start + 1, EndOfInput);
                return false;
            }

            _parsePoint++;
            string itemMetadataExpression = _expression.Substring(start, _parsePoint - start);
            _lookahead = new Token(Token.TokenType.ItemMetadata, itemMetadataExpression);

            if (!CheckForUnexpectedMetadata(itemMetadataExpression))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Helper to verify that any AllowBuiltInMetadata or AllowCustomMetadata
        /// specifications are not respected.
        /// Returns true if it is ok, otherwise false.
        /// </summary>
        private bool CheckForUnexpectedMetadata(string expression)
        {
            if ((_options & ParserOptions.AllowItemMetadata) == ParserOptions.AllowItemMetadata)
            {
                return true;
            }

            // Take off %( and )
            if (expression.Length > 3 && expression[0] == '%' && expression[1] == '(' && expression[expression.Length - 1] == ')')
            {
                expression = expression.Substring(2, expression.Length - 1 - 2);
            }

            // If it's like %(a.b) find 'b'
            int period = expression.IndexOf('.');
            if (period > 0 && period < expression.Length - 1)
            {
                expression = expression.Substring(period + 1);
            }

            bool isItemSpecModifier = ItemSpecModifiers.IsItemSpecModifier(expression);

            if (((_options & ParserOptions.AllowBuiltInMetadata) == 0) &&
                isItemSpecModifier)
            {
                SetError(ResourceNames.BuiltInMetadataNotAllowedInThisConditional, _parsePoint, expression);
                return false;
            }

            if (((_options & ParserOptions.AllowCustomMetadata) == 0) &&
                !isItemSpecModifier)
            {
                SetError(ResourceNames.CustomMetadataNotAllowedInThisConditional, _parsePoint, expression);
                return false;
            }

            return true;
        }

        private bool ParseInternalItemList()
        {
            int start = _parsePoint;
            _parsePoint++;

            if (_parsePoint < _expression.Length && _expression[_parsePoint] != '(')
            {
                // @ was not followed by (
                SetError(ResourceNames.IllFormedItemListOpenParenthesisInCondition, start + 1);
                return false;
            }
            _parsePoint++;
            // Maybe we need to generate an error for invalid characters in itemgroup name?
            // For now, just let item evaluation handle the error.
            bool fInReplacement = false;
            int parenToClose = 0;
            while (_parsePoint < _expression.Length)
            {
                if (_expression[_parsePoint] == '\'')
                {
                    fInReplacement = !fInReplacement;
                }
                else if (_expression[_parsePoint] == '(' && !fInReplacement)
                {
                    parenToClose++;
                }
                else if (_expression[_parsePoint] == ')' && !fInReplacement)
                {
                    if (parenToClose == 0)
                    {
                        break;
                    }
                    else { parenToClose--; }
                }
                _parsePoint++;
            }
            if (_parsePoint >= _expression.Length)
            {
                if (fInReplacement)
                {
                    // @( ... ' was never followed by a closing quote before the closing parenthesis
                    SetError(ResourceNames.IllFormedItemListQuoteInCondition, start + 1);
                }
                else
                {
                    // @( was never followed by a )
                    SetError(ResourceNames.IllFormedItemListCloseParenthesisInCondition, start + 1);
                }
                return false;
            }
            _parsePoint++;
            return true;
        }

        private bool ParseItemList()
        {
            int start = _parsePoint;
            if (!ParseInternalItemList())
            {
                return false;
            }
            _lookahead = new Token(Token.TokenType.ItemList, _expression.Substring(start, _parsePoint - start));
            return true;
        }

        /// <summary>
        /// Parse any part of the conditional expression that is quoted. It may contain a property, item, or
        /// metadata element that needs expansion during evaluation.
        /// </summary>
        private bool ParseQuotedString()
        {
            _parsePoint++;
            int start = _parsePoint;
            bool expandable = false;
            while (_parsePoint < _expression.Length && _expression[_parsePoint] != '\'')
            {
                // Standalone percent-sign must be allowed within a condition because it's
                // needed to escape special characters.  However, percent-sign followed
                // by open-parenthesis is an indication of an item metadata reference, and
                // that is only allowed in certain contexts.
                if ((_expression[_parsePoint] == '%') && ((_parsePoint + 1) < _expression.Length) && (_expression[_parsePoint + 1] == '('))
                {
                    expandable = true;
                    string name = String.Empty;

                    int endOfName = _expression.IndexOf(')', _parsePoint) - 1;
                    if (endOfName < 0)
                    {
                        endOfName = _expression.Length - 1;
                    }

                    // If it's %(a.b) the name is just 'b'
                    if (_parsePoint + 3 < _expression.Length)
                    {
                        name = _expression.Substring(_parsePoint + 2, endOfName - _parsePoint - 2 + 1);
                    }

                    if (!CheckForUnexpectedMetadata(name))
                    {
                        return false;
                    }
                }
                else if (_expression[_parsePoint] == '@' && ((_parsePoint + 1) < _expression.Length) && (_expression[_parsePoint + 1] == '('))
                {
                    expandable = true;

                    // If the caller specified that he DOESN'T want to allow item lists ...
                    if ((_options & ParserOptions.AllowItemLists) == 0)
                    {
                        SetError(ResourceNames.ItemListNotAllowedInThisConditional, start + 1);
                        return false;
                    }

                    // Item lists have to be parsed because of the replacement syntax e.g. @(Foo,'_').
                    // I have to know how to parse those so I can skip over the tic marks.  I don't
                    // have to do that with other things like propertygroups, hence itemlists are
                    // treated specially.

                    ParseInternalItemList();
                    continue;
                }
                else if (_expression[_parsePoint] == '$' && ((_parsePoint + 1) < _expression.Length) && (_expression[_parsePoint + 1] == '('))
                {
                    expandable = true;
                }
                else if (_expression[_parsePoint] == '%')
                {
                    // There may be some escaped characters in the expression
                    expandable = true;
                }
                _parsePoint++;
            }

            if (_parsePoint >= _expression.Length)
            {
                // Quoted string wasn't closed
                // The message is going to say "expected after position n" so don't add 1 here.
                SetError(ResourceNames.IllFormedQuotedStringInCondition, start);
                return false;
            }
            string originalTokenString = _expression.Substring(start, _parsePoint - start);

            _lookahead = new Token(Token.TokenType.String, originalTokenString, expandable);
            _parsePoint++;
            return true;
        }

        private bool ParseRemaining()
        {
            int start = _parsePoint;
            if (CharacterUtilities.IsNumberStart(_expression[_parsePoint])) // numeric
            {
                if (!ParseNumeric(start))
                {
                    return false;
                }
            }
            else if (CharacterUtilities.IsSimpleStringStart(_expression[_parsePoint])) // simple string (handle 'and' and 'or')
            {
                if (!ParseSimpleStringOrFunction(start))
                {
                    return false;
                }
            }
            else
            {
                // Something that wasn't a number or a letter, like a newline (%0a)
                SetError(
                    ResourceNames.UnexpectedCharacterInCondition,
                    start + 1,
                    Convert.ToString(_expression[_parsePoint], CultureInfo.InvariantCulture));
                return false;
            }
            return true;
        }

        // There is a bug here that spaces are not required around 'and' and 'or'. For example,
        // this works perfectly well:
        // Condition="%(a.Identity)!=''and%(a.m)=='1'"
        // Since people now depend on this behavior, we must not change it.
        private bool ParseSimpleStringOrFunction(int start)
        {
            SkipSimpleStringChars();
            if (_expression.AsSpan(start, _parsePoint - start).Equals("and".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                _lookahead = Token.And;
            }
            else if (_expression.AsSpan(start, _parsePoint - start).Equals("or".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                _lookahead = Token.Or;
            }
            else
            {
                int end = _parsePoint;
                SkipWhiteSpace();
                if (_parsePoint < _expression.Length && _expression[_parsePoint] == '(')
                {
                    _lookahead = new Token(Token.TokenType.Function, _expression.Substring(start, end - start));
                }
                else
                {
                    string tokenValue = _expression.Substring(start, end - start);
                    _lookahead = new Token(Token.TokenType.String, tokenValue);
                }
            }
            return true;
        }
        private bool ParseNumeric(int start)
        {
            if ((_expression.Length - _parsePoint) > 2 && _expression[_parsePoint] == '0' && (_expression[_parsePoint + 1] == 'x' || _expression[_parsePoint + 1] == 'X'))
            {
                // Hex number
                _parsePoint += 2;
                SkipHexDigits();
                _lookahead = new Token(Token.TokenType.Numeric, _expression.Substring(start, _parsePoint - start));
            }
            else
            {
                // Decimal number. The caller has already verified that this is a valid number start.
                if (_expression[_parsePoint] == '+')
                {
                    _parsePoint++;
                }
                else if (_expression[_parsePoint] == '-')
                {
                    _parsePoint++;
                }

                do
                {
                    SkipDigits();
                    if (_parsePoint < _expression.Length && _expression[_parsePoint] == '.')
                    {
                        _parsePoint++;
                    }

                    if (_parsePoint < _expression.Length)
                    {
                        SkipDigits();
                    }
                }
                while (_parsePoint < _expression.Length && _expression[_parsePoint] == '.');

                // Do we need to error on malformed input like 0.00.00)? or will the conversion handle it?
                // For now, let the conversion generate the error.
                _lookahead = new Token(Token.TokenType.Numeric, _expression.Substring(start, _parsePoint - start));
            }

            return true;
        }
        private void SkipWhiteSpace()
        {
            while (_parsePoint < _expression.Length && char.IsWhiteSpace(_expression[_parsePoint]))
            {
                _parsePoint++;
            }

            return;
        }
        private void SkipDigits()
        {
            while (_parsePoint < _expression.Length && char.IsDigit(_expression[_parsePoint]))
            {
                _parsePoint++;
            }

            return;
        }
        private void SkipHexDigits()
        {
            while (_parsePoint < _expression.Length && CharacterUtilities.IsHexDigit(_expression[_parsePoint]))
            {
                _parsePoint++;
            }

            return;
        }
        private void SkipSimpleStringChars()
        {
            while (_parsePoint < _expression.Length && CharacterUtilities.IsSimpleStringChar(_expression[_parsePoint]))
            {
                _parsePoint++;
            }

            return;
        }
    }
}
