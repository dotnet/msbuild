// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using System;

namespace Microsoft.Build.BackEnd;

internal static class TranslatableFactory
{
    internal static T FactoryForDeserialization<T>(ITranslator translator)
        where T : ITranslatable, new()
    {
        T instance = new();
        instance.Translate(translator);
        return instance;
    }

    internal static T FactoryForDeserialization<T>(ITranslator translator, Func<T> instanceFactory)
        where T : ITranslatable
    {
        ArgumentNullException.ThrowIfNull(instanceFactory);

        T instance = instanceFactory();
        instance.Translate(translator);
        return instance;
    }
}
