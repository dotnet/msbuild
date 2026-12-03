// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using Microsoft.Build.Framework.Telemetry;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Framework.UnitTests;

public class TelemetryDataUtils_Tests
{
    [Theory]
    [InlineData("Microsoft.Build.Logging.ConsoleLogger")]
    [InlineData("Microsoft.Build.BackEnd.Logging.CentralForwardingLogger")]
    [InlineData("Microsoft.VisualStudio.Build.SomeLogger")]
    [InlineData("Microsoft.Build.Logging.OuterLogger+InnerLogger")]
    public void GetHashedUnlessMicrosoftType_ReportsTheNameOfAMicrosoftTypeAsIs(string typeName)
    {
        TelemetryDataUtils.GetHashedUnlessMicrosoftType(typeName).ShouldBe(typeName);
    }

    [Theory]
    [InlineData("Contoso.Billing.CustomerLogger")]
    [InlineData("CustomerLogger")]
    [InlineData("MicrosoftFoo.Logger")]
    [InlineData("Contoso.Microsoft.Logger")]
    [InlineData("microsoft.build.logging.ConsoleLogger")]
    [InlineData("MICROSOFT.Build.Logging.ConsoleLogger")]
    [InlineData("Microsoft")]
    [InlineData("")]
    public void GetHashedUnlessMicrosoftType_HashesTheNameOfAnyOtherType(string typeName)
    {
        string reported = TelemetryDataUtils.GetHashedUnlessMicrosoftType(typeName);

        reported.ShouldBe(TelemetryDataUtils.GetHashed(typeName));
        reported.ShouldNotBe(typeName);
    }

    [Fact]
    public void GetHashedUnlessMicrosoftType_HashesAMissingTypeNameLikeAnEmptyOne()
    {
        TelemetryDataUtils.GetHashedUnlessMicrosoftType(null).ShouldBe(TelemetryDataUtils.GetHashed(string.Empty));
    }

    [Fact]
    public void GetDirectoryCacheInfo_ReportsStatusPrimaryReasonAndNonzeroCounters()
    {
        static long[] Counters(params (DirectoryCacheCounter Counter, long Value)[] values)
        {
            var counters = new long[DirectoryCacheStatistics.CounterCount];
            foreach ((DirectoryCacheCounter counter, long value) in values)
            {
                counters[(int)counter] = value;
            }

            return counters;
        }

        TelemetryDataUtils.GetDirectoryCacheInfo(null, enabled: false).Status.ShouldBe("DisabledByChangeWave");
        TelemetryDataUtils.GetDirectoryCacheInfo(null, enabled: true).Status.ShouldBe("NotUsed");

        var active = TelemetryDataUtils.GetDirectoryCacheInfo(Counters(
            (DirectoryCacheCounter.EvaluationsUsingCache, 3),
            (DirectoryCacheCounter.StampReads, 10),
            (DirectoryCacheCounter.ListingHits, 4)), enabled: true);
        active.Status.ShouldBe("Active");
        active.PrimaryUnavailableReason.ShouldBeNull();
        active.Counters.ShouldBe(new Dictionary<string, long>
        {
            ["EvaluationsUsingCache"] = 3,
            ["ListingHits"] = 4,
            ["StampReads"] = 10,
        }, ignoreOrder: true);

        var partial = TelemetryDataUtils.GetDirectoryCacheInfo(Counters(
            (DirectoryCacheCounter.EvaluationsUsingCache, 1),
            (DirectoryCacheCounter.StampVerifiedReuse, 5),
            (DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemPlan9, 2),
            (DirectoryCacheCounter.StampUnavailableLinkedPath, 7)), enabled: true);
        partial.Status.ShouldBe("PartiallyAvailable");
        partial.PrimaryUnavailableReason.ShouldBe("StampUnavailableLinkedPath");

        var unavailable = TelemetryDataUtils.GetDirectoryCacheInfo(Counters(
            (DirectoryCacheCounter.EvaluationsUsingCache, 1),
            (DirectoryCacheCounter.StampUnavailableUnsupportedFileSystemOverlay, 4)), enabled: true);
        unavailable.Status.ShouldBe("Unavailable");
        unavailable.PrimaryUnavailableReason.ShouldBe("StampUnavailableUnsupportedFileSystemOverlay");

        TelemetryDataUtils.GetDirectoryCacheInfo(Counters(
            (DirectoryCacheCounter.EvaluationsUsingCache, 2),
            (DirectoryCacheCounter.MissingPathNotRecordedUnsupportedPath, 3)), enabled: true)
            .Status.ShouldBe("NotUsed", "No directory stamp was read, so nothing could be cached.");

        var notUsed = TelemetryDataUtils.GetDirectoryCacheInfo(Counters((DirectoryCacheCounter.StampUnavailableNoDriveLetter, 3)), enabled: true);
        notUsed.Status.ShouldBe("NotUsed", "Stamps read outside an evaluation that used the cache don't count as use.");
        notUsed.PrimaryUnavailableReason.ShouldBeNull();
    }

    [Fact]
    public void GetHashedUnlessMicrosoftType_HashesTheNameOfAConstructedGenericTypeBecauseItListsTheTypeArguments()
    {
        string typeName = typeof(GenericLogger<CustomerSpecificType>).FullName!;
        typeName.ShouldStartWith("Microsoft.");
        typeName.ShouldContain(nameof(CustomerSpecificType));

        string reported = TelemetryDataUtils.GetHashedUnlessMicrosoftType(typeName);

        reported.ShouldBe(TelemetryDataUtils.GetHashed(typeName));
        reported.ShouldNotContain(nameof(CustomerSpecificType));
    }

    private sealed class GenericLogger<T>
    {
    }

    private sealed class CustomerSpecificType
    {
    }
}
