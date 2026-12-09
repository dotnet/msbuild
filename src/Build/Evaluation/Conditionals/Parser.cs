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

                return _lexer.IsNext(TokenKind.EndOfInput)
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
            if (!_lexer.IsNext(TokenKind.EndOfInput))
            {
                node = ExprPrime(node, ref hasAnd, ref hasOr);
            }

            _hasMixedAndOr |= hasAnd && hasOr;

            return node;
        }

        private GenericExpressionNode ExprPrime(GenericExpressionNode lhs, ref bool hasAnd, ref bool hasOr)
        {
            if (Same(TokenKind.EndOfInput))
            {
                return lhs;
            }

            if (Same(TokenKind.Or))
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

            if (!_lexer.IsNext(TokenKind.EndOfInput))
            {
                node = BooleanTermPrime(node, ref hasAnd);
            }

            return node;
        }

        private GenericExpressionNode BooleanTermPrime(GenericExpressionNode lhs, ref bool hasAnd)
        {
            if (_lexer.IsNext(TokenKind.EndOfInput))
            {
                return lhs;
            }

            if (Same(TokenKind.And))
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
            // Pick the node for the current token, or null if it isn't a relational operator.
            OperatorExpressionNode node = _lexer.CurrentToken.Kind switch
            {
                TokenKind.LessThan => new LessThanExpressionNode(),
                TokenKind.GreaterThan => new GreaterThanExpressionNode(),
                TokenKind.LessThanOrEqualTo => new LessThanOrEqualExpressionNode(),
                TokenKind.GreaterThanOrEqualTo => new GreaterThanOrEqualExpressionNode(),
                TokenKind.EqualTo => new EqualExpressionNode(),
                TokenKind.NotEqualTo => new NotEqualExpressionNode(),
                _ => null,
            };

            // Move past the operator only if it matched. Otherwise, leave it for the caller.
            if (node is not null)
            {
                AdvanceOrThrow();
            }

            return node;
        }

        private GenericExpressionNode Factor()
        {
            // Checks for the String, ExpandableString, Numeric, Property, ItemMetadata, and ItemList token kinds.
            GenericExpressionNode arg = Arg();

            // If it's one of those, return it.
            if (arg != null)
            {
                return arg;
            }

            // If it's not one of those, check for other token kinds.
            Token current = _lexer.CurrentToken;
            if (Same(TokenKind.Function))
            {
                // Same() moves past the '(' as well as checking it, so call it outside the assertion
                bool hasLeftParenthesis = Same(TokenKind.LeftParenthesis);

                // The scanner only creates a Function token when '(' comes next
                Assumed.True(hasLeftParenthesis, "A function token must be followed by a left parenthesis.");

                var arglist = new List<GenericExpressionNode>();

                Arglist(arglist);

                return Same(TokenKind.RightParenthesis)
                    ? new FunctionCallExpressionNode(current.Text, arglist)
                    : ThrowUnexpectedToken<GenericExpressionNode>();
            }

            if (Same(TokenKind.LeftParenthesis))
            {
                GenericExpressionNode child = Expr();
                return Same(TokenKind.RightParenthesis)
                    ? child
                    : ThrowUnexpectedToken<GenericExpressionNode>();
            }

            if (Same(TokenKind.Not))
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
            if (!_lexer.IsNext(TokenKind.RightParenthesis))
            {
                Args(arglist);
            }
        }

        private void Args(List<GenericExpressionNode> arglist)
        {
            GenericExpressionNode arg = Arg();
            arglist.Add(arg);
            if (Same(TokenKind.Comma))
            {
                Args(arglist);
            }
        }

        private GenericExpressionNode Arg()
        {
            Token current = _lexer.CurrentToken;

            // Pick the node for the current token, or null if it isn't an argument.
            GenericExpressionNode node = current.Kind switch
            {
                TokenKind.String => CreateStringNode(current.Text, expandable: false),
                TokenKind.ExpandableString => CreateStringNode(current.Text, expandable: true),
                TokenKind.Property => CreateStringNode(current.Text, expandable: true),
                TokenKind.ItemMetadata => CreateStringNode(current.Text, expandable: true),
                TokenKind.ItemList => CreateStringNode(current.Text, expandable: true),
                TokenKind.Numeric => new NumericExpressionNode(current.Text),
                _ => null,
            };

            // Move past the token only if it matched. Otherwise, leave it for the caller.
            if (node is not null)
            {
                AdvanceOrThrow();
            }

            return node;
        }

        // Shared trees assign state slots only to expandable nodes; literals need no state (-1).
        private StringExpressionNode CreateStringNode(string value, bool expandable)
            => new(value, expandable, expandable ? StringNodeStateCount++ : -1);

        private bool Same(TokenKind token)
            => _lexer.IsNext(token) && (_lexer.Advance() || ThrowScannerError<bool>());

        /// <summary>
        ///  Moves past the current token, or throws if the scanner reports an error for the next token.
        /// </summary>
        private void AdvanceOrThrow()
        {
            if (!_lexer.Advance())
            {
                ThrowScannerError();
            }
        }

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
                _location, ResourceNames.UnexpectedTokenInCondition, _text, _lexer.CurrentToken.Text, _errorPosition);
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
