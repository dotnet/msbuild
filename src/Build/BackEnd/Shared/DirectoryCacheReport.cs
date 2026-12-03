// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Build.BackEnd;

/// <summary>
/// Sent by a node to the build manager, as the node shuts down at the end of a build, with the outcomes its shared directory
/// cache counted during the build. The build manager reports them in build telemetry, whether or not node telemetry is collected.
/// </summary>
internal sealed class DirectoryCacheReport : INodePacket
{
    private long[] _counters;

    internal DirectoryCacheReport(long[] counters) => _counters = counters;

    private DirectoryCacheReport(ITranslator translator)
    {
        _counters = [];
        Translate(translator);
    }

    /// <inheritdoc/>
    public NodePacketType Type => NodePacketType.DirectoryCacheReport;

    /// <summary>
    /// The outcomes, indexed by <see cref="Microsoft.Build.Shared.DirectoryCacheCounter"/>.
    /// </summary>
    internal long[] Counters => _counters;

    /// <inheritdoc/>
    public void Translate(ITranslator translator)
    {
        int count = _counters.Length;
        translator.Translate(ref count);
        if (translator.Mode == TranslationDirection.ReadFromStream)
        {
            _counters = new long[count];
        }

        for (int i = 0; i < count; i++)
        {
            translator.Translate(ref _counters[i]);
        }
    }

    internal static INodePacket FactoryForDeserialization(ITranslator translator) => new DirectoryCacheReport(translator);
}
