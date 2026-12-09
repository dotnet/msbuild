// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.BackEnd.Logging;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Eventing;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Shared.FileSystem;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;

#nullable disable

namespace Microsoft.Build.Evaluation
{
    internal partial class LazyItemEvaluator<P, I, M, D>
        where P : class, IProperty, IEquatable<P>, IValued
        where I : class, IItem<M>, IMetadataTable
        where M : class, IMetadatum
        where D : class, IItemDefinition<M>
    {
        private readonly IEvaluatorData<P, I, M, D> _outerEvaluatorData;
        private readonly Expander<P, I> _outerExpander;
        private readonly IEvaluatorData<P, I, M, D> _evaluatorData;
        private readonly Expander<P, I> _expander;
        private readonly IItemFactory<I, I> _itemFactory;
        private readonly LoggingContext _loggingContext;
        private readonly EvaluationProfiler _evaluationProfiler;

        private readonly List<int> _elementOrderToListIndex = new List<int>();

        private Dictionary<string, LazyItemList> _itemLists = Traits.Instance.EscapeHatches.UseCaseSensitiveItemNames ?
            new Dictionary<string, LazyItemList>() :
            new Dictionary<string, LazyItemList>(StringComparer.OrdinalIgnoreCase);

        protected EvaluationContext EvaluationContext { get; }

        protected IFileSystem FileSystem => EvaluationContext.FileSystem;

        protected FileMatcher FileMatcher => EvaluationContext.FileMatcher;

        public LazyItemEvaluator(IEvaluatorData<P, I, M, D> data, IItemFactory<I, I> itemFactory, LoggingContext loggingContext, EvaluationProfiler evaluationProfiler, EvaluationContext evaluationContext)
        {
            _outerEvaluatorData = data;
            _outerExpander = new Expander<P, I>(_outerEvaluatorData, _outerEvaluatorData, evaluationContext, loggingContext);
            _evaluatorData = new EvaluatorData(_outerEvaluatorData, _itemLists);
            _expander = new Expander<P, I>(_evaluatorData, _evaluatorData, evaluationContext, loggingContext);
            _itemFactory = itemFactory;
            _loggingContext = loggingContext;
            _evaluationProfiler = evaluationProfiler;

            EvaluationContext = evaluationContext;
        }

        public bool EvaluateConditionWithCurrentState(ProjectElement element, ExpanderOptions expanderOptions, ParserOptions parserOptions)
        {
            return EvaluateCondition(element.Condition, element, expanderOptions, parserOptions, _expander, this);
        }

        private static bool EvaluateCondition(
            string condition,
            ProjectElement element,
            ExpanderOptions expanderOptions,
            ParserOptions parserOptions,
            Expander<P, I> expander,
            LazyItemEvaluator<P, I, M, D> lazyEvaluator)
        {
            if (condition?.Length == 0)
            {
                return true;
            }
            MSBuildEventSource.Log.EvaluateConditionStart(condition);

            using (lazyEvaluator._evaluationProfiler.TrackCondition(element.ConditionLocation, condition))
            {
                bool result = ConditionEvaluator.EvaluateCondition(
                    condition,
                    parserOptions,
                    expander,
                    expanderOptions,
                    GetCurrentDirectoryForConditionEvaluation(element, lazyEvaluator),
                    element.ConditionLocation,
                    lazyEvaluator.FileSystem,
                    loggingContext: lazyEvaluator._loggingContext);
                MSBuildEventSource.Log.EvaluateConditionStop(condition, result);

                return result;
            }
        }

        /// <summary>
        /// COMPAT: Whidbey used the "current project file/targets" directory for evaluating Import and PropertyGroup conditions
        /// Orcas broke this by using the current root project file for all conditions
        /// For Dev10+, we'll fix this, and use the current project file/targets directory for Import, ImportGroup and PropertyGroup
        /// but the root project file for the rest. Inside of targets will use the root project file as always.
        /// </summary>
        private static string GetCurrentDirectoryForConditionEvaluation(ProjectElement element, LazyItemEvaluator<P, I, M, D> lazyEvaluator)
        {
            if (element is ProjectPropertyGroupElement || element is ProjectImportElement || element is ProjectImportGroupElement)
            {
                return element.ContainingProject.DirectoryPath;
            }
            else
            {
                return lazyEvaluator._outerEvaluatorData.Directory;
            }
        }

        public struct ItemData
        {
            public ItemData(I item, ProjectItemElement originatingItemElement, int elementOrder, bool conditionResult, string normalizedItemValue = null)
            {
                Item = item;
                OriginatingItemElement = originatingItemElement;
                ElementOrder = elementOrder;
                ConditionResult = conditionResult;
                _normalizedItemValue = normalizedItemValue;
            }

            public readonly ItemData Clone(IItemFactory<I, I> itemFactory, ProjectItemElement initialItemElementForFactory)
            {
                // setting the factory's item element to the original item element that produced the item
                // otherwise you get weird things like items that appear to have been produced by update elements
                itemFactory.ItemElement = OriginatingItemElement;
                var clonedItem = itemFactory.CreateItem(Item, OriginatingItemElement.ContainingProject.FullPath);
                itemFactory.ItemElement = initialItemElementForFactory;

                return new ItemData(clonedItem, OriginatingItemElement, ElementOrder, ConditionResult, _normalizedItemValue);
            }

            public I Item { get; }
            public ProjectItemElement OriginatingItemElement { get; }
            public int ElementOrder { get; }
            public bool ConditionResult { get; }

            /// <summary>
            /// Lazily created normalized item value.
            /// </summary>
            private string _normalizedItemValue;
            public string NormalizedItemValue
            {
                get
                {
                    var normalizedItemValue = Volatile.Read(ref _normalizedItemValue);
                    if (normalizedItemValue == null)
                    {
                        normalizedItemValue = FileUtilities.NormalizePathForComparisonNoThrow(Item.EvaluatedInclude, Item.ProjectDirectory);
                        Volatile.Write(ref _normalizedItemValue, normalizedItemValue);
                    }
                    return normalizedItemValue;
                }
            }
        }

        private class MemoizedOperation : IItemOperation
        {
            public LazyItemOperation Operation { get; }

            // Null when uncached; OrderedItemDataCollection when only the empty globsToIgnore set is cached;
            // Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection> with value equality otherwise.
            private object _cache;

            public int ListIndex { get; }

            private bool _isReferenced;

            public bool PrefixHasGlobIncludes { get; }

#if DEBUG
            private int _applyCalls;
#endif

            public MemoizedOperation(LazyItemOperation operation, int listIndex, bool prefixHasGlobIncludes)
            {
                Operation = operation;
                ListIndex = listIndex;
                PrefixHasGlobIncludes = prefixHasGlobIncludes;
            }

            public void Apply(OrderedItemDataCollection.Builder listBuilder, ImmutableHashSet<string> globsToIgnore)
            {
#if DEBUG
                CheckInvariant();
#endif

                Operation.Apply(listBuilder, globsToIgnore);

                // cache results if somebody is referencing this operation
                if (_isReferenced)
                {
                    AddItemsToCache(globsToIgnore, listBuilder.ToImmutable());
                }
#if DEBUG
                _applyCalls++;
                CheckInvariant();
#endif
            }

#if DEBUG
            private void CheckInvariant()
            {
                if (_isReferenced)
                {
                    int cacheCount = _cache switch
                    {
                        null => 0,
                        OrderedItemDataCollection => 1,
                        Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection> dict => dict.Count,
                        _ => 0,
                    };
                    Debug.Assert(_applyCalls == cacheCount, "Apply should only be called once per globsToIgnore. Otherwise caching is not working");
                }
                else
                {
                    // non referenced operations should not be cached
                    // non referenced operations should have as many apply calls as the number of cache keys of the immediate dominator with _isReferenced == true
                    Debug.Assert(_cache is null);
                }
            }

            private static void AssertDefaultKeyComparer(ImmutableHashSet<string> globsToIgnore)
            {
                Debug.Assert(
                    ReferenceEquals(globsToIgnore.KeyComparer, ImmutableHashSet<string>.Empty.KeyComparer),
                    "globsToIgnore must use ImmutableHashSet<string>.Empty's default key comparer.");
            }
#endif

            public bool TryGetFromCache(ImmutableHashSet<string> globsToIgnore, out OrderedItemDataCollection items)
            {
#if DEBUG
                AssertDefaultKeyComparer(globsToIgnore);
#endif
                if (_cache is null)
                {
                    items = null;
                    return false;
                }

                if (_cache is OrderedItemDataCollection emptyGlobsItems)
                {
                    if (globsToIgnore.Count == 0)
                    {
                        items = emptyGlobsItems;
                        return true;
                    }

                    items = null;
                    return false;
                }

                return ((Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection>)_cache).TryGetValue(globsToIgnore, out items);
            }

            /// <summary>
            /// Somebody is referencing this operation
            /// </summary>
            public void MarkAsReferenced()
            {
                _isReferenced = true;
            }

            private void AddItemsToCache(ImmutableHashSet<string> globsToIgnore, OrderedItemDataCollection items)
            {
#if DEBUG
                AssertDefaultKeyComparer(globsToIgnore);
#endif
                if (_cache is null)
                {
                    if (globsToIgnore.Count == 0)
                    {
                        _cache = items;
                        return;
                    }

                    var dict = new Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection>(GlobsToIgnoreComparer.Instance)
                    {
                        [globsToIgnore] = items,
                    };
                    _cache = dict;
                    return;
                }

                if (_cache is OrderedItemDataCollection existingEmptyGlobsItems)
                {
                    if (globsToIgnore.Count == 0)
                    {
                        _cache = items;
                        return;
                    }

                    var dict = new Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection>(GlobsToIgnoreComparer.Instance)
                    {
                        [ImmutableHashSet<string>.Empty] = existingEmptyGlobsItems,
                        [globsToIgnore] = items,
                    };
                    _cache = dict;
                    return;
                }

                ((Dictionary<ImmutableHashSet<string>, OrderedItemDataCollection>)_cache)[globsToIgnore] = items;
            }
        }

        private struct FinalListCursor
        {
            public ImmutableList<ItemData>.Enumerator Enumerator;
            public ItemData SingleItem;
            public int ElementOrder;
            public bool IsSingleItem;
        }

        private class LazyItemList
        {
            private readonly LazyItemList _previous;
            private readonly MemoizedOperation _memoizedOperation;

            public int ListIndex => _memoizedOperation.ListIndex;

            public LazyItemList(LazyItemList previous, LazyItemOperation operation, int listIndex)
            {
                _previous = previous;
                bool prefixHasGlobIncludes = (previous?._memoizedOperation.PrefixHasGlobIncludes ?? false)
                    || (operation is IncludeOperation includeOperation && includeOperation.HasGlobFragments);
                _memoizedOperation = new MemoizedOperation(operation, listIndex, prefixHasGlobIncludes);
            }

            private ImmutableHashSet<string> GetEffectiveGlobsToIgnore(ImmutableHashSet<string> globsToIgnore)
            {
                return _memoizedOperation.PrefixHasGlobIncludes ? globsToIgnore : ImmutableHashSet<string>.Empty;
            }

            public ICollection<I> GetMatchedItems()
            {
                return GetItemDataSnapshot().GetMatchedItems();
            }

            private OrderedItemDataCollection GetItemDataSnapshot()
            {
                // Cache results only on the LazyItemOperations whose results are required by an external caller (via GetItems). This means:
                //   - Callers of GetItems who have announced ahead of time that they would reference an operation (via MarkAsReferenced())
                // This includes: item references (Include="@(foo)") and metadata conditions (Condition="@(foo->Count()) == 0")
                // Without ahead of time notifications more computation is done than needed when the results of a future operation are requested
                // The future operation is part of another item list referencing this one (making this operation part of the tail).
                // The future operation will compute this list but since no ahead of time notifications have been made by callers, it won't cache the
                // intermediary operations that would be requested by those callers.
                //   - Callers of GetItems that cannot announce ahead of time. This includes item referencing conditions on
                // Item Groups and Item Elements. However, those conditions are performed eagerly outside of the LazyItemEvaluator, so they will run before
                // any item referencing operations from inside the LazyItemEvaluator.
                //
                // If the head of this LazyItemList is uncached, then the tail may contain cached and un-cached nodes.
                // In this case we have to compute the head plus the part of the tail up to the first cached operation.
                //
                // The cache is based on a couple of properties:
                // - uses immutable lists for structural sharing between multiple cached nodes (multiple include operations won't have duplicated memory for the common items)
                // - if an operation is cached for a certain set of globsToIgnore, then the entire operation tail can be reused. This is because (i) the structure of LazyItemLists
                // does not mutate: one can add operations on top, but the base never changes, and (ii) the globsToIgnore passed to the tail is the concatenation between
                // the globsToIgnore received as an arg, and the globsToIgnore produced by the head (if the head is a Remove operation)

                if (_memoizedOperation.TryGetFromCache(ImmutableHashSet<string>.Empty, out OrderedItemDataCollection items))
                {
                    return items;
                }

                // tell the cache that this operation's result is needed by an external caller
                // this is required for callers that cannot tell the item list ahead of time that
                // they would be using an operation
                MarkAsReferenced();

                OrderedItemDataCollection.Builder builder = ComputeItems(this, ImmutableHashSet<string>.Empty);
                if (_memoizedOperation.TryGetFromCache(ImmutableHashSet<string>.Empty, out items))
                {
                    return items;
                }

                // Non-wildcard Update batching skips MemoizedOperation.Apply on the head node,
                // leaving _cache unpopulated. Convert the returned builder directly without mutating _cache.
                return builder.ToImmutable();
            }

            /// <summary>
            /// Evaluates this list for terminal consumption by <see cref="GetAllItemsDeferred"/> without marking
            /// an otherwise unreferenced head node as referenced (avoiding final cache/ToImmutable overhead).
            /// </summary>
            public bool InitializeFinalCursor(ref FinalListCursor cursor)
            {
                if (_memoizedOperation.TryGetFromCache(ImmutableHashSet<string>.Empty, out OrderedItemDataCollection cachedItems))
                {
                    return InitializeCursorFromCollection(cachedItems, ref cursor);
                }

                OrderedItemDataCollection.Builder items = ComputeItems(this, ImmutableHashSet<string>.Empty);
                if (_memoizedOperation.TryGetFromCache(ImmutableHashSet<string>.Empty, out cachedItems))
                {
                    return InitializeCursorFromCollection(cachedItems, ref cursor);
                }

                int count = items.Count;
                if (count == 0)
                {
                    return false;
                }

                if (count == 1)
                {
                    ItemData singleItem = items[0];
                    cursor.SingleItem = singleItem;
                    cursor.ElementOrder = singleItem.ElementOrder;
                    cursor.IsSingleItem = true;
                    return true;
                }

                ImmutableList<ItemData>.Enumerator enumerator = items.GetEnumerator();
                bool hasFirst = enumerator.MoveNext();
                Debug.Assert(hasFirst);
                cursor.Enumerator = enumerator;
                cursor.ElementOrder = enumerator.Current.ElementOrder;
                return true;
            }

            private static bool InitializeCursorFromCollection(OrderedItemDataCollection collection, ref FinalListCursor cursor)
            {
                int count = collection.Count;
                if (count == 0)
                {
                    return false;
                }

                if (count == 1)
                {
                    ItemData singleItem = collection[0];
                    cursor.SingleItem = singleItem;
                    cursor.ElementOrder = singleItem.ElementOrder;
                    cursor.IsSingleItem = true;
                    return true;
                }

                ImmutableList<ItemData>.Enumerator enumerator = collection.GetEnumerator();
                bool hasFirst = enumerator.MoveNext();
                Debug.Assert(hasFirst);
                cursor.Enumerator = enumerator;
                cursor.ElementOrder = enumerator.Current.ElementOrder;
                return true;
            }

            /// <summary>
            /// Applies uncached item operations (include, remove, update) in order. Since Remove effectively overwrites Include or Update,
            /// Remove operations are preprocessed (adding to globsToIgnore) to create a longer list of globs we don't need to process
            /// properly because we know they will be removed. Update operations are batched as much as possible, meaning rather
            /// than being applied immediately, they are combined into a dictionary of UpdateOperations that need to be applied. This
            /// is to optimize the case in which as series of UpdateOperations, each of which affects a single ItemSpec, are applied to all
            /// items in the list, leading to a quadratic-time operation.
            /// </summary>
            private static OrderedItemDataCollection.Builder ComputeItems(LazyItemList lazyItemList, ImmutableHashSet<string> globsToIgnore)
            {
                // Stack of operations up to the first one that's cached (exclusive), paired with each node's effective globsToIgnore.
                Stack<(LazyItemList List, ImmutableHashSet<string> GlobsToIgnore)> itemListStack = new Stack<(LazyItemList, ImmutableHashSet<string>)>();

                OrderedItemDataCollection.Builder items = null;
                ImmutableHashSet<string> globsToIgnoreFromFutureOperations = globsToIgnore;

                for (var currentList = lazyItemList; currentList != null; currentList = currentList._previous)
                {
                    ImmutableHashSet<string> effectiveGlobs = currentList.GetEffectiveGlobsToIgnore(globsToIgnoreFromFutureOperations);

                    if (currentList._memoizedOperation.TryGetFromCache(effectiveGlobs, out OrderedItemDataCollection itemsFromCache))
                    {
                        // the base items on top of which to apply the uncached operations are the items of the first operation that is cached
                        items = itemsFromCache.ToBuilder();
                        break;
                    }

                    itemListStack.Push((currentList, effectiveGlobs));

                    // If this is a remove operation and earlier operations include globs, then add any globs that will be removed
                    // to a list of globs to ignore in previous operations.
                    if (currentList._previous?._memoizedOperation.PrefixHasGlobIncludes == true
                        && currentList._memoizedOperation.Operation is RemoveOperation removeOperation)
                    {
                        globsToIgnoreFromFutureOperations = removeOperation.AddRemovedGlobs(globsToIgnoreFromFutureOperations);
                    }
                }

                items ??= OrderedItemDataCollection.CreateBuilder();

                Dictionary<string, UpdateOperation> itemsWithNoWildcards = new Dictionary<string, UpdateOperation>(StringComparer.OrdinalIgnoreCase);
                bool addedToBatch = false;

                // Walk back down the stack of item lists applying operations
                while (itemListStack.Count > 0)
                {
                    (LazyItemList currentList, ImmutableHashSet<string> currentGlobsToIgnore) = itemListStack.Pop();

                    if (currentList._memoizedOperation.Operation is UpdateOperation op)
                    {
                        bool addToBatch = true;
                        int i;
                        // The TextFragments are things like abc.def or x*y.*z.
                        for (i = 0; i < op.Spec.Fragments.Count; i++)
                        {
                            ItemSpecFragment frag = op.Spec.Fragments[i];
                            if (MSBuildConstants.CharactersForExpansion.Any(frag.TextFragment.Contains))
                            {
                                // Fragment contains wild cards, items, or properties. Cannot batch over it using a dictionary.
                                addToBatch = false;
                                break;
                            }

                            string fullPath = FileUtilities.NormalizePathForComparisonNoThrow(frag.TextFragment, frag.ProjectDirectory);
                            if (itemsWithNoWildcards.ContainsKey(fullPath))
                            {
                                // Another update will already happen on this path. Make that happen before evaluating this one.
                                addToBatch = false;
                                break;
                            }
                            else
                            {
                                itemsWithNoWildcards.Add(fullPath, op);
                            }
                        }
                        if (!addToBatch)
                        {
                            // We found a wildcard. Remove any fragments associated with the current operation and process them later.
                            for (int j = 0; j < i; j++)
                            {
                                itemsWithNoWildcards.Remove(currentList._memoizedOperation.Operation.Spec.Fragments[j].TextFragment);
                            }
                        }
                        else
                        {
                            addedToBatch = true;
                            continue;
                        }
                    }

                    if (addedToBatch)
                    {
                        addedToBatch = false;
                        ProcessNonWildCardItemUpdates(itemsWithNoWildcards, items);
                    }

                    currentList._memoizedOperation.Apply(items, currentGlobsToIgnore);
                }

                // We finished looping through the operations. Now process the final batch if necessary.
                ProcessNonWildCardItemUpdates(itemsWithNoWildcards, items);

                return items;
            }

            private static void ProcessNonWildCardItemUpdates(Dictionary<string, UpdateOperation> itemsWithNoWildcards, OrderedItemDataCollection.Builder items)
            {
                if (itemsWithNoWildcards.Count > 0)
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        string fullPath = FileUtilities.NormalizePathForComparisonNoThrow(items[i].Item.EvaluatedInclude, items[i].Item.ProjectDirectory);
                        if (itemsWithNoWildcards.TryGetValue(fullPath, out UpdateOperation op))
                        {
                            items[i] = op.UpdateItem(items[i]);
                        }
                    }
                    itemsWithNoWildcards.Clear();
                }
            }

