// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;

#nullable disable

namespace Microsoft.Build.Evaluation
{
    [Flags]
    internal enum ParserOptions
    {
        None = 0x0,
        AllowProperties = 0x1,
        AllowItemLists = 0x2,
        AllowPropertiesAndItemLists = AllowProperties | AllowItemLists,
        AllowBuiltInMetadata = 0x4,
        AllowCustomMetadata = 0x8,
        AllowItemMetadata = AllowBuiltInMetadata | AllowCustomMetadata,
        AllowPropertiesAndItemMetadata = AllowProperties | AllowItemMetadata,
        AllowPropertiesAndCustomMetadata = AllowProperties | AllowCustomMetadata,
        AllowAll = AllowProperties | AllowItemLists | AllowItemMetadata
    };

    /// <summary>
    /// Parses MSBuild condition expressions.
    /// </summary>
    /// <remarks>
    /// Use <see cref="Parse"/> to obtain a <see cref="ParsedCondition"/> and evaluate it
    /// through <see cref="ConditionEvaluator.ConditionEvaluationState{P, I}.Evaluate"/> so private state is initialized and released.
    /// Report warnings from successful parsing separately with <see cref="LogWarnings"/>.
    /// </remarks>
    internal sealed class Parser
    {
        private Scanner _lexer;
        private string _text;
        private ParserOptions _options;
        private IElementLocation _location;
        private bool _hasMixedAndOr;
        private int _errorPosition;

        /// <summary>
        ///  Gets the one-based position in the expression reported by the last parse error.
        /// </summary>
        /// <remarks>
        ///  This is used by unit tests to verify error positions.
        /// </remarks>
        internal int ErrorPosition => _errorPosition;

        /// <summary>
        /// Number of evaluation-state slots assigned to expandable string nodes in this condition.
        /// </summary>
        internal int StringNodeStateCount { get; private set; }

        internal Parser()
        {
            // nothing to see here, move along.
        }

        /// <summary>
        /// Parses a condition and records compatibility warnings.
        /// </summary>
        /// <remarks>
        /// The <paramref name="loggingContext"/> is used only to report warnings before a parse failure.
        /// After successful parsing, call <see cref="LogWarnings"/> to report them.
        /// </remarks>
        internal ParsedCondition Parse(
            string text,
            ParserOptions options,
            IElementLocation location,
            LoggingContext loggingContext = null)
        {
            // We currently have no support (and no scenarios) for disallowing property references
            // in Conditions.
            Assumed.True((options & ParserOptions.AllowProperties) != 0, "Properties should always be allowed.");

            _text = text;
            _options = options;
            _location = location;
            StringNodeStateCount = 0;
            _hasMixedAndOr = false;

            try
            {
                _lexer = new Scanner(text, _options);

                if (!_lexer.Advance())
                {
                    return ThrowScannerError<ParsedCondition>();
                }

                GenericExpressionNode node = Expr();

                return _lexer.IsNext(Token.TokenType.EndOfInput)
                    ? new ParsedCondition(node, new NodeStateLayout(StringNodeStateCount))
                    : ThrowUnexpectedToken<ParsedCondition>();
            }
            catch (InvalidProjectFileException)
            {
                // Failed parses cannot be published, so their diagnostics belong to this caller.
                LogWarnings(loggingContext);
                throw;
            }
        }

        /// <summary>
        /// Reports compatibility warnings recorded by the most recent parse.
        /// </summary>
        internal void LogWarnings(LoggingContext loggingContext)
        {
            if (_hasMixedAndOr && loggingContext is not null)
            {
                loggingContext.LoggingService.LogWarning(
                    loggingContext.BuildEventContext,
                    DiagnosticSubcategory.None,
                    _location,
                    ResourceNames.ConditionMaybeEvaluatedIncorrectly,
                    _text);
            }
        }

