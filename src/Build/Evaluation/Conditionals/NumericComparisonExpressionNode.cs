// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Internal;

namespace Microsoft.Build.Evaluation
{
    /// <summary>
    /// Evaluates a numeric comparison, such as less-than, or greater-or-equal-than
    /// Does not update conditioned properties table.
    /// </summary>
    internal abstract class NumericComparisonExpressionNode : OperatorExpressionNode
    {
        /// <summary>
        /// Compare numbers
        /// </summary>
        protected abstract bool Compare(double left, double right);

        /// <summary>
        /// Compare Versions. This is only intended to compare version formats like "A.B.C.D" which can otherwise not be compared numerically
        /// </summary>
        protected abstract bool Compare(Version left, Version right);

        /// <summary>
        /// Compare mixed numbers and Versions
        /// </summary>
        protected abstract bool Compare(Version left, double right);

        /// <summary>
        /// Compare mixed numbers and Versions
        /// </summary>
        protected abstract bool Compare(double left, Version right);

        /// <summary>
        /// Evaluate as boolean
        /// </summary>
        internal override bool BoolEvaluate(ConditionEvaluator.IConditionEvaluationState state)
        {
            bool isLeftNum = LeftChild.TryNumericEvaluate(state, out double leftNum);
            bool isRightNum = RightChild.TryNumericEvaluate(state, out double rightNum);

            // Numeric comparison takes precedence when both operands can be numbers.
            if (isLeftNum && isRightNum)
            {
                return Compare(leftNum, rightNum);
            }

            Version leftVersion;
            Version rightVersion;

            // At least one operand must be a version. Validate the non-numeric operand first,
            // so a failure does not trigger an unnecessary version parse of the other operand.
            if (isLeftNum)
            {
                if (RightChild.TryVersionEvaluate(state, out rightVersion))
                {
                    // A numeric operand may also be a version; prefer comparing two versions when possible.
                    return LeftChild.TryVersionEvaluate(state, out leftVersion)
                        ? Compare(leftVersion, rightVersion)
                        : Compare(leftNum, rightVersion);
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
                    return Compare(leftVersion, rightNum);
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
    }
}
