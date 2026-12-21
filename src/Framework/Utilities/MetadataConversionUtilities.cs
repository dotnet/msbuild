// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Microsoft.Build.Framework;

namespace Microsoft.Build.Shared;

/// <summary>
///  Provides static helpers for converting <see cref="ITaskItem"/> metadata values.
/// </summary>
internal static class MetadataConversionUtilities
{
    /// <summary>
    ///  Converts the specified metadata on <paramref name="item"/> to a <see langword="bool"/>.
    ///  If the metadata is missing or empty, sets <paramref name="metadataFound"/> to
    ///  <see langword="false"/> and returns <see langword="false"/>.
    /// </summary>
    /// <param name="item">The item that contains the metadata.</param>
    /// <param name="itemMetadataName">The name of the metadata.</param>
    /// <param name="metadataFound">
    ///  When this method returns, contains <see langword="true"/> if the metadata was present and
    ///  non-empty; otherwise, <see langword="false"/>.
    /// </param>
    /// <returns>
    ///  The converted <see langword="bool"/> value, or <see langword="false"/> if the metadata was
    ///  missing or empty.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  The metadata value is present and non-empty, but is not a valid MSBuild boolean
    ///  representation.
    /// </exception>
    internal static bool TryConvertItemMetadataToBool(ITaskItem item, string itemMetadataName, out bool metadataFound)
    {
        string metadataValue = item.GetMetadata(itemMetadataName);
        if (string.IsNullOrEmpty(metadataValue))
        {
            metadataFound = false;
            return false;
        }

        metadataFound = true;

        try
        {
            return ConversionUtilities.ConvertToBoolean(metadataValue);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException(SR.FormatInvalidAttributeMetadata(item.ItemSpec, itemMetadataName, metadataValue, "bool"), ex);
        }
    }

    /// <summary>
    ///  Converts the specified metadata on <paramref name="item"/> to a <see langword="bool"/>.
    ///  If the metadata is missing or empty, returns <see langword="false"/>.
    /// </summary>
    /// <param name="item">The item that contains the metadata.</param>
    /// <param name="itemMetadataName">The name of the metadata.</param>
    /// <returns>
    ///  The converted <see langword="bool"/> value, or <see langword="false"/> if the metadata was
    ///  missing or empty.
    /// </returns>
    /// <exception cref="ArgumentException">
    ///  The metadata value is present and non-empty, but is not a valid MSBuild boolean
    ///  representation.
    /// </exception>
    internal static bool TryConvertItemMetadataToBool(ITaskItem item, string itemMetadataName)
        => TryConvertItemMetadataToBool(item, itemMetadataName, out _);
}
