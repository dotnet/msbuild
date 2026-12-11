// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.Build.Evaluation;

/// <summary>
///  Controls which kinds of references a condition may contain.
/// </summary>
/// <remarks>
///  <para>
///   The allowed references depend on where the condition appears. For example, a condition on a property group
///   outside of a target can only use properties, while a condition on an item group can also use item lists.
///  </para>
///  <para>
///   When a condition uses a reference that isn't allowed, <see cref="Scanner"/> reports an error.
///  </para>
/// </remarks>
[Flags]
internal enum ParserOptions
{
    /// <summary>
    ///  No references are allowed.
    /// </summary>
    None = 0x0,

    /// <summary>
    ///  Property references, such as <c>$(Configuration)</c>, are allowed.
    /// </summary>
    AllowProperties = 0x1,

    /// <summary>
    ///  Item list references, such as <c>@(Compile)</c>, are allowed.
    /// </summary>
    AllowItemLists = 0x2,

    /// <summary>
    ///  Property and item list references are allowed.
    /// </summary>
    AllowPropertiesAndItemLists = AllowProperties | AllowItemLists,

    /// <summary>
    ///  References to built-in item metadata, such as <c>%(Identity)</c> or <c>%(FullPath)</c>, are allowed.
    /// </summary>
    AllowBuiltInMetadata = 0x4,

    /// <summary>
    ///  References to custom item metadata, such as <c>%(Culture)</c>, are allowed.
    /// </summary>
    AllowCustomMetadata = 0x8,

    /// <summary>
    ///  References to both built-in and custom item metadata are allowed.
    /// </summary>
    AllowItemMetadata = AllowBuiltInMetadata | AllowCustomMetadata,

    /// <summary>
    ///  Property references and references to both built-in and custom item metadata are allowed.
    /// </summary>
    AllowPropertiesAndItemMetadata = AllowProperties | AllowItemMetadata,

    /// <summary>
    ///  Property references and references to custom item metadata are allowed.
    /// </summary>
    AllowPropertiesAndCustomMetadata = AllowProperties | AllowCustomMetadata,

    /// <summary>
    ///  All references are allowed: properties, item lists, and built-in and custom item metadata.
    /// </summary>
    AllowAll = AllowProperties | AllowItemLists | AllowItemMetadata
}
