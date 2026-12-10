// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Execution;
using Microsoft.Build.Expansion;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Microsoft.NET.StringTools;
using ProjectItemInstanceFactory = Microsoft.Build.Execution.ProjectItemInstance.TaskItem.ProjectItemInstanceFactory;

namespace Microsoft.Build.Evaluation;

/// <summary>
/// Precompute state for precompute-phase expansion of a compute step.
/// </summary>
internal sealed class PrecomputePhaseContext(ComputePhaseState state, ComputeStepCapture capture, ProjectInstance project, bool expandMetadata)
{
    internal ComputePhaseState State => state;

    internal ComputeStepCapture Capture => capture;

    internal ProjectInstance Project => project;

    /// <summary>
    /// True if metadata is substituted in the precompute phase, from a precompute batch. False if batching is left for the compute phase.
    /// </summary>
    internal bool ExpandMetadata => expandMetadata;
}

internal partial class Expander<P, I>
{
    /// <summary>
    /// Precompute-phase expansion of compute work: substitutes precompute values and leaves references to compute-phase values as text,
    /// so that compute-phase expansion, the normal expander run on the result during compute, produces what a normal build produces.
    /// </summary>
    /// <remarks>
    /// Runs the normal metadata, property, and item passes, with <see cref="PrecomputePhaseWriter"/> as their writer.
    /// A precompute value is written as text only if it is plain, so compute-phase expansion cannot read syntax in it. Any other value is
    /// written as a temporary, which compute-phase expansion substitutes once without rescanning, as a normal build substitutes the value.
    /// An item expression of precompute items with no compute-phase reference or temporary is evaluated into a temporary.
    /// A condition is evaluated during compute, so in a condition nothing is evaluated: property functions are left as text with
    /// precompute properties inside them as temporaries, item expressions are left as text with precompute item types replaced by
    /// snapshots, and a precompute value outside quotes is a temporary, so it stays one operand.
    /// </remarks>
    internal string ExpandPrecomputePhase(string expression, PrecomputePhaseContext context, bool isCondition, IElementLocation elementLocation)
    {
        if (expression.Length == 0)
        {
            return expression;
        }

        PrecomputePhaseState state = new(this, context, isCondition, elementLocation);

        string result = expression;
        if (context.ExpandMetadata)
        {
            if (isCondition)
            {
                result = state.ReplaceUnquotedMetadata(result, _metadata);
            }

            result = MetadataExpander.ExpandMetadataLeaveEscaped(result, new PrecomputePhaseMetadataTable(_metadata, isCondition), ExpanderOptions.ExpandMetadata, elementLocation, _loggingContext);
        }
        else
        {
            state.KeepMetadata(result);
        }

        PrecomputePhaseWriter writer = new(state);
        result = PropertyExpander.ExpandPropertiesLeaveEscaped(result, _properties, ExpanderOptions.ExpandAll, elementLocation, _propertiesUseTracker, _fileSystem, writer);
        return ItemExpander.ExpandItemVectorsIntoString(this, result, _items, ExpanderOptions.ExpandAll, elementLocation, writer);
    }

    /// <summary>
    /// Writes the precompute-phase result. Text outside item expressions is copied unchanged.
    /// </summary>
    private readonly struct PrecomputePhaseWriter(PrecomputePhaseState state) : IExpansionWriter
    {
        public object? ExpandPropertyReference(in PropertyExpander expander, string expression, int startIndex, int length, PropertyExpander.PropertyReferenceFlags flags)
            => expander.ExpandPrecomputePhaseReference(state, expression, startIndex, length, flags, alwaysTemporary: false);

        public string ExpandExpression(string expression) => expression;

        public void WriteExpression(SpanBasedStringBuilder output, string expression, int startIndex, int length)
            => output.Append(expression, startIndex, length);

        public bool WriteItemExpression(SpanBasedStringBuilder output, Expander<P, I> expander, string expression, ExpressionShredder.ItemExpressionCapture capture, IItemProvider<I> items, ExpanderOptions options, IElementLocation elementLocation)
        {
            state.WriteItemExpression(output, expression, capture);
            return false;
        }
    }