        //
        // Top node of grammar
        //    See grammar for how the following methods relate to each
        //    other.
        //
        private GenericExpressionNode Expr()
        {
            // Track mixes like "A Or B And C" so we can warn users
            // to make the grouping explicit with parentheses.
            bool hasAnd = false;
            bool hasOr = false;
            GenericExpressionNode node = BooleanTerm(ref hasAnd);
            if (!_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                node = ExprPrime(node, ref hasAnd, ref hasOr);
            }

            _hasMixedAndOr |= hasAnd && hasOr;

            return node;
        }

        private GenericExpressionNode ExprPrime(GenericExpressionNode lhs, ref bool hasAnd, ref bool hasOr)
        {
            if (Same(Token.TokenType.EndOfInput))
            {
                return lhs;
            }

            if (Same(Token.TokenType.Or))
            {
                hasOr = true;
                OperatorExpressionNode orNode = new OrExpressionNode();
                GenericExpressionNode rhs = BooleanTerm(ref hasAnd);
                orNode.LeftChild = lhs;
                orNode.RightChild = rhs;
                return ExprPrime(orNode, ref hasAnd, ref hasOr);
            }

            // I think this is ok.  ExprPrime always shows up at
            // the rightmost side of the grammar rhs, the EndOfInput case
            // takes care of things
            return lhs;
        }

        private GenericExpressionNode BooleanTerm(ref bool hasAnd)
        {
            GenericExpressionNode node = RelationalExpr();

            if (node == null)
            {
                return ThrowUnexpectedToken<GenericExpressionNode>();
            }

            if (!_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                node = BooleanTermPrime(node, ref hasAnd);
            }

            return node;
        }

        private GenericExpressionNode BooleanTermPrime(GenericExpressionNode lhs, ref bool hasAnd)
        {
            if (_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                return lhs;
            }

            if (Same(Token.TokenType.And))
            {
                hasAnd = true;
                GenericExpressionNode rhs = RelationalExpr();
                if (rhs == null)
                {
                    return ThrowUnexpectedToken<GenericExpressionNode>();
                }

                OperatorExpressionNode andNode = new AndExpressionNode();
                andNode.LeftChild = lhs;
                andNode.RightChild = rhs;
                return BooleanTermPrime(andNode, ref hasAnd);
            }

            // Should this be error case?
            return lhs;
        }

        private GenericExpressionNode RelationalExpr()
        {
            GenericExpressionNode lhs = Factor();
            if (lhs == null)
            {
                return ThrowUnexpectedToken<GenericExpressionNode>();
            }

            OperatorExpressionNode node = RelationalOperation();
            if (node == null)
            {
                return lhs;
            }

            GenericExpressionNode rhs = Factor();
            node.LeftChild = lhs;
            node.RightChild = rhs;
            return node;
        }

        private OperatorExpressionNode RelationalOperation()
        {
            if (Same(Token.TokenType.LessThan))
            {
                return new LessThanExpressionNode();
            }

            if (Same(Token.TokenType.GreaterThan))
            {
                return new GreaterThanExpressionNode();
            }

            if (Same(Token.TokenType.LessThanOrEqualTo))
            {
                return new LessThanOrEqualExpressionNode();
            }

            if (Same(Token.TokenType.GreaterThanOrEqualTo))
            {
                return new GreaterThanOrEqualExpressionNode();
            }

            if (Same(Token.TokenType.EqualTo))
            {
                return new EqualExpressionNode();
            }

            if (Same(Token.TokenType.NotEqualTo))
            {
                return new NotEqualExpressionNode();
            }

            return null;
        }

