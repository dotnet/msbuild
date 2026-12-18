// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Text;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;
using TaskItemFactory = Microsoft.Build.Execution.ProjectItemInstance.TaskItem.TaskItemFactory;

#nullable disable

namespace Microsoft.Build.Evaluation;

/// <summary>
/// An expanded expression that can still be materialized into either a scalar string or a task-item list.
/// </summary>
/// <remarks>
/// Properties and metadata have been expanded and item vectors retain their item identity, but the result has not
/// yet been committed to either scalar-string or task-item-list semantics. Precompute uses this form because it
/// captures task parameters before loading the task assembly and discovering each parameter's type.
///
/// The result can later be materialized by the corresponding <c>Expander</c> overloads, which mirror
/// the existing expression-based string and task-item expansion methods.
/// </remarks>
internal sealed class IntermediateExpansion
{
    /// <summary>
    /// A literal, an expanded item vector, or a semicolon that separates itemization tokens.
    /// </summary>
    internal abstract record Segment
    {
        internal sealed record Literal(string EscapedValue) : Segment;
        internal sealed record Items(string Expression, IList<TaskItem> Value) : Segment;

        internal sealed record Semicolon : Segment
        {
            internal static Semicolon Instance { get; } = new();

            private Semicolon()
            {
            }
        }
    }

    private readonly List<Segment> _segments = new();

    internal IntermediateExpansion(IElementLocation location)
    {
        Location = location;
    }

    internal IElementLocation Location { get; }
    internal IReadOnlyList<Segment> Segments => _segments;

    internal void AddLiteral(string literalEscaped)
    {
        if (literalEscaped.Length > 0)
        {
            _segments.Add(new Segment.Literal(literalEscaped));
        }
    }

    internal void AddItemVector(string expression, IList<TaskItem> items) =>
        _segments.Add(new Segment.Items(expression, items));

    internal void AddSemicolon() =>
        _segments.Add(Segment.Semicolon.Instance);
}

internal partial class Expander<P, I>
    where P : class, IProperty
    where I : class, IItem
{
    /// <summary>
    /// Expands an expression into an intermediate form without choosing scalar or task-item-list semantics.
    /// </summary>
    /// <remarks>
    /// This performs the common first phase of
    /// <see cref="ExpandIntoStringLeaveEscaped(string, ExpanderOptions, IElementLocation)"/> and
    /// <see cref="ExpandIntoTaskItemsLeaveEscaped(string, ExpanderOptions, IElementLocation)"/>.
    /// </remarks>
    internal IntermediateExpansion ExpandIntoIntermediateExpansion(string expression, IElementLocation elementLocation)
    {
        Assumed.NotNull(elementLocation);

        expression = MetadataExpander.ExpandMetadataLeaveEscaped(expression, _metadata, ExpanderOptions.ExpandAll, elementLocation);
        expression = PropertyExpander.ExpandPropertiesLeaveEscaped(expression, _properties, ExpanderOptions.ExpandAll, elementLocation, _propertiesUseTracker, _fileSystem);

        var expansion = new IntermediateExpansion(elementLocation);
        foreach (var token in ExpressionShredder.SplitSemiColonSeparatedList(expression, lossless: true))
        {
            if (token == ";")
            {
                expansion.AddSemicolon();
                continue;
            }

            foreach (var part in ExpressionShredder.SplitItemExpressionCaptures(token))
            {
                if (!part.IsItemVector)
                {
                    expansion.AddLiteral(token.Substring(part.Index, part.Length));
                    continue;
                }

                IList<TaskItem> items = ItemExpander.ExpandExpressionCaptureIntoItems(
                    part.ItemVector,
                    this,
                    _items,
                    (IItemFactory<I, TaskItem>)TaskItemFactory.Instance,
                    ExpanderOptions.ExpandAll,
                    includeNullEntries: true,
                    out _,
                    elementLocation);

                expansion.AddItemVector(token.Substring(part.Index, part.Length), items);
            }
        }

        return expansion;
    }

    /// <summary>
    /// Materializes an intermediate expansion as an escaped scalar string.
    /// </summary>
    /// <remarks>
    /// This is the intermediate-form analogue of
    /// <see cref="ExpandIntoStringLeaveEscaped(string, ExpanderOptions, IElementLocation)"/>.
    /// </remarks>
    internal string ExpandIntoStringLeaveEscaped(IntermediateExpansion expansion)
    {
        var builder = new StringBuilder();
        foreach (IntermediateExpansion.Segment segment in expansion.Segments)
        {
            switch (segment)
            {
                case IntermediateExpansion.Segment.Literal literal:
                    builder.Append(literal.EscapedValue);
                    break;
                case IntermediateExpansion.Segment.Items items:
                    bool first = true;
                    foreach (TaskItem item in items.Value)
                    {
                        if (!first)
                        {
                            builder.Append(';');
                        }

                        first = false;
                        builder.Append(item == null ? null : ((IItem)item).EvaluatedIncludeEscaped);
                    }

                    break;
                case IntermediateExpansion.Segment.Semicolon:
                    builder.Append(';');
                    break;
                default:
                    InternalError.Throw($"Unexpected intermediate expansion segment {segment.GetType()}");
                    break;
            }
        }

        return MaybeAdjustFilePath(builder.ToString());
    }

    /// <summary>
    /// Materializes an intermediate expansion as escaped task items.
    /// </summary>
    /// <remarks>
    /// This is the intermediate-form analogue of
    /// <see cref="ExpandIntoTaskItemsLeaveEscaped(string, ExpanderOptions, IElementLocation)"/> and applies the same
    /// semicolon tokenization and item-vector itemization rules.
    /// </remarks>
    internal IList<TaskItem> ExpandIntoTaskItemsLeaveEscaped(IntermediateExpansion expansion)
    {
        var result = new List<TaskItem>();
        var literal = new StringBuilder();
        var expression = new StringBuilder();
        var vectorItems = new List<TaskItem>();
        int itemVectorCount = 0;

        void CompleteToken()
        {
            string literalValue = literal.ToString().Trim();
            if (itemVectorCount > 0)
            {
                ProjectErrorUtilities.VerifyThrowInvalidProject(itemVectorCount == 1 && literalValue.Length == 0, expansion.Location, "EmbeddedItemVectorCannotBeItemized", expression.ToString().Trim());
                result.AddRange(vectorItems);
            }
            else if (literalValue.Length > 0)
            {
                result.Add(new TaskItem(literalValue, expansion.Location.File));
            }

            literal.Clear();
            expression.Clear();
            vectorItems.Clear();
            itemVectorCount = 0;
        }

        foreach (IntermediateExpansion.Segment segment in expansion.Segments)
        {
            switch (segment)
            {
                case IntermediateExpansion.Segment.Literal literalSegment:
                    string literalEscaped = MaybeAdjustFilePath(literalSegment.EscapedValue);
                    literal.Append(literalEscaped);
                    expression.Append(literalEscaped);
                    break;
                case IntermediateExpansion.Segment.Items itemSegment:
                    itemVectorCount++;
                    expression.Append(itemSegment.Expression);
                    foreach (TaskItem item in itemSegment.Value)
                    {
                        if (item == null)
                        {
                            continue;
                        }

                        vectorItems.Add(item);
                    }
                    break;
                case IntermediateExpansion.Segment.Semicolon:
                    CompleteToken();
                    break;
                default:
                    InternalError.Throw($"Unexpected intermediate expansion segment {segment.GetType()}");
                    break;
            }
        }

        CompleteToken();
        return result;
    }
}
