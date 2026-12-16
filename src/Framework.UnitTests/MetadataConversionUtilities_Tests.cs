// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests;

public class MetadataConversionUtilities_Tests
{
    [Fact]
    public void TryConvertItemMetadataToBool_MissingMetadata_ReturnsFalseAndNotFound()
    {
        ITaskItem item = new TaskItemData("item.dll", new Dictionary<string, string>());

        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private", out bool metadataFound).ShouldBeFalse();
        metadataFound.ShouldBeFalse();
        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private").ShouldBeFalse();
    }

    [Fact]
    public void TryConvertItemMetadataToBool_EmptyMetadata_ReturnsFalseAndNotFound()
    {
        ITaskItem item = new TaskItemData("item.dll", new Dictionary<string, string> { ["Private"] = string.Empty });

        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private", out bool metadataFound).ShouldBeFalse();
        metadataFound.ShouldBeFalse();
        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private").ShouldBeFalse();
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("on")]
    [InlineData("yes")]
    [InlineData("!false")]
    [InlineData("!off")]
    [InlineData("!no")]
    public void TryConvertItemMetadataToBool_ValidTrueValues_ReturnsTrueAndFound(string metadataValue)
    {
        ITaskItem item = new TaskItemData("item.dll", new Dictionary<string, string> { ["Private"] = metadataValue });

        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private", out bool metadataFound).ShouldBeTrue();
        metadataFound.ShouldBeTrue();
        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private").ShouldBeTrue();
    }

    [Theory]
    [InlineData("false")]
    [InlineData("FALSE")]
    [InlineData("off")]
    [InlineData("no")]
    [InlineData("!true")]
    [InlineData("!on")]
    [InlineData("!yes")]
    public void TryConvertItemMetadataToBool_ValidFalseValues_ReturnsFalseAndFound(string metadataValue)
    {
        ITaskItem item = new TaskItemData("item.dll", new Dictionary<string, string> { ["Private"] = metadataValue });

        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private", out bool metadataFound).ShouldBeFalse();
        metadataFound.ShouldBeTrue();
        MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private").ShouldBeFalse();
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData(" ")]
    public void TryConvertItemMetadataToBool_InvalidMetadata_ThrowsArgumentExceptionWithInnerException(string metadataValue)
    {
        ITaskItem item = new TaskItemData("item.dll", new Dictionary<string, string> { ["Private"] = metadataValue });

        ArgumentException ex = Should.Throw<ArgumentException>(
            () => MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private", out _));
        ex.InnerException.ShouldBeOfType<ArgumentException>();
        ex.Message.ShouldContain("Private");
        ex.Message.ShouldContain(metadataValue);

        _ = Should.Throw<ArgumentException>(() => MetadataConversionUtilities.TryConvertItemMetadataToBool(item, "Private"));
    }
}