    /// <summary>
    /// Writes the rest of a property function left for the compute phase: each precompute value becomes a temporary, because a normal
    /// build parses the function before substituting values. Used only for the property pass.
    /// </summary>
    private readonly struct PrecomputePhaseTemporaryWriter(PrecomputePhaseState state) : IExpansionWriter
    {
        public object? ExpandPropertyReference(in PropertyExpander expander, string expression, int startIndex, int length, PropertyExpander.PropertyReferenceFlags flags)
            => expander.ExpandPrecomputePhaseReference(state, expression, startIndex, length, flags, alwaysTemporary: true);

        public string ExpandExpression(string expression)
            => Assumed.Unreachable<string>();

        public void WriteExpression(SpanBasedStringBuilder output, string expression, int startIndex, int length)
            => Assumed.Unreachable();

        public bool WriteItemExpression(SpanBasedStringBuilder output, Expander<P, I> expander, string expression, ExpressionShredder.ItemExpressionCapture capture, IItemProvider<I> items, ExpanderOptions options, IElementLocation elementLocation)
            => Assumed.Unreachable<bool>();
    }

    private readonly ref partial struct PropertyExpander
    {
        /// <summary>
        /// Expands a property reference in the precompute phase. A compute-phase property, or a property function that reads one or is in
        /// a condition, is kept as text. Any other reference is expanded as the property pass would; its value is written as text if it is plain,
        /// <paramref name="alwaysTemporary"/> is false, and it is not outside quotes in a condition, and as a temporary otherwise.
        /// </summary>
        internal string ExpandPrecomputePhaseReference(PrecomputePhaseState state, string expression, int startIndex, int length, PropertyReferenceFlags flags, bool alwaysTemporary)
        {
            if ((flags & PropertyReferenceFlags.PotentialPropertyFunction) != 0 && (state.IsCondition || ReadsComputeValue(state, expression, startIndex, length)))
            {
                state.VerifyNotItemType(expression, startIndex - 2, length + 3);
                return DeferFunction(state, expression, startIndex, length);
            }

            if ((flags & PropertyReferenceFlags.PotentialSpecialSyntax) == 0)
            {
                string name = expression.Substring(startIndex, length);
                if (state.IsTemporary(name))
                {
                    return expression.Substring(startIndex - 2, length + 3);
                }

                if (state.IsComputePhaseProperty(name))
                {
                    state.VerifyNotItemType(expression, startIndex - 2, length + 3);
                    state.RecordRead(name);
                    return expression.Substring(startIndex - 2, length + 3);
                }
            }

            object value = ExpandProperty(expression, startIndex, length, flags);

            // The conversion the property pass applies to a whole-expression value or to a concatenated value.
            bool isWholeExpression = startIndex == 2 && (flags & PropertyReferenceFlags.EndsExpression) != 0;
            string text = FileUtilities.MaybeAdjustFilePath(isWholeExpression ? PropertyValueConverter.ToString(value) : value?.ToString() ?? string.Empty);

            return alwaysTemporary || !IsPlain(text) || (state.IsCondition && IsOutsideQuotes(expression, startIndex - 2))
                ? "$(" + state.AddPropertyTemporary(GetReferenceName(expression, startIndex, length), text) + ")"
                : text;
        }

        /// <summary>
        /// True if a value has nothing compute-phase expansion could read as syntax: no <c>$</c>, <c>%</c>, <c>@</c>, or <c>'</c>, and no
        /// leading <c>(</c>, which could join a literal <c>$</c> or <c>%</c> before it.
        /// </summary>
        private static bool IsPlain(string text)
            => text.IndexOfAny(s_precomputePhaseSyntaxCharacters) < 0 && (text.Length == 0 || text[0] != '(');

        /// <summary>
        /// True if the text reads a compute-phase property: as the receiver of a property function, or in a property reference.
        /// </summary>
        /// <remarks>
        /// Checked before a property function runs, so no function runs twice when it is deferred.
        /// </remarks>
        private static bool ReadsComputeValue(PrecomputePhaseState state, string expression, int startIndex, int length)
        {
            if (TryGetReceiver(expression, startIndex, length, out int nameStart, out int nameLength)
                && state.IsComputePhaseProperty(expression.Substring(nameStart, nameLength)))
            {
                return true;
            }

            int end = startIndex + length;
            int markerIndex = ExpressionShredder.IndexOfPropertyMarker(expression, startIndex);

            while (markerIndex >= 0 && markerIndex < end && TryGetPropertyInfo(expression, markerIndex, out int bodyLength, out _))
            {
                int bodyStart = markerIndex + 2;
                bool readsComputeValue = IsValidPropertyName(expression, bodyStart, bodyLength)
                    ? state.IsComputePhaseProperty(expression.Substring(bodyStart, bodyLength))
                    : ReadsComputeValue(state, expression, bodyStart, bodyLength);

                if (readsComputeValue)
                {
                    return true;
                }

                markerIndex = ExpressionShredder.IndexOfPropertyMarker(expression, bodyStart + bodyLength + 1);
            }

            return false;
        }

        /// <summary>
        /// Writes a property function that reads a compute-phase value for the compute phase. A precompute receiver, and the precompute
        /// references in the rest of the function, become temporaries, so compute-phase expansion evaluates it as a normal build would.
        /// </summary>
        private string DeferFunction(PrecomputePhaseState state, string expression, int startIndex, int length)
        {
            string receiver = string.Empty;
            int restStart = startIndex;

            if (TryGetReceiver(expression, startIndex, length, out int nameStart, out int nameLength))
            {
                string name = expression.Substring(nameStart, nameLength);
                if (state.IsComputePhaseProperty(name))
                {
                    state.RecordRead(name);
                    receiver = name;
                }
                else
                {
                    receiver = state.AddPropertyTemporary(name, LookupProperty(name));
                }

                restStart = nameStart + nameLength;
            }

            string rest = ExpandPropertiesLeaveEscaped(expression.Substring(restStart, startIndex + length - restStart), _properties, _options, _elementLocation, _propertiesUseTracker, _fileSystem, new PrecomputePhaseTemporaryWriter(state));

            return string.Concat("$(", receiver, rest, ")");
        }

        /// <summary>
        /// The name a temporary for the reference is based on: the property, the receiver of a function, or "Value".
        /// </summary>
        private static string GetReferenceName(string expression, int startIndex, int length)
        {
            if (IsValidPropertyName(expression, startIndex, length))
            {
                return expression.Substring(startIndex, length);
            }

            return TryGetReceiver(expression, startIndex, length, out int nameStart, out int nameLength)
                ? expression.Substring(nameStart, nameLength)
                : "Value";
        }

        /// <summary>
        /// Finds the receiver of an instance function or indexer: the name at the start of the body, followed by <c>.</c>
        /// or <c>[</c>, as <see cref="Function.ExtractPropertyFunction"/> and <c>ExpandPropertyBody</c> find it.
        /// </summary>
        private static bool TryGetReceiver(string expression, int startIndex, int length, out int nameStart, out int nameLength)
        {
            nameStart = startIndex;
            nameLength = length;
            expression.TrimBounds(ref nameStart, ref nameLength);

            int limit = nameStart + nameLength;
            int end = nameStart;
            if (end < limit && XmlUtilities.IsValidInitialElementNameCharacter(expression[end]))
            {
                do
                {
                    end++;
                }
                while (end < limit && XmlUtilities.IsValidSubsequentElementNameCharacter(expression[end]));
            }

            nameLength = end - nameStart;

            int next = end;
            while (next < limit && char.IsWhiteSpace(expression[next]))
            {
                next++;
            }

            return nameLength > 0 && next < limit && expression[next] is '.' or '[';
        }
    }

