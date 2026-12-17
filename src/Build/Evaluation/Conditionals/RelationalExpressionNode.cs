// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using Microsoft.Build.Internal;

namespace Microsoft.Build.Evaluation;

/// <summary>
///  Evaluates a relational comparison of numbers or versions without updating conditioned properties.
/// </summary>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
internal sealed class RelationalExpressionNode : OperatorExpressionNode
{
    /// <summary>
    ///  The relational operator represented by this node.
    /// </summary>
    private readonly TokenKind _operatorKind;

    /// <summary>
    ///  Initializes a node for the specified relational operator.
    /// </summary>
    /// <param name="operatorKind">The relational operator.</param>
    public RelationalExpressionNode(TokenKind operatorKind)
    {
        Debug.Assert(operatorKind.IsRelationalOperator(), $"Expected a relational operator, but received {operatorKind}.");
        _operatorKind = operatorKind;
    }

    /// <summary>
    ///  Evaluates the relational comparison as a boolean.
    /// </summary>
    /// <param name="state">The condition evaluation state used for expansion and diagnostics.</param>
    /// <returns>
    ///  <see langword="true"/> if the comparison is satisfied; otherwise, <see langword="false"/>.
    /// </returns>
    internal override bool BoolEvaluate(ConditionEvaluator.IConditionEvaluationState state)
    {
        bool isLeftNum = LeftChild.TryNumericEvaluate(state, out double leftNum);
        bool isRightNum = RightChild.TryNumericEvaluate(state, out double rightNum);

        // Numeric comparison takes precedence when both operands can be numbers.
        if (isLeftNum && isRightNum)
        {
            return Compare(leftNum, rightNum);
        }

        ConditionVersion leftVersion;
        ConditionVersion rightVersion;

        // At least one operand must be a version. Validate the non-numeric operand first,
        // so a failure does not trigger an unnecessary version parse of the other operand.
        if (isLeftNum)
        {
            if (RightChild.TryVersionEvaluate(state, out rightVersion))
            {
                // A numeric operand may also be a version; prefer comparing two versions when possible.
                return LeftChild.TryVersionEvaluate(state, out leftVersion)
                    ? Compare(leftVersion, rightVersion)
                    : CompareMixed(leftNum, rightVersion);
            }
        }
        else if (LeftChild.TryVersionEvaluate(state, out leftVersion))
        {
            if (RightChild.TryVersionEvaluate(state, out rightVersion))
            {
                return Compare(leftVersion, rightVersion);
            }

            if (isRightNum)
            {
                return CompareMixed(leftVersion, rightNum);
            }
        }

        ProjectErrorUtilities.ThrowInvalidProject(
            state.ElementLocation,
            "ComparisonOnNonNumericExpression",
            state.Condition,
            /* helpfully display unexpanded token and expanded result in error message */
            isLeftNum ? RightChild.GetUnexpandedValue(state) : LeftChild.GetUnexpandedValue(state),
            isLeftNum ? RightChild.GetExpandedValue(state) : LeftChild.GetExpandedValue(state));

        return false;
    }

    /// <summary>
    ///  Compares two numbers using this node's relational operator.
    /// </summary>
    /// <param name="left">The left numeric operand.</param>
    /// <param name="right">The right numeric operand.</param>
    /// <returns>
    ///  The result of the relational comparison.
    /// </returns>
    /// <remarks>
    ///  Comparisons involving <see cref="double.NaN"/> return <see langword="false"/>.
    /// </remarks>
    private bool Compare(double left, double right)
        => _operatorKind switch
        {
            TokenKind.LessThan => left < right,
            TokenKind.GreaterThan => left > right,
            TokenKind.LessThanOrEqualTo => left <= right,
            _ => left >= right,
        };

    /// <summary>
    ///  Compares two versions component by component using this node's relational operator.
    /// </summary>
    /// <param name="left">The left version operand.</param>
    /// <param name="right">The right version operand.</param>
    /// <returns>
    ///  The result of the relational comparison.
    /// </returns>
    private bool Compare(ConditionVersion left, ConditionVersion right)
        => _operatorKind switch
        {
            TokenKind.LessThan => left < right,
            TokenKind.GreaterThan => left > right,
            TokenKind.LessThanOrEqualTo => left <= right,
            _ => left >= right,
        };

    /// <summary>
    ///  Compares a version's major component with a number using this node's relational operator.
    /// </summary>
    /// <param name="left">The left version operand.</param>
    /// <param name="right">The right numeric operand.</param>
    /// <returns>
    ///  The result of the relational comparison.
    /// </returns>
    /// <remarks>
    ///  If <paramref name="right"/> equals the version's <see cref="ConditionVersion.Major"/> component,
    ///  the version is treated as greater than the number.
    ///  For example, <c>8.0.0 &gt; 8</c> evaluates to <see langword="true"/>.
    /// </remarks>
    private bool CompareMixed(ConditionVersion left, double right)
        => _operatorKind is TokenKind.LessThan or TokenKind.LessThanOrEqualTo
            ? left.Major < right
            : left.Major >= right;

    /// <summary>
    ///  Compares a number with a version's major component using this node's relational operator.
    /// </summary>
    /// <param name="left">The left numeric operand.</param>
    /// <param name="right">The right version operand.</param>
    /// <returns>
    ///  The result of the relational comparison.
    /// </returns>
    /// <remarks>
    ///  If <paramref name="left"/> equals the version's <see cref="ConditionVersion.Major"/> component,
    ///  the number is treated as less than the version.
    ///  For example, <c>8 &lt; 8.0.0</c> evaluates to <see langword="true"/>.
    /// </remarks>
    private bool CompareMixed(double left, ConditionVersion right)
        => _operatorKind is TokenKind.LessThan or TokenKind.LessThanOrEqualTo
            ? left <= right.Major
            : left > right.Major;

    /// <summary>
    ///  Gets the operator and its operands for the debugger display.
    /// </summary>
    /// <value>
    ///  The operator symbol followed by the child expressions, enclosed in parentheses.
    /// </value>
    internal override string DebuggerDisplay
    {
        get
        {
            string symbol = _operatorKind switch
            {
                TokenKind.LessThan => "<",
                TokenKind.GreaterThan => ">",
                TokenKind.LessThanOrEqualTo => "<=",
                _ => ">=",
            };

            return $"({symbol} {LeftChild.DebuggerDisplay} {RightChild.DebuggerDisplay})";
        }
    }
}
