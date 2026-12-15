// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using TaskItem = Microsoft.Build.Execution.ProjectItemInstance.TaskItem;

#nullable disable

namespace Microsoft.Build.Precompute
{
    internal sealed class TaskParameter : ITranslatable
    {
        private sealed class Segment : ITranslatable
        {
            private enum SegmentKind
            {
                Literal,
                Items,
                Semicolon
            }

            private SegmentKind _kind;
            private string _value;
            private List<Item> _items;

            internal Segment(IntermediateExpansion.Segment segment, Func<TaskItem, Item> captureItem)
            {
                switch (segment)
                {
                    case IntermediateExpansion.Segment.Literal literal:
                        _kind = SegmentKind.Literal;
                        _value = literal.EscapedValue;
                        break;
                    case IntermediateExpansion.Segment.Items items:
                        _kind = SegmentKind.Items;
                        _value = items.Expression;
                        _items = items.Value.Select(item => item == null ? null : captureItem(item)).ToList();
                        break;
                    case IntermediateExpansion.Segment.Semicolon:
                        _kind = SegmentKind.Semicolon;
                        break;
                    default:
                        InternalError.Throw($"Unexpected intermediate expansion segment {segment.GetType()}");
                        break;
                }
            }

            private Segment(ITranslator translator)
            {
                Translate(translator);
            }

            internal IEnumerable<Item> Items => _items ?? [];

            internal void AddTo(IntermediateExpansion expansion, Configuration configuration)
            {
                switch (_kind)
                {
                    case SegmentKind.Literal:
                        expansion.AddLiteral(_value);
                        break;
                    case SegmentKind.Items:
                        expansion.AddItemVector(
                            _value,
                            _items.Select(item => item?.Materialize(configuration)).ToList());
                        break;
                    case SegmentKind.Semicolon:
                        expansion.AddSemicolon();
                        break;
                    default:
                        InternalError.Throw($"Unexpected task parameter segment {_kind}");
                        break;
                }
            }

            private void Translate(ITranslator translator)
            {
                translator.TranslateEnum(ref _kind, (int)_kind);
                translator.Translate(ref _value);
                translator.Translate(ref _items, Item.FactoryForDeserialization);
            }

            void ITranslatable.Translate(ITranslator translator) => Translate(translator);
            internal static Segment FactoryForDeserialization(ITranslator translator) => new(translator);
        }

        private List<Segment> _segments;
        private ElementLocation _location;

        internal TaskParameter(
            IntermediateExpansion expansion,
            ElementLocation location,
            Func<TaskItem, Item> captureItem)
        {
            ArgumentNullException.ThrowIfNull(expansion);
            ArgumentNullException.ThrowIfNull(location);
            ArgumentNullException.ThrowIfNull(captureItem);

            _segments = expansion.Segments.Select(segment => new Segment(segment, captureItem)).ToList();
            _location = location;
        }

        private TaskParameter(ITranslator translator)
        {
            Translate(translator);
        }

        internal ElementLocation Location => _location;
        internal IEnumerable<Item> Items => _segments.SelectMany(segment => segment.Items).Where(item => item != null);

        internal IntermediateExpansion Materialize(Configuration configuration)
        {
            var expansion = new IntermediateExpansion(_location);
            foreach (Segment segment in _segments)
            {
                segment.AddTo(expansion, configuration);
            }

            return expansion;
        }

        private void Translate(ITranslator translator)
        {
            translator.Translate(ref _segments, Segment.FactoryForDeserialization);
            translator.Translate(ref _location, ElementLocation.FactoryForDeserialization);
        }

        void ITranslatable.Translate(ITranslator translator) => Translate(translator);
        internal static TaskParameter FactoryForDeserialization(ITranslator translator) => new(translator);
    }
}
