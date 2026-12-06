// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Text;

namespace Microsoft.Build.Utilities.ArgumentEcho;

internal static class Program
{
    private static void Main(string[] args)
    {
        foreach (string argument in args)
        {
            string value = argument.StartsWith("@", StringComparison.Ordinal) ? File.ReadAllText(argument.Substring(1)) : argument;
            Console.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
        }
    }
}
