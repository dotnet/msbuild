// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Shared;
using Microsoft.NET.StringTools;

namespace Microsoft.Build.Evaluation;

internal partial class Expander<P, I>
{
    /// <summary>
    /// How the property and item passes write each part of an expression to their output.
    /// </summary>
    /// <remarks>
    /// Implementations are structs passed as generic arguments, so each pass is compiled separately for each writer and
    /// the normal expansion with <see cref="DefaultExpansionWriter"/> has no indirection.
    /// </remarks>
    private interface IExpansionWriter
    {
        /// <summary>
        /// Property pass: returns the value appended for the property body at <paramref name="startIndex"/>.
        /// </summary>
        object? ExpandPropertyReference(in PropertyExpander expander, string expression, int startIndex, int length, PropertyExpander.PropertyReferenceFlags flags);

        /// <summary>
        /// Item pass: returns the result for an expression that contains no item expressions.
        /// </summary>
        string ExpandExpression(string expression);

        /// <summary>
        /// Item pass: writes the <paramref name="length"/> characters of <paramref name="expression"/> from
        /// <paramref name="startIndex"/>, a part that lies outside item expressions. With no item expressions, that is the whole expression.
        /// </summary>
        void WriteExpression(SpanBasedStringBuilder output, string expression, int startIndex, int length);

        /// <summary>
        /// Item pass: writes the item expression <paramref name="capture"/> found in <paramref name="expression"/>.
        /// Returns true if <see cref="ExpanderOptions.BreakOnNotEmpty"/> stopped it early.
        /// </summary>
        bool WriteItemExpression(SpanBasedStringBuilder output, Expander<P, I> expander, string expression, ExpressionShredder.ItemExpressionCapture capture, IItemProvider<I> items, ExpanderOptions options, IElementLocation elementLocation);
    }

    /// <summary>
    /// The normal expansion.
    /// </summary>
    private readonly struct DefaultExpansionWriter : IExpansionWriter
    {
        public object? ExpandPropertyReference(in PropertyExpander expander, string expression, int startIndex, int length, PropertyExpander.PropertyReferenceFlags flags)
            => expander.ExpandProperty(expression, startIndex, length, flags);

        public string ExpandExpression(string expression) => expression;

        public void WriteExpression(SpanBasedStringBuilder output, string expression, int startIndex, int length)
            => output.Append(expression, startIndex, length);

        public bool WriteItemExpression(SpanBasedStringBuilder output, Expander<P, I> expander, string expression, ExpressionShredder.ItemExpressionCapture capture, IItemProvider<I> items, ExpanderOptions options, IElementLocation elementLocation)
            => ItemExpander.ExpandExpressionCaptureIntoStringBuilder(expander, capture, items, elementLocation, output, options);
    }
}