        private GenericExpressionNode Factor()
        {
            // Checks for TokenTypes String, Numeric, Property, ItemMetadata, and ItemList.
            GenericExpressionNode arg = Arg();

            // If it's one of those, return it.
            if (arg != null)
            {
                return arg;
            }

            // If it's not one of those, check for other TokenTypes.
            Token current = _lexer.CurrentToken;
            if (Same(Token.TokenType.Function))
            {
                // Same() moves past the '(' as well as checking it, so call it outside the assertion
                bool hasLeftParenthesis = Same(Token.TokenType.LeftParenthesis);

                // The scanner only creates a Function token when '(' comes next
                Assumed.True(hasLeftParenthesis, "A function token must be followed by a left parenthesis.");

                var arglist = new List<GenericExpressionNode>();

                Arglist(arglist);

                return Same(Token.TokenType.RightParenthesis)
                    ? new FunctionCallExpressionNode(current.String, arglist)
                    : ThrowUnexpectedToken<GenericExpressionNode>();
            }

            if (Same(Token.TokenType.LeftParenthesis))
            {
                GenericExpressionNode child = Expr();
                return Same(Token.TokenType.RightParenthesis)
                    ? child
                    : ThrowUnexpectedToken<GenericExpressionNode>();
            }

            if (Same(Token.TokenType.Not))
            {
                OperatorExpressionNode notNode = new NotExpressionNode();
                GenericExpressionNode expr = Factor();
                if (expr == null)
                {
                    return ThrowUnexpectedToken<GenericExpressionNode>();
                }

                notNode.LeftChild = expr;
                return notNode;
            }

            return ThrowUnexpectedToken<GenericExpressionNode>();
        }

        private void Arglist(List<GenericExpressionNode> arglist)
        {
            if (!_lexer.IsNext(Token.TokenType.RightParenthesis))
            {
                Args(arglist);
            }
        }

        private void Args(List<GenericExpressionNode> arglist)
        {
            GenericExpressionNode arg = Arg();
            arglist.Add(arg);
            if (Same(Token.TokenType.Comma))
            {
                Args(arglist);
            }
        }

        private GenericExpressionNode Arg()
        {
            Token current = _lexer.CurrentToken;

            if (Same(Token.TokenType.String))
            {
                return CreateStringNode(current.String, current.Expandable);
            }

            if (Same(Token.TokenType.Numeric))
            {
                return new NumericExpressionNode(current.String);
            }

            if (Same(Token.TokenType.Property))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            if (Same(Token.TokenType.ItemMetadata))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            if (Same(Token.TokenType.ItemList))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            return null;
        }

        // Shared trees assign state slots only to expandable nodes; literals need no state (-1).
        private StringExpressionNode CreateStringNode(string value, bool expandable)
            => new(value, expandable, expandable ? StringNodeStateCount++ : -1);

        private bool Same(Token.TokenType token)
            => _lexer.IsNext(token) && (_lexer.Advance() || ThrowScannerError<bool>());

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> for the error that the scanner recorded.
        /// </summary>
        [DoesNotReturn]
        private void ThrowScannerError()
        {
            _errorPosition = _lexer.ErrorPosition;

            // Only some scanner errors have detail text, such as the unexpected character.
            if (_lexer.ErrorDetail != null)
            {
                ProjectErrorUtilities.ThrowInvalidProject(_location, _lexer.ErrorResource, _text, _errorPosition, _lexer.ErrorDetail);
            }
            else
            {
                ProjectErrorUtilities.ThrowInvalidProject(_location, _lexer.ErrorResource, _text, _errorPosition);
            }
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> for the error that the scanner recorded.
        /// </summary>
        /// <remarks>
        ///  This is never inlined. When the x86 .NET Framework JIT inlines it, every caller zero-fills a stack slot on
        ///  entry for the unused <see langword="default"/> return value, even though the error path doesn't run.
        /// </remarks>
        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private T ThrowScannerError<T>()
        {
            ThrowScannerError();
            return default;
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> reporting the next token as unexpected.
        /// </summary>
        [DoesNotReturn]
        private void ThrowUnexpectedToken()
        {
            // Error positions are reported to users as one-based.
            _errorPosition = _lexer.TokenPosition + 1;
            ProjectErrorUtilities.ThrowInvalidProject(
                _location, ResourceNames.UnexpectedTokenInCondition, _text, _lexer.CurrentToken.String, _errorPosition);
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> reporting the next token as unexpected.
        /// </summary>
        /// <remarks>
        ///  This is never inlined, for the same reason as <see cref="ThrowScannerError{T}"/>.
        /// </remarks>
        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private T ThrowUnexpectedToken<T>()
        {
            ThrowUnexpectedToken();
            return default;
        }
    }
}