            public void MarkAsReferenced()
            {
                _memoizedOperation.MarkAsReferenced();
            }
        }

        private class OperationBuilder
        {
            // WORKAROUND: Unnecessary boxed allocation: https://github.com/dotnet/corefx/issues/24563
            private static readonly ImmutableDictionary<string, LazyItemList> s_emptyIgnoreCase = ImmutableDictionary.Create<string, LazyItemList>(StringComparer.OrdinalIgnoreCase);

            public ProjectItemElement ItemElement { get; set; }
            public string ItemType { get; set; }
            public ItemSpec<P, I> ItemSpec { get; set; }

            public ImmutableDictionary<string, LazyItemList>.Builder ReferencedItemLists { get; } = Traits.Instance.EscapeHatches.UseCaseSensitiveItemNames ?
                ImmutableDictionary.CreateBuilder<string, LazyItemList>() :
                s_emptyIgnoreCase.ToBuilder();

            public bool ConditionResult { get; set; }

            public OperationBuilder(ProjectItemElement itemElement, bool conditionResult)
            {
                ItemElement = itemElement;
                ItemType = itemElement.ItemType;
                ConditionResult = conditionResult;
            }
        }

        private class OperationBuilderWithMetadata : OperationBuilder
        {
            public readonly ImmutableArray<ProjectMetadataElement>.Builder Metadata = ImmutableArray.CreateBuilder<ProjectMetadataElement>();

            public OperationBuilderWithMetadata(ProjectItemElement itemElement, bool conditionResult) : base(itemElement, conditionResult)
            {
            }
        }

        private void AddReferencedItemList(string itemType, IDictionary<string, LazyItemList> referencedItemLists)
        {
            if (_itemLists.TryGetValue(itemType, out LazyItemList itemList))
            {
                itemList.MarkAsReferenced();
                referencedItemLists[itemType] = itemList;
            }
        }

        /// <summary>
        /// Evaluates all item lists and yields items in ascending <see cref="ItemData.ElementOrder"/> without
        /// marking unreferenced terminal nodes as referenced. Callers are expected to consume this once at the
        /// end of item evaluation (no further <c>GetItems</c> calls occur after this begins).
        /// </summary>
        public IEnumerable<ItemData> GetAllItemsDeferred()
        {
            int listCount = _itemLists.Count;
            if (listCount == 0)
            {
                yield break;
            }

            if (listCount == 1)
            {
                LazyItemList singleList = null;
                foreach (LazyItemList list in _itemLists.Values)
                {
                    singleList = list;
                }

                FinalListCursor cursor = default;
                cursor.ElementOrder = -1;
                try
                {
                    if (!singleList.InitializeFinalCursor(ref cursor))
                    {
                        yield break;
                    }

                    if (cursor.IsSingleItem)
                    {
                        yield return cursor.SingleItem;
                        yield break;
                    }

                    do
                    {
                        yield return cursor.Enumerator.Current;
                    }
                    while (cursor.Enumerator.MoveNext());
                }
                finally
                {
                    if (cursor.ElementOrder != -1 && !cursor.IsSingleItem)
                    {
                        cursor.Enumerator.Dispose();
                    }
                }

                yield break;
            }

            FinalListCursor[] cursors = new FinalListCursor[listCount];
            for (int i = 0; i < listCount; i++)
            {
                cursors[i].ElementOrder = -1;
            }

            int activeCount = 0;
            try
            {
                // Eagerly evaluate all lists in _itemLists.Values order before the first yield,
                // preserving glob expansion, logging, and exception timing.
                foreach (LazyItemList itemList in _itemLists.Values)
                {
                    if (itemList.InitializeFinalCursor(ref cursors[itemList.ListIndex]))
                    {
                        activeCount++;
                    }
                }

                if (activeCount == 0)
                {
                    yield break;
                }

                int elementOrderCount = _elementOrderToListIndex.Count;
                for (int eo = 0; eo < elementOrderCount; eo++)
                {
                    int idx = _elementOrderToListIndex[eo];
                    if (cursors[idx].ElementOrder != eo)
                    {
                        continue;
                    }

                    if (cursors[idx].IsSingleItem)
                    {
                        yield return cursors[idx].SingleItem;
                        cursors[idx].ElementOrder = -1;
                        cursors[idx].SingleItem = default;
                        if (--activeCount == 0)
                        {
                            yield break;
                        }
                    }
                    else
                    {
                        do
                        {
                            yield return cursors[idx].Enumerator.Current;
                            if (cursors[idx].Enumerator.MoveNext())
                            {
                                cursors[idx].ElementOrder = cursors[idx].Enumerator.Current.ElementOrder;
                            }
                            else
                            {
                                cursors[idx].Enumerator.Dispose();
                                cursors[idx].ElementOrder = -1;
                                if (--activeCount == 0)
                                {
                                    yield break;
                                }

                                break;
                            }
                        }
                        while (cursors[idx].ElementOrder == eo);
                    }
                }

#if DEBUG
                for (int i = 0; i < listCount; i++)
                {
                    Debug.Assert(cursors[i].ElementOrder == -1, "All evaluated items should have been yielded in ElementOrder.");
                }
#endif
            }
            finally
            {
                for (int i = 0; i < listCount; i++)
                {
                    if (cursors[i].ElementOrder != -1 && !cursors[i].IsSingleItem)
                    {
                        cursors[i].Enumerator.Dispose();
                    }
                }
            }
        }

        public void ProcessItemElement(string rootDirectory, ProjectItemElement itemElement, bool conditionResult)
        {
            _itemLists.TryGetValue(itemElement.ItemType, out LazyItemList previousItemList);
            int listIndex = previousItemList?.ListIndex ?? _itemLists.Count;

            LazyItemOperation operation = null;
            bool isInclude = false;

            if (itemElement.IncludeLocation != null)
            {
                operation = BuildIncludeOperation(rootDirectory, itemElement, conditionResult);
                isInclude = true;
            }
            else if (itemElement.RemoveLocation != null)
            {
                operation = BuildRemoveOperation(rootDirectory, itemElement, conditionResult);
            }
            else if (itemElement.UpdateLocation != null)
            {
                operation = BuildUpdateOperation(rootDirectory, itemElement, conditionResult);
            }
            else
            {
                Assumed.Unreachable();
            }

            LazyItemList newList = new LazyItemList(previousItemList, operation, listIndex);
            _itemLists[itemElement.ItemType] = newList;

            if (isInclude)
            {
                _elementOrderToListIndex.Add(listIndex);
            }
        }

        private UpdateOperation BuildUpdateOperation(string rootDirectory, ProjectItemElement itemElement, bool conditionResult)
        {
            OperationBuilderWithMetadata operationBuilder = new OperationBuilderWithMetadata(itemElement, conditionResult);

            // Proces Update attribute
            ProcessItemSpec(rootDirectory, itemElement.Update, itemElement.UpdateLocation, operationBuilder);

            ProcessMetadataElements(itemElement, operationBuilder);

            return new UpdateOperation(operationBuilder, this);
        }

        private IncludeOperation BuildIncludeOperation(string rootDirectory, ProjectItemElement itemElement, bool conditionResult)
        {
            IncludeOperationBuilder operationBuilder = new IncludeOperationBuilder(itemElement, conditionResult);
            operationBuilder.ElementOrder = _elementOrderToListIndex.Count;
            operationBuilder.RootDirectory = rootDirectory;
            operationBuilder.ConditionResult = conditionResult;

            // Process include
            ProcessItemSpec(rootDirectory, itemElement.Include, itemElement.IncludeLocation, operationBuilder);

            // Code corresponds to Evaluator.EvaluateItemElement

            // Process exclude (STEP 4: Evaluate, split, expand and subtract any Exclude)
            if (itemElement.Exclude.Length > 0)
            {
                // Expand properties here, because a property may have a value which is an item reference (ie "@(Bar)"), and
                //  if so we need to add the right item reference
                string evaluatedExclude = _expander.ExpandIntoStringLeaveEscaped(itemElement.Exclude, ExpanderOptions.ExpandProperties, itemElement.ExcludeLocation);

                if (evaluatedExclude.Length > 0)
                {
                    var excludeSplits = ExpressionShredder.SplitSemiColonSeparatedList(evaluatedExclude);

                    foreach (var excludeSplit in excludeSplits)
                    {
                        operationBuilder.Excludes.Add(excludeSplit);
                        AddItemReferences(excludeSplit, operationBuilder, itemElement.ExcludeLocation);
                    }
                }
            }

            // Process Metadata (STEP 5: Evaluate each metadata XML and apply them to each item we have so far)
            ProcessMetadataElements(itemElement, operationBuilder);

            return new IncludeOperation(operationBuilder, this);
        }

        private RemoveOperation BuildRemoveOperation(string rootDirectory, ProjectItemElement itemElement, bool conditionResult)
        {
            RemoveOperationBuilder operationBuilder = new RemoveOperationBuilder(itemElement, conditionResult);

            ProcessItemSpec(rootDirectory, itemElement.Remove, itemElement.RemoveLocation, operationBuilder);

            // Process MatchOnMetadata
            if (itemElement.MatchOnMetadata.Length > 0)
            {
                string evaluatedmatchOnMetadata = _expander.ExpandIntoStringLeaveEscaped(itemElement.MatchOnMetadata, ExpanderOptions.ExpandProperties, itemElement.MatchOnMetadataLocation);

                if (evaluatedmatchOnMetadata.Length > 0)
                {
                    var matchOnMetadataSplits = ExpressionShredder.SplitSemiColonSeparatedList(evaluatedmatchOnMetadata);

                    foreach (var matchOnMetadataSplit in matchOnMetadataSplits)
                    {
                        AddItemReferences(matchOnMetadataSplit, operationBuilder, itemElement.MatchOnMetadataLocation);
                        string metadataExpanded = _expander.ExpandIntoStringLeaveEscaped(matchOnMetadataSplit, ExpanderOptions.ExpandPropertiesAndItems, itemElement.MatchOnMetadataLocation);
                        var metadataSplits = ExpressionShredder.SplitSemiColonSeparatedList(metadataExpanded);
                        operationBuilder.MatchOnMetadata.AddRange(metadataSplits);
                    }
                }
            }

            operationBuilder.MatchOnMetadataOptions = MatchOnMetadataOptions.CaseSensitive;
            if (Enum.TryParse(itemElement.MatchOnMetadataOptions, out MatchOnMetadataOptions options))
            {
                operationBuilder.MatchOnMetadataOptions = options;
            }

            return new RemoveOperation(operationBuilder, this);
        }

        private void ProcessItemSpec(string rootDirectory, string itemSpec, IElementLocation itemSpecLocation, OperationBuilder builder)
        {
            builder.ItemSpec = new ItemSpec<P, I>(itemSpec, _outerExpander, itemSpecLocation, rootDirectory);

            foreach (ItemSpecFragment fragment in builder.ItemSpec.Fragments)
            {
                if (fragment is ItemSpec<P, I>.ItemExpressionFragment itemExpression)
                {
                    AddReferencedItemLists(builder, itemExpression.Capture);
                }
            }
        }

        private void ProcessMetadataElements(ProjectItemElement itemElement, OperationBuilderWithMetadata operationBuilder)
        {
            if (itemElement.HasMetadata)
            {
                ItemsAndMetadataPair itemsAndMetadataFound = new ItemsAndMetadataPair(null, null);

                // Since we're just attempting to expand properties in order to find referenced items and not expanding metadata,
                // unexpected errors may occur when evaluating property functions on unexpanded metadata. Just ignore them if that happens.
                // See: https://github.com/dotnet/msbuild/issues/3460
                const ExpanderOptions expanderOptions = ExpanderOptions.ExpandProperties | ExpanderOptions.LeavePropertiesUnexpandedOnError;
                foreach (var metadatumElement in itemElement.MetadataEnumerable)
                {
                    operationBuilder.Metadata.Add(metadatumElement);

                    string expression = _expander.ExpandIntoStringLeaveEscaped(
                        metadatumElement.Value,
                        expanderOptions,
                        metadatumElement.Location);

                    ExpressionShredder.GetReferencedItemNamesAndMetadata(expression, 0, expression.Length, ref itemsAndMetadataFound, ShredderOptions.All);

                    expression = _expander.ExpandIntoStringLeaveEscaped(
                        metadatumElement.Condition,
                        expanderOptions,
                        metadatumElement.ConditionLocation);

                    ExpressionShredder.GetReferencedItemNamesAndMetadata(expression, 0, expression.Length, ref itemsAndMetadataFound, ShredderOptions.All);
                }

                if (itemsAndMetadataFound.Items != null)
                {
                    foreach (var itemType in itemsAndMetadataFound.Items)
                    {
                        AddReferencedItemList(itemType, operationBuilder.ReferencedItemLists);
                    }
                }
            }
        }

        private void AddItemReferences(string expression, OperationBuilder operationBuilder, IElementLocation elementLocation)
        {
            if (Expander<P, I>.TryExpandSingleItemVectorExpression(
                    expression,
                    ExpanderOptions.ExpandItems,
                    elementLocation,
                    out ExpressionShredder.ItemExpressionCapture itemVector))
            {
                AddReferencedItemLists(operationBuilder, itemVector);
            }
        }

        private void AddReferencedItemLists(OperationBuilder operationBuilder, ExpressionShredder.ItemExpressionCapture match)
        {
            if (match.ItemType != null)
            {
                AddReferencedItemList(match.ItemType, operationBuilder.ReferencedItemLists);
            }
            if (match.Captures != null)
            {
                foreach (var subMatch in match.Captures)
                {
                    AddReferencedItemLists(operationBuilder, subMatch);
                }
            }
        }

        private sealed class GlobsToIgnoreComparer : IEqualityComparer<ImmutableHashSet<string>>
        {
            public static GlobsToIgnoreComparer Instance { get; } = new GlobsToIgnoreComparer();

            private GlobsToIgnoreComparer()
            {
            }

            public bool Equals(ImmutableHashSet<string> x, ImmutableHashSet<string> y)
            {
                if (ReferenceEquals(x, y))
                {
                    return true;
                }

                if (x is null || y is null || x.Count != y.Count)
                {
                    return false;
                }

                foreach (string item in x)
                {
                    if (!y.Contains(item))
                    {
                        return false;
                    }
                }

                return true;
            }

            public int GetHashCode(ImmutableHashSet<string> obj)
            {
                if (obj is null || obj.Count == 0)
                {
                    return 0;
                }

                int hash = 0;
                foreach (string item in obj)
                {
                    unchecked
                    {
                        hash += item is not null ? StringComparer.Ordinal.GetHashCode(item) : 0;
                    }
                }

                return unchecked((hash * 397) ^ obj.Count);
            }
        }
    }
}
