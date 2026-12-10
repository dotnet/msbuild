// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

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
    /// <summary>
    ///  Parses an MSBuild condition into a tree of <see cref="GenericExpressionNode"/> objects.
    /// </summary>
    /// <remarks>
    ///  <para>
    ///   Call <see cref="Parse"/> to get a <see cref="ParsedCondition"/>, then evaluate it through
    ///   <see cref="ConditionEvaluator.ConditionEvaluationState{P, I}.Evaluate"/> so that its private state is
    ///   initialized and released. After a successful parse, report warnings with <see cref="LogWarnings"/>.
    ///  </para>
    ///  <para>
    ///   The parser reads tokens from <see cref="Scanner"/> by recursive descent, with a method for each rule of this
    ///   grammar:
    ///  </para>
    ///  <code>
    ///   or-expression         = and-expression { "or" and-expression }                  ; OrExpression
    ///   and-expression        = comparison-expression { "and" comparison-expression }   ; AndExpression
    ///   comparison-expression = operand [ comparison-operator operand ]                 ; ComparisonExpression
    ///   comparison-operator   = "&lt;" | "&gt;" | "&lt;=" | "&gt;=" | "==" | "!="       ; ComparisonOperator
    ///   operand               = argument                                                ; Operand
    ///                         | function-call
    ///                         | "(" or-expression ")"
    ///                         | "!" operand
    ///   function-call         = function-name "(" [ argument ] { "," [ argument ] } ")" ; FunctionCall
    ///   argument              = quoted-string | simple-string | number                  ; Argument
    ///                         | property | item-metadata | item-list
    ///  </code>
    ///  <para>
    ///   The token names match the grammar in <see cref="Scanner"/>. The whole condition must be a single
    ///   <c>or-expression</c>. <c>or</c> has the lowest precedence, then <c>and</c>, then comparisons, then <c>!</c>.
    ///   So <c>!a == b</c> means <c>(!a) == b</c>, and comparisons don't chain: <c>a == b == c</c> is an error.
    ///  </para>
    ///  <para>
    ///   Function arguments are limited to <c>argument</c>, so they can't be function calls, comparisons, or
    ///   expressions in parentheses. An empty argument, as in <c>Foo(a, )</c>, adds a <see langword="null"/> entry to
    ///   the argument list.
    ///  </para>
    ///  <para>
    ///   When <c>and</c> and <c>or</c> are mixed at the same level without parentheses, as in <c>a or b and c</c>,
    ///   <see cref="LogWarnings"/> warns that the condition may not be evaluated as intended.
    ///  </para>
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
        ///  Gets the number of evaluation-state slots assigned to expandable string nodes in the parsed condition.
        /// </summary>
        internal int StringNodeStateCount { get; private set; }

        /// <summary>
        ///  Creates a parser. Call <see cref="Parse"/> to parse a condition.
        /// </summary>
        internal Parser()
        {
            // nothing to see here, move along.
        }

        /// <summary>
        ///  Parses a condition and records compatibility warnings.
        /// </summary>
        /// <param name="text">The condition to parse.</param>
        /// <param name="options">The kinds of references that the condition may contain.</param>
        /// <param name="location">The location of the condition, used in errors and warnings.</param>
        /// <param name="loggingContext">
        ///  The context used to report warnings if the parse fails, or <see langword="null"/> to skip them.
        /// </param>
        /// <returns>
        ///  The parsed condition.
        /// </returns>
        /// <exception cref="InvalidProjectFileException">The condition is malformed.</exception>
        /// <remarks>
        ///  <paramref name="loggingContext"/> is only used to report warnings before a parse failure is thrown. After
        ///  a successful parse, call <see cref="LogWarnings"/> to report them.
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

                GenericExpressionNode node = OrExpression();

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
        ///  Reports the compatibility warnings recorded by the most recent parse.
        /// </summary>
        /// <param name="loggingContext">The context to report warnings to, or <see langword="null"/> to skip them.</param>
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

        /// <summary>
        ///  Parses an <c>or-expression</c>: one or more <c>and</c> expressions joined by <c>or</c>.
        /// </summary>
        /// <returns>
        ///  The node for the expression. Multiple <c>or</c> operators group from the left, so <c>a or b or c</c> means
        ///  <c>(a or b) or c</c>.
        /// </returns>
        /// <remarks>
        ///  This is the top rule of the grammar, used for the whole condition and for each expression in parentheses.
        ///  It also records whether <c>and</c> and <c>or</c> are mixed at this level, for <see cref="LogWarnings"/>.
        /// </remarks>
        private GenericExpressionNode OrExpression()
        {
            // Track mixes like "A Or B And C" so we can warn users
            // to make the grouping explicit with parentheses.
            bool hasAnd = false;
            bool hasOr = false;

            GenericExpressionNode node = AndExpression(ref hasAnd);

            // Each "or" makes the expression so far the left operand of a new node.
            while (TryConsume(TokenKind.Or))
            {
                hasOr = true;
                node = new OrExpressionNode
                {
                    LeftChild = node,
                    RightChild = AndExpression(ref hasAnd),
                };
            }

            _hasMixedAndOr |= hasAnd && hasOr;

            return node;
        }

        /// <summary>
        ///  Parses an <c>and-expression</c>: one or more comparison expressions joined by <c>and</c>.
        /// </summary>
        /// <param name="hasAnd">Set to <see langword="true"/> when an <c>and</c> is found.</param>
        /// <returns>
        ///  The node for the expression. Multiple <c>and</c> operators group from the left, so <c>a and b and c</c>
        ///  means <c>(a and b) and c</c>.
        /// </returns>
        private GenericExpressionNode AndExpression(ref bool hasAnd)
        {
            GenericExpressionNode node = ComparisonExpression();

            // Each "and" makes the expression so far the left operand of a new node.
            while (TryConsume(TokenKind.And))
            {
                hasAnd = true;
                node = new AndExpressionNode
                {
                    LeftChild = node,
                    RightChild = ComparisonExpression(),
                };
            }

            return node;
        }

        /// <summary>
        ///  Parses a <c>comparison-expression</c>: an operand, optionally compared with a second operand.
        /// </summary>
        /// <returns>
        ///  The operand alone, or a comparison node whose children are the two operands.
        /// </returns>
        private GenericExpressionNode ComparisonExpression()
        {
            GenericExpressionNode lhs = Operand();

            OperatorExpressionNode node = ComparisonOperator();
            if (node is null)
            {
                return lhs;
            }

            node.LeftChild = lhs;
            node.RightChild = Operand();
            return node;
        }

        /// <summary>
        ///  Parses a <c>comparison-operator</c>, if the current token is one.
        /// </summary>
        /// <returns>
        ///  A new comparison node without children; or <see langword="null"/> if the current token isn't a comparison
        ///  operator, in which case the token is left for the caller.
        /// </returns>
        private OperatorExpressionNode ComparisonOperator()
        {
            // Pick the node for the current token, or null if it isn't a comparison operator.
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

        /// <summary>
        ///  Parses an <c>operand</c>: an argument, a function call, an expression in parentheses, or <c>!</c> followed by
        ///  an operand.
        /// </summary>
        /// <returns>
        ///  The node for the operand.
        /// </returns>
        /// <exception cref="InvalidProjectFileException">The current token can't start an operand.</exception>
        private GenericExpressionNode Operand()
        {
            // Checks for the String, ExpandableString, Numeric, Property, ItemMetadata, and ItemList token kinds.
            GenericExpressionNode arg = Argument();

            // If it's one of those, return it.
            if (arg is not null)
            {
                return arg;
            }

            // If it's not one of those, check for other token kinds.
            Token current = _lexer.CurrentToken;
            switch (current.Kind)
            {
                case TokenKind.Function:
                    return FunctionCall(current);

                case TokenKind.LeftParenthesis:
                    {
                        // Move past the '(', then parse the expression inside.
                        AdvanceOrThrow();

                        GenericExpressionNode child = OrExpression();
                        Expect(TokenKind.RightParenthesis);
                        return child;
                    }

                case TokenKind.Not:
                    // Move past the '!', then parse its operand.
                    AdvanceOrThrow();

                    return new NotExpressionNode
                    {
                        LeftChild = Operand(),
                    };

                default:
                    return ThrowUnexpectedToken<GenericExpressionNode>();
            }
        }

        /// <summary>
        ///  Parses a <c>function-call</c>: a function name, then its arguments in parentheses, separated by commas.
        /// </summary>
        /// <param name="name">The <see cref="TokenKind.Function"/> token for the function name, which is the current token.</param>
        /// <returns>
        ///  The node for the function call. An empty argument, as in <c>Foo(a, )</c>, adds a <see langword="null"/>
        ///  entry to its argument list.
        /// </returns>
        /// <exception cref="InvalidProjectFileException">
        ///  The arguments aren't followed by a closing parenthesis, or the scanner reported an error.
        /// </exception>
        private FunctionCallExpressionNode FunctionCall(Token name)
        {
            // Move past the function name.
            AdvanceOrThrow();

            // TryConsume() moves past the '(' as well as checking it, so call it outside the assertion
            bool hasLeftParenthesis = TryConsume(TokenKind.LeftParenthesis);

            // The scanner only creates a Function token when '(' comes next
            Assumed.True(hasLeftParenthesis, "A function token must be followed by a left parenthesis.");

            var arglist = new List<GenericExpressionNode>();

            // Add each argument, including empty ones, until there are no more commas.
            if (!_lexer.IsNext(TokenKind.RightParenthesis))
            {
                do
                {
                    arglist.Add(Argument());
                }
                while (TryConsume(TokenKind.Comma));
            }

            Expect(TokenKind.RightParenthesis);
            return new FunctionCallExpressionNode(name.Text, arglist);
        }

        /// <summary>
        ///  Parses an <c>argument</c>, if the current token is one: a string, a number, or a property, item metadata, or
        ///  item list reference.
        /// </summary>
        /// <returns>
        ///  A string or number node; or <see langword="null"/> if the current token isn't an argument, in which case
        ///  the token is left for the caller.
        /// </returns>
        private GenericExpressionNode Argument()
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

        /// <summary>
        ///  Creates a string node, assigning it an evaluation-state slot if it's expandable.
        /// </summary>
        /// <param name="value">The text of the string.</param>
        /// <param name="expandable">
        ///  <see langword="true"/> if <paramref name="value"/> may need expansion during evaluation; otherwise,
        ///  <see langword="false"/>.
        /// </param>
        /// <returns>
        ///  The new string node.
        /// </returns>
        /// <remarks>
        ///  Parsed trees can be shared, so only expandable nodes get state slots. Literal nodes need no state and get
        ///  <c>-1</c>.
        /// </remarks>
        private StringExpressionNode CreateStringNode(string value, bool expandable)
            => new(value, expandable, expandable ? StringNodeStateCount++ : -1);

        /// <summary>
        ///  Moves past the current token if it's of the specified kind.
        /// </summary>
        /// <param name="kind">The token kind to match.</param>
        /// <returns>
        ///  <see langword="true"/> if the current token matched and the parser moved past it; otherwise,
        ///  <see langword="false"/>, and the current token is left for the caller.
        /// </returns>
        /// <exception cref="InvalidProjectFileException">
        ///  The current token matched, but the scanner reported an error for the next token.
        /// </exception>
        private bool TryConsume(TokenKind kind)
            => _lexer.IsNext(kind) && (_lexer.Advance() || ThrowScannerError<bool>());

        /// <summary>
        ///  Moves past a required token, or reports the current token as unexpected.
        /// </summary>
        /// <param name="kind">The token kind that must come next.</param>
        /// <exception cref="InvalidProjectFileException">
        ///  The current token isn't of kind <paramref name="kind"/>, or the scanner reported an error for the token
        ///  after it.
        /// </exception>
        private void Expect(TokenKind kind)
        {
            if (!TryConsume(kind))
            {
                ThrowUnexpectedToken();
            }
        }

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
            if (_lexer.ErrorDetail is not null)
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
