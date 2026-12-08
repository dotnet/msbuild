// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Internal;
using ElementLocation = Microsoft.Build.Construction.ElementLocation;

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
        private ParserOptions _options;
        private ElementLocation _elementLocation;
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
            string expression,
            ParserOptions optionSettings,
            ElementLocation elementLocation,
            LoggingContext loggingContext = null)
        {
            // We currently have no support (and no scenarios) for disallowing property references
            // in Conditions.
            Assumed.True((optionSettings & ParserOptions.AllowProperties) != 0, "Properties should always be allowed.");

            _options = optionSettings;
            _elementLocation = elementLocation;
            StringNodeStateCount = 0;
            _hasMixedAndOr = false;

            try
            {
                _lexer = new Scanner(expression, _options);

                if (!_lexer.Advance())
                {
                    return ThrowScannerError<ParsedCondition>(expression);
                }

                GenericExpressionNode node = Expr(expression);

                return _lexer.IsNext(Token.TokenType.EndOfInput)
                    ? new ParsedCondition(node, new NodeStateLayout(StringNodeStateCount))
                    : ThrowUnexpectedToken<ParsedCondition>(expression);
            }
            catch (InvalidProjectFileException)
            {
                // Failed parses cannot be published, so their diagnostics belong to this caller.
                LogWarnings(expression, loggingContext);
                throw;
            }
        }

        /// <summary>
        /// Reports compatibility warnings recorded by the most recent parse.
        /// </summary>
        internal void LogWarnings(string expression, LoggingContext loggingContext)
        {
            if (_hasMixedAndOr && loggingContext is not null)
            {
                loggingContext.LoggingService.LogWarning(
                    loggingContext.BuildEventContext,
                    DiagnosticSubcategory.None,
                    _elementLocation,
                    ResourceNames.ConditionMaybeEvaluatedIncorrectly,
                    expression);
            }
        }

        //
        // Top node of grammar
        //    See grammar for how the following methods relate to each
        //    other.
        //
        private GenericExpressionNode Expr(string expression)
        {
            // Track mixes like "A Or B And C" so we can warn users
            // to make the grouping explicit with parentheses.
            bool hasAnd = false;
            bool hasOr = false;
            GenericExpressionNode node = BooleanTerm(expression, ref hasAnd);
            if (!_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                node = ExprPrime(expression, node, ref hasAnd, ref hasOr);
            }

            _hasMixedAndOr |= hasAnd && hasOr;

            return node;
        }

        private GenericExpressionNode ExprPrime(string expression, GenericExpressionNode lhs, ref bool hasAnd, ref bool hasOr)
        {
            if (Same(expression, Token.TokenType.EndOfInput))
            {
                return lhs;
            }

            if (Same(expression, Token.TokenType.Or))
            {
                hasOr = true;
                OperatorExpressionNode orNode = new OrExpressionNode();
                GenericExpressionNode rhs = BooleanTerm(expression, ref hasAnd);
                orNode.LeftChild = lhs;
                orNode.RightChild = rhs;
                return ExprPrime(expression, orNode, ref hasAnd, ref hasOr);
            }

            // I think this is ok.  ExprPrime always shows up at
            // the rightmost side of the grammar rhs, the EndOfInput case
            // takes care of things
            return lhs;
        }

        private GenericExpressionNode BooleanTerm(string expression, ref bool hasAnd)
        {
            GenericExpressionNode node = RelationalExpr(expression);

            if (node == null)
            {
                return ThrowUnexpectedToken<GenericExpressionNode>(expression);
            }

            if (!_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                node = BooleanTermPrime(expression, node, ref hasAnd);
            }

            return node;
        }

        private GenericExpressionNode BooleanTermPrime(string expression, GenericExpressionNode lhs, ref bool hasAnd)
        {
            if (_lexer.IsNext(Token.TokenType.EndOfInput))
            {
                return lhs;
            }

            if (Same(expression, Token.TokenType.And))
            {
                hasAnd = true;
                GenericExpressionNode rhs = RelationalExpr(expression);
                if (rhs == null)
                {
                    return ThrowUnexpectedToken<GenericExpressionNode>(expression);
                }

                OperatorExpressionNode andNode = new AndExpressionNode();
                andNode.LeftChild = lhs;
                andNode.RightChild = rhs;
                return BooleanTermPrime(expression, andNode, ref hasAnd);
            }

            // Should this be error case?
            return lhs;
        }

        private GenericExpressionNode RelationalExpr(string expression)
        {
            GenericExpressionNode lhs = Factor(expression);
            if (lhs == null)
            {
                return ThrowUnexpectedToken<GenericExpressionNode>(expression);
            }

            OperatorExpressionNode node = RelationalOperation(expression);
            if (node == null)
            {
                return lhs;
            }

            GenericExpressionNode rhs = Factor(expression);
            node.LeftChild = lhs;
            node.RightChild = rhs;
            return node;
        }

        private OperatorExpressionNode RelationalOperation(string expression)
        {
            if (Same(expression, Token.TokenType.LessThan))
            {
                return new LessThanExpressionNode();
            }

            if (Same(expression, Token.TokenType.GreaterThan))
            {
                return new GreaterThanExpressionNode();
            }

            if (Same(expression, Token.TokenType.LessThanOrEqualTo))
            {
                return new LessThanOrEqualExpressionNode();
            }

            if (Same(expression, Token.TokenType.GreaterThanOrEqualTo))
            {
                return new GreaterThanOrEqualExpressionNode();
            }

            if (Same(expression, Token.TokenType.EqualTo))
            {
                return new EqualExpressionNode();
            }

            if (Same(expression, Token.TokenType.NotEqualTo))
            {
                return new NotEqualExpressionNode();
            }

            return null;
        }

        private GenericExpressionNode Factor(string expression)
        {
            // Checks for TokenTypes String, Numeric, Property, ItemMetadata, and ItemList.
            GenericExpressionNode arg = Arg(expression);

            // If it's one of those, return it.
            if (arg != null)
            {
                return arg;
            }

            // If it's not one of those, check for other TokenTypes.
            Token current = _lexer.CurrentToken;
            if (Same(expression, Token.TokenType.Function))
            {
                // Same() moves past the '(' as well as checking it, so call it outside the assertion
                bool hasLeftParenthesis = Same(expression, Token.TokenType.LeftParenthesis);

                // The scanner only creates a Function token when '(' comes next
                Assumed.True(hasLeftParenthesis, "A function token must be followed by a left parenthesis.");

                var arglist = new List<GenericExpressionNode>();

                Arglist(expression, arglist);

                return Same(expression, Token.TokenType.RightParenthesis)
                    ? new FunctionCallExpressionNode(current.String, arglist)
                    : ThrowUnexpectedToken<GenericExpressionNode>(expression);
            }

            if (Same(expression, Token.TokenType.LeftParenthesis))
            {
                GenericExpressionNode child = Expr(expression);
                return Same(expression, Token.TokenType.RightParenthesis)
                    ? child
                    : ThrowUnexpectedToken<GenericExpressionNode>(expression);
            }

            if (Same(expression, Token.TokenType.Not))
            {
                OperatorExpressionNode notNode = new NotExpressionNode();
                GenericExpressionNode expr = Factor(expression);
                if (expr == null)
                {
                    return ThrowUnexpectedToken<GenericExpressionNode>(expression);
                }

                notNode.LeftChild = expr;
                return notNode;
            }

            return ThrowUnexpectedToken<GenericExpressionNode>(expression);
        }

        private void Arglist(string expression, List<GenericExpressionNode> arglist)
        {
            if (!_lexer.IsNext(Token.TokenType.RightParenthesis))
            {
                Args(expression, arglist);
            }
        }

        private void Args(string expression, List<GenericExpressionNode> arglist)
        {
            GenericExpressionNode arg = Arg(expression);
            arglist.Add(arg);
            if (Same(expression, Token.TokenType.Comma))
            {
                Args(expression, arglist);
            }
        }

        private GenericExpressionNode Arg(string expression)
        {
            Token current = _lexer.CurrentToken;

            if (Same(expression, Token.TokenType.String))
            {
                return CreateStringNode(current.String, current.Expandable);
            }

            if (Same(expression, Token.TokenType.Numeric))
            {
                return new NumericExpressionNode(current.String);
            }

            if (Same(expression, Token.TokenType.Property))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            if (Same(expression, Token.TokenType.ItemMetadata))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            if (Same(expression, Token.TokenType.ItemList))
            {
                return CreateStringNode(current.String, expandable: true);
            }

            return null;
        }

        // Shared trees assign state slots only to expandable nodes; literals need no state (-1).
        private StringExpressionNode CreateStringNode(string value, bool expandable)
            => new(value, expandable, expandable ? StringNodeStateCount++ : -1);

        private bool Same(string expression, Token.TokenType token)
            => _lexer.IsNext(token) && (_lexer.Advance() || ThrowScannerError<bool>(expression));

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> for the error that the scanner recorded.
        /// </summary>
        /// <param name="expression">The condition expression being parsed.</param>
        [DoesNotReturn]
        private void ThrowScannerError(string expression)
        {
            _errorPosition = _lexer.ErrorPosition;

            // Only some scanner errors have detail text, such as the unexpected character.
            if (_lexer.ErrorDetail != null)
            {
                ProjectErrorUtilities.ThrowInvalidProject(_elementLocation, _lexer.ErrorResource, expression, _errorPosition, _lexer.ErrorDetail);
            }
            else
            {
                ProjectErrorUtilities.ThrowInvalidProject(_elementLocation, _lexer.ErrorResource, expression, _errorPosition);
            }
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> for the error that the scanner recorded.
        /// </summary>
        /// <param name="expression">The condition expression being parsed.</param>
        /// <remarks>
        ///  This is never inlined. When the x86 .NET Framework JIT inlines it, every caller zero-fills a stack slot on
        ///  entry for the unused <see langword="default"/> return value, even though the error path doesn't run.
        /// </remarks>
        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private T ThrowScannerError<T>(string expression)
        {
            ThrowScannerError(expression);
            return default;
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> reporting the next token as unexpected.
        /// </summary>
        /// <param name="expression">The condition expression being parsed.</param>
        [DoesNotReturn]
        private void ThrowUnexpectedToken(string expression)
        {
            // Error positions are reported to users as one-based.
            _errorPosition = _lexer.TokenPosition + 1;
            ProjectErrorUtilities.ThrowInvalidProject(
                _elementLocation, ResourceNames.UnexpectedTokenInCondition, expression, _lexer.IsNextString(), _errorPosition);
        }

        /// <summary>
        ///  Throws an <see cref="InvalidProjectFileException"/> reporting the next token as unexpected.
        /// </summary>
        /// <param name="expression">The condition expression being parsed.</param>
        /// <remarks>
        ///  This is never inlined, for the same reason as <see cref="ThrowScannerError{T}"/>.
        /// </remarks>
        [DoesNotReturn]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private T ThrowUnexpectedToken<T>(string expression)
        {
            ThrowUnexpectedToken(expression);
            return default;
        }
    }
}