    private static readonly char[] s_precomputePhaseSyntaxCharacters = ['$', '%', '@', '\''];

    /// <summary>
    /// True if the reference at <paramref name="markerIndex"/> is outside quotes in a condition, where the condition scanner reads it as
    /// one operand. Scans as the scanner does: outside quotes, property, item, and metadata references are skipped whole, and inside
    /// quotes, item lists are. A reference nested in another is not outside quotes.
    /// </summary>
    private static bool IsOutsideQuotes(string expression, int markerIndex)
    {
        bool inQuotes = false;
        for (int i = 0; i < markerIndex; i++)
        {
            char c = expression[i];
            if (c == '\'')
            {
                inQuotes = !inQuotes;
            }
            else if (i + 1 < expression.Length && expression[i + 1] == '(' && (c == '@' || (!inQuotes && c is '$' or '%')))
            {
                int end = ScanForClosingParenthesis(expression, i + 1);
                if (end < 0 || end >= markerIndex)
                {
                    return false;
                }

                i = end;
            }
        }

        return !inQuotes;
    }

    private static int ScanForClosingParenthesis(string expression, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < expression.Length; i++)
        {
            if (expression[i] == '(')
            {
                depth++;
            }
            else if (expression[i] == ')' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// The state of precompute-phase expansion for one expression.
    /// </summary>
    private sealed class PrecomputePhaseState(Expander<P, I> expander, PrecomputePhaseContext context, bool isCondition, IElementLocation location)
    {
        /// <summary>
        /// True if the expression is a condition, which is evaluated during compute, so nothing in it is evaluated during precompute.
        /// </summary>
        internal bool IsCondition => isCondition;

        internal bool IsTemporary(string name) => context.Capture.IsTemporary(name);

        /// <summary>
        /// In a condition, replaces each metadata reference outside quotes by a temporary holding its value from the precompute batch,
        /// so the value stays one operand.
        /// </summary>
        internal string ReplaceUnquotedMetadata(string expression, IMetadataTable metadata)
        {
            int markerIndex = expression.IndexOf("%(", StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                return expression;
            }

            using SpanBasedStringBuilder output = Strings.GetSpanBasedStringBuilder();
            int position = 0;
            while (markerIndex >= 0)
            {
                int end = expression.IndexOf(')', markerIndex);
                if (end < 0)
                {
                    break;
                }

                if (IsOutsideQuotes(expression, markerIndex))
                {
                    string body = expression.Substring(markerIndex + 2, end - markerIndex - 2);
                    int dot = body.IndexOf('.');
                    string? itemType = dot < 0 ? null : body.Substring(0, dot).Trim();
                    string name = (dot < 0 ? body : body.Substring(dot + 1)).Trim();

                    output.Append(expression, position, markerIndex - position);
                    output.Append("$(");
                    output.Append(AddPropertyTemporary(name, metadata.GetEscapedValue(itemType, name)));
                    output.Append(")");
                    position = end + 1;
                }

                markerIndex = expression.IndexOf("%(", end, StringComparison.Ordinal);
            }

            if (position == 0)
            {
                return expression;
            }

            output.Append(expression, position, expression.Length - position);
            return output.ToString();
        }

        /// <summary>
        /// Metadata left for batching in the compute phase reads compute-phase items.
        /// </summary>
        internal void KeepMetadata(string expression)
        {
            if (!ExpressionShredder.ContainsMetadataMarker(expression))
            {
                return;
            }

            ItemsAndMetadataPair pair = ExpressionShredder.GetReferencedItemNamesAndMetadata([expression]);
            if (pair.Metadata is not null)
            {
                foreach (MetadataReference reference in pair.Metadata.Values)
                {
                    if (reference.ItemName is not null && context.State.IsComputePhaseItemType(reference.ItemName))
                    {
                        context.Capture.AddRead(reference.ItemName, isItemType: true);
                    }
                }
            }
        }

        internal bool IsComputePhaseProperty(string name) => context.State.IsComputePhaseProperty(name);

        internal void RecordRead(string name) => context.Capture.AddRead(name, isItemType: false);

        /// <summary>
        /// Adds a temporary holding a precompute value. Item references in the value are replaced by snapshots, so compute-phase expansion
        /// expands them as the item pass of a normal build would at this point.
        /// </summary>
        internal string AddPropertyTemporary(string name, string escapedValue)
            => context.Capture.AddPropertyTemporary(name, ComputeCapture.ReplaceItemTypes(escapedValue, ReplaceItemType));

        /// <summary>
        /// Item pass: outside a condition, an item expression of precompute items with no <c>$(</c> is evaluated into a temporary.
        /// After the property pass, a <c>$(</c> is a compute-phase reference or a temporary. Any other item expression is left for
        /// compute-phase expansion, with a precompute item type replaced by a snapshot.
        /// </summary>
        internal void WriteItemExpression(SpanBasedStringBuilder output, string text, ExpressionShredder.ItemExpressionCapture capture)
        {
            if (!isCondition && !context.State.IsComputePhaseItemType(capture.ItemType) && text.IndexOf("$(", capture.Index, capture.Length, StringComparison.Ordinal) < 0)
            {
                output.Append("@(");
                output.Append(EvaluateItemExpression(capture));
                output.Append(")");
                return;
            }

            int nameStart = capture.Index + 2;
            while (char.IsWhiteSpace(text[nameStart]))
            {
                nameStart++;
            }

            int nameEnd = nameStart + capture.ItemType.Length;
            int end = capture.Index + capture.Length;

            output.Append("@(");
            output.Append(ReplaceItemType(capture.ItemType));
            output.Append(text, nameEnd, end - nameEnd);
        }

        /// <summary>
        /// A compute-phase reference where an item type is expected, as in <c>@($(CFoo))</c>, is an error, because every name
        /// read or written must be known during precompute.
        /// </summary>
        internal void VerifyNotItemType(string expression, int markerIndex, int length)
        {
            int i = markerIndex - 1;
            while (i >= 0 && char.IsWhiteSpace(expression[i]))
            {
                i--;
            }

            if (i >= 1 && expression[i] == '(' && expression[i - 1] == '@')
            {
                ProjectErrorUtilities.ThrowInvalidProject(location, "ComputePhaseDynamicName", expression.Substring(i - 1, markerIndex + length - i + 1));
            }
        }

        /// <summary>
        /// A compute-phase item type is read in the compute phase. A precompute one is replaced by a snapshot of its items.
        /// </summary>
        private string ReplaceItemType(string itemType)
        {
            if (context.State.IsComputePhaseItemType(itemType))
            {
                context.Capture.AddRead(itemType, isItemType: true);
                return itemType;
            }

            string temporary = context.Capture.ReserveItemTemporaryName(itemType);
            context.Capture.SetItemTemporary(temporary, ComputeCapture.CopyItems((ICollection<ProjectItemInstance>)expander._items.GetItems(itemType), context.Project, temporary, location.File));
            return temporary;
        }

        private string EvaluateItemExpression(ExpressionShredder.ItemExpressionCapture capture)
        {
            string temporary = context.Capture.ReserveItemTemporaryName(capture.ItemType);
            IItemFactory<I, ProjectItemInstance> factory = (IItemFactory<I, ProjectItemInstance>)(object)new ProjectItemInstanceFactory(context.Project, temporary);

            IList<ProjectItemInstance> items = ItemExpander.ExpandExpressionCaptureIntoItems(capture, expander, expander._items, factory, ExpanderOptions.ExpandAll, includeNullEntries: false, out _, location)
                ?? Array.Empty<ProjectItemInstance>();

            ProjectItemInstance[] result = new ProjectItemInstance[items.Count];
            items.CopyTo(result, 0);
            context.Capture.SetItemTemporary(temporary, result);

            return temporary;
        }
    }

    /// <summary>
    /// Escapes metadata values substituted in the precompute phase: <c>%</c>, and in a condition <c>'</c>, because a normal build never
    /// reads them as syntax in a metadata value. <c>$</c> and <c>@</c> are left as is, because a normal build expands
    /// properties and items after metadata, as precompute-phase expansion does.
    /// </summary>
    private sealed class PrecomputePhaseMetadataTable(IMetadataTable metadata, bool isCondition) : IMetadataTable
    {
        public string GetEscapedValue(string name) => Escape(metadata.GetEscapedValue(name));

        public string GetEscapedValue(string? itemType, string name) => Escape(metadata.GetEscapedValue(itemType, name));

        public string? GetEscapedValueIfPresent(string? itemType, string name)
            => metadata.GetEscapedValueIfPresent(itemType, name) is { } value ? Escape(value) : null;

        private string Escape(string value)
        {
            int i = 0;
            while (i < value.Length && !NeedsEscape(value, i))
            {
                i++;
            }

            if (i == value.Length)
            {
                return value;
            }

            using SpanBasedStringBuilder output = Strings.GetSpanBasedStringBuilder();
            int run = 0;
            for (; i < value.Length; i++)
            {
                if (NeedsEscape(value, i))
                {
                    output.Append(value, run, i - run);
                    output.Append(value[i] == '%' ? "%25" : "%27");
                    run = i + 1;
                }
            }

            output.Append(value, run, value.Length - run);
            return output.ToString();
        }

        private bool NeedsEscape(string value, int index) => value[index] switch
        {
            '%' => !(index + 2 < value.Length && Uri.IsHexDigit(value[index + 1]) && Uri.IsHexDigit(value[index + 2])),
            '\'' => isCondition,
            _ => false,
        };
    }
}
