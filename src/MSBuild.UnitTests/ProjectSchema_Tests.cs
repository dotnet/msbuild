// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Xml;
using System.Xml.Schema;
using Shouldly;
using Xunit;

#nullable enable

namespace Microsoft.Build.UnitTests;

public class ProjectSchema_Tests
{
    [Fact]
    public void TaskPhaseAttributesAreValid()
    {
        XmlSchema core = ReadSchema("Microsoft.Build.Core.xsd");
        XmlSchema common = ReadSchema("Microsoft.Build.CommonTypes.xsd");
        foreach (XmlSchemaExternal include in common.Includes)
        {
            include.Schema = core;
        }

        XmlSchema root = ReadSchema("Microsoft.Build.xsd");
        foreach (XmlSchemaExternal include in root.Includes)
        {
            include.Schema = common;
        }

        XmlReaderSettings settings = new() { ValidationType = ValidationType.Schema };
        settings.Schemas.Add(root);

        const string project = """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <UsingTask TaskName="MyTask" AssemblyName="MyTasks" DefaultPhase="$(DefaultPhase)" />
              <Target Name="Build">
                <Message Text="hello" MSBuildPhase="$(InvocationPhase)" />
                <PropertyGroup><OutputPath MSBuildPhase="Compute">output</OutputPath></PropertyGroup>
                <ItemGroup><Compile Include="x.cs" MSBuildPhase="Compute" /></ItemGroup>
              </Target>
            </Project>
            """;

        Should.NotThrow(() => Validate(project, settings));
        Should.Throw<XmlSchemaValidationException>(() => Validate(project.Replace("DefaultPhase=", "UnknownPhase="), settings));
        Should.Throw<XmlSchemaValidationException>(() => Validate(project.Replace("MSBuildPhase=", "UnknownPhase="), settings));
    }

    private static XmlSchema ReadSchema(string name)
    {
        using Stream stream = typeof(ProjectSchema_Tests).Assembly
            .GetManifestResourceStream($"Microsoft.Build.CommandLine.UnitTests.{name}").ShouldNotBeNull();
        using XmlReader reader = XmlReader.Create(stream);
        return XmlSchema.Read(reader, null).ShouldNotBeNull();
    }

    private static void Validate(string project, XmlReaderSettings settings)
    {
        using StringReader input = new(project);
        using XmlReader reader = XmlReader.Create(input, settings);
        while (reader.Read())
        {
        }
    }
}
