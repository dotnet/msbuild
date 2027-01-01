// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests.BackEnd;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.Construction;

public sealed class ElementLocation_Tests(ITestOutputHelper output)
{
    private static readonly string s_pathToCommonTargets =
#if FEATURE_INSTALLED_MSBUILD
        Path.Combine(FrameworkLocationHelper.PathToDotNetFrameworkV45, "Microsoft.Common.targets");
#else
        Path.Combine(AppContext.BaseDirectory, "Microsoft.Common.targets");
#endif

    private readonly ITestOutputHelper _output = output;

    [Theory]
    [InlineData(0, 0, "FileOnly")]
    [InlineData(0, 1, "Small")]
    [InlineData(1, 0, "Small")]
    [InlineData(65_535, 65_535, "Small")]
    [InlineData(0, 65536, "Regular")]
    [InlineData(65536, 0, "Regular")]
    [InlineData(65536, 65536, "Regular")]
    public void CreateUsesExpectedRepresentation(int line, int column, string representation)
    {
        ElementLocation location = ElementLocation.Create("file", line, column);

        location.File.ShouldBe("file");
        location.Line.ShouldBe(line);
        location.Column.ShouldBe(column);
        location.GetType().Name.ShouldBe(representation);
    }

    [Fact]
    public void RegularAllowsEmptyFile()
    {
        ElementLocation location = ElementLocation.Create(string.Empty, 65536, 0);

        location.File.ShouldBeEmpty();
        location.Line.ShouldBe(65536);
        location.Column.ShouldBe(0);
        location.GetType().Name.ShouldBe("Regular");
    }

    [Fact]
    public void FileOnlyFactoryUsesFileOnlyRepresentation()
    {
        ElementLocation location = ElementLocation.Create("file");

        location.File.ShouldBe("file");
        location.Line.ShouldBe(0);
        location.Column.ShouldBe(0);
        location.GetType().Name.ShouldBe("FileOnly");
    }

    [Theory]
    [InlineData(0, "FileOnly")]
    [InlineData(65_535, "Small")]
    [InlineData(65_536, "Regular")]
    public void LineOnlyFactoryUsesExpectedRepresentation(int line, string representation)
    {
        ElementLocation location = ElementLocation.Create("file", line);

        location.File.ShouldBe("file");
        location.Line.ShouldBe(line);
        location.Column.ShouldBe(0);
        location.GetType().Name.ShouldBe(representation);
    }

    [Fact]
    public void CreateFromXmlExceptionUsesSourceUri()
    {
        const string sourceUri = "file:///C:/project.proj";
        using XmlReader reader = XmlReader.Create(new StringReader("<Project>"), null, sourceUri);
        var document = new XmlDocument();
        XmlException exception = Should.Throw<XmlException>(() => document.Load(reader));

        ElementLocation location = ElementLocation.CreateFrom(exception);

        location.File.ShouldBe(new Uri(sourceUri).LocalPath);
        location.Line.ShouldBe(exception.LineNumber);
        location.Column.ShouldBe(exception.LinePosition);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("file", "file")]
    public void CreateFromXmlExceptionUsesSuppliedFile(string? file, string expectedFile)
    {
        var exception = new XmlException("message", null, 12, 34);

        ElementLocation location = ElementLocation.CreateFrom(file, exception);

        location.File.ShouldBe(expectedFile);
        location.Line.ShouldBe(12);
        location.Column.ShouldBe(34);
    }

    [Theory]
    [InlineData("file", 0, 0, "file")]
    [InlineData("file", 1, 0, "file (1)")]
    [InlineData("file", 1, 2, "file (1,2)")]
    [InlineData("file", 0, 2, "file")]
    public void LocationStringUsesAvailableCoordinates(string file, int line, int column, string expected)
        => ElementLocation.Create(file, line, column).LocationString.ShouldBe(expected);

    [Fact]
    public void EqualsUsesFileLineAndColumn()
    {
        ElementLocation location = ElementLocation.Create("file", 1, 2);

        location.Equals(location).ShouldBeTrue();
        location.Equals(ElementLocation.Create("FILE", 1, 2)).ShouldBeTrue();
        location.Equals(ElementLocation.Create("other", 1, 2)).ShouldBeFalse();
        location.Equals(ElementLocation.Create("file", 2, 2)).ShouldBeFalse();
        location.Equals(ElementLocation.Create("file", 1, 3)).ShouldBeFalse();
        location.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void EqualityIsLimitedToElementLocations()
    {
        var registryLocation = new RegistryLocation("registry");

        ElementLocation.Empty.Equals(registryLocation).ShouldBeFalse();
        registryLocation.Equals(ElementLocation.Empty).ShouldBeFalse();
    }

    [Fact]
    public void EqualLocationsHaveEqualHashCodes()
    {
        ElementLocation location1 = ElementLocation.Create("FILE", 1, 2);
        ElementLocation location2 = ElementLocation.Create("file", 1, 2);

        location1.Equals(location2).ShouldBeTrue();
        location1.GetHashCode().ShouldBe(location2.GetHashCode());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(65_536, 2)]
    public void ExternalSubclassUsesStructuralEquality(int line, int column)
    {
        ElementLocation location = ElementLocation.Create("FILE", line, column);
        ElementLocation externalLocation = new TestElementLocation("file", line, column);

        location.Equals(externalLocation).ShouldBeTrue();
        externalLocation.Equals(location).ShouldBeTrue();
        location.GetHashCode().ShouldBe(externalLocation.GetHashCode());
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(1, -2)]
    public void CreateRejectsNegativeCoordinates(int line, int column)
        => Should.Throw<InternalErrorException>(() => ElementLocation.Create("file", line, column));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void CreateWithoutFileReturnsEmpty(string? file)
    {
        ElementLocation.Create(file).ShouldBeSameAs(ElementLocation.Empty);
        ElementLocation.Create(file, 0, 0).ShouldBeSameAs(ElementLocation.Empty);
    }

    [Fact]
    public void EmptyLocationReturnsEmpty()
        => ElementLocation.EmptyLocation.ShouldBeSameAs(ElementLocation.Empty);

    [Fact]
    public void LargeColumnIsPreserved()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string content = ObjectModelHelpers.CleanupFileContents(
            $"""
            <Project xmlns='msbuildnamespace' ToolsVersion='msbuilddefaulttoolsversion'>
            <ItemGroup>{new string(' ', 70_000)}<x/></ItemGroup></Project>
            """);

        string file = env.CreateFile("large-column.proj", content).Path;

        InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(() => ProjectRootElement.Open(file));

        exception.ColumnNumber.ShouldBe(70_012);
        exception.LineNumber.ShouldBe(2);
    }

    [Fact]
    public void LargeLineIsPreserved()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string content = ObjectModelHelpers.CleanupFileContents(
            $"""
            <Project xmlns='msbuildnamespace' ToolsVersion='msbuilddefaulttoolsversion'>
            <ItemGroup>{string.Concat(Enumerable.Repeat("\r\n", 70_000))} <x/></ItemGroup></Project>
            """);
        string file = env.CreateFile("large-line.proj", content).Path;

        InvalidProjectFileException exception = Should.Throw<InvalidProjectFileException>(() => ProjectRootElement.Open(file));

        exception.LineNumber.ShouldBe(70_002);
        exception.ColumnNumber.ShouldBe(2);
    }

    [Theory]
    [InlineData(null, 0, 0, "FileOnly")]
    [InlineData("file", 65_535, 2, "Small")]
    [InlineData("file", 65_536, 65_537, "Regular")]
    public void SerializationPreservesLocationAndRepresentation(string? file, int line, int column, string representation)
    {
        ElementLocation location = ElementLocation.Create(file, line, column);
        ElementLocation deserializedLocation = RoundTrip(location).ShouldNotBeNull();

        deserializedLocation.File.ShouldBe(location.File);
        deserializedLocation.Line.ShouldBe(location.Line);
        deserializedLocation.Column.ShouldBe(location.Column);
        deserializedLocation.GetType().Name.ShouldBe(representation);
    }

    [Fact]
    [Trait("Category", "netcore-osx-failing")]
    [Trait("Category", "netcore-linux-failing")]
    public void LocationStringsAreSameForReadOnlyAndWritableLoads()
    {
        string content = ObjectModelHelpers.CleanupFileContents("""
            <Project ToolsVersion='msbuilddefaulttoolsversion' xmlns='msbuildnamespace'>
                <UsingTask TaskName='t' AssemblyName='a' Condition='true'/>
                <UsingTask TaskName='t' AssemblyFile='a' Condition='true'/>
                <ItemDefinitionGroup Condition='true' Label='l'>
                    <m Condition='true'>  foo  bar
                    </m>
                </ItemDefinitionGroup>
                <ItemGroup>
                    <i Include='i' Condition='true' Exclude='r'>
                        <m Condition='true'/>
                    </i>
                </ItemGroup>
                <PropertyGroup>
                    <p Condition='true'/>
                </PropertyGroup>
                <!-- A comment -->
                <Target Name='Build' Condition='true' Inputs='i' Outputs='o'>
                    <ItemGroup>
                        <i Include='i' Condition='true' Exclude='r'>
                            <m Condition='true'/>
                        </i>
                        <i Remove='r'/>
                    </ItemGroup>
                    <PropertyGroup xml:space= 'preserve'>             <x/>
                        <p     Condition='true'/>
                    </PropertyGroup>
                    <Error Text='xyz' ContinueOnError='true' Importance='high'/>
                </Target>
                <Import Project='p' Condition='false'/>
            </Project>
            """);

        using TestEnvironment env = TestEnvironment.Create(_output);
        string readWriteLoadLocations = GetLocations(env, content, readOnly: false);
        string readOnlyLoadLocations = GetLocations(env, content, readOnly: true);

        _output.WriteLine(readWriteLoadLocations);

        Helpers.VerifyAssertLineByLine(readWriteLoadLocations, readOnlyLoadLocations);
    }

    [Fact]
    public void SaveToFileThrowsWhenReadOnly()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        XmlDocumentWithLocation document = LoadXmlDocumentWithLocation(s_pathToCommonTargets, readOnly: true);
        string outputFile = env.CreateFile("output.xml").Path;

        document.IsReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => document.Save(outputFile));
    }

    [Fact]
    [Trait("Category", "netcore-osx-failing")]
    [Trait("Category", "netcore-linux-failing")]
    public void SaveToStreamThrowsWhenReadOnly()
    {
        XmlDocumentWithLocation document = LoadXmlDocumentWithLocation(s_pathToCommonTargets, readOnly: true);
        using var stream = new MemoryStream();

        document.IsReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => document.Save(stream));
    }

    [Fact]
    [Trait("Category", "netcore-osx-failing")]
    [Trait("Category", "netcore-linux-failing")]
    public void SaveToTextWriterThrowsWhenReadOnly()
    {
        XmlDocumentWithLocation document = LoadXmlDocumentWithLocation(s_pathToCommonTargets, readOnly: true);
        using var writer = new StringWriter();

        document.IsReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => document.Save(writer));
    }

    [Fact]
    [Trait("Category", "netcore-osx-failing")]
    [Trait("Category", "netcore-linux-failing")]
    public void SaveToXmlWriterThrowsWhenReadOnly()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        XmlDocumentWithLocation document = LoadXmlDocumentWithLocation(s_pathToCommonTargets, readOnly: true);
        using XmlWriter writer = XmlWriter.Create(env.CreateFile("output.xml").Path);

        document.IsReadOnly.ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => document.Save(writer));
    }

    [Fact]
    public void XmlNameTableThreadSafe_AtomizesConsistentlyAcrossStringAndCharArray()
    {
        var table = new XmlNameTableThreadSafe();

        table.Add(string.Empty).ShouldBeSameAs(string.Empty);
        table.Get(string.Empty).ShouldBeSameAs(string.Empty);
        table.Add(Array.Empty<char>(), 0, 0).ShouldBeSameAs(string.Empty);
        table.Get(Array.Empty<char>(), 0, 0).ShouldBeSameAs(string.Empty);
        table.Get("Missing").ShouldBeNull();
        table.Get("Missing".ToCharArray(), 0, 7).ShouldBeNull();
        table.Get("Missing".ToCharArray(), 0, -1).ShouldBeNull();

        Should.Throw<ArgumentNullException>(() => table.Add((string)null!));
        Should.Throw<ArgumentNullException>(() => table.Get((string)null!));
        Should.Throw<ArgumentNullException>(() => table.Add((char[])null!, 0, 1));
        Should.Throw<ArgumentOutOfRangeException>(() => table.Add("abc".ToCharArray(), 0, -1));
        Should.Throw<IndexOutOfRangeException>(() => table.Add("abc".ToCharArray(), 2, 2));

        // Exceed initial bucket capacity (512) to exercise multiple resizes.
        const int count = 1500;
        string[] added = new string[count];
        for (int i = 0; i < count; i++)
        {
            string name = $"PropertyName_{i}";
            added[i] = table.Add(name);
            added[i].ShouldBe(name);
        }

        for (int i = 0; i < count; i++)
        {
            string freshCopy = new string($"PropertyName_{i}".ToCharArray());
            char[] buffer = $"__PropertyName_{i}__".ToCharArray();

            table.Add(freshCopy).ShouldBeSameAs(added[i]);
            table.Get(freshCopy).ShouldBeSameAs(added[i]);
            table.Add(buffer, 2, freshCopy.Length).ShouldBeSameAs(added[i]);
            table.Get(buffer, 2, freshCopy.Length).ShouldBeSameAs(added[i]);
        }
    }

    [Fact]
    public void XmlNameTableThreadSafe_ConcurrentAddsAndGetsReturnSameAtom()
    {
        var table = new XmlNameTableThreadSafe();
        const int workerCount = 8;
        const int keyCount = 1200;
        string[][] results = new string[workerCount][];

        Parallel.For(0, workerCount, worker =>
        {
            string[] observed = new string[keyCount];
            for (int i = 0; i < keyCount; i++)
            {
                string key = $"ConcurrentKey_{i}";
                char[] chars = key.ToCharArray();
                if ((worker & 1) == 0)
                {
                    observed[i] = table.Add(new string(chars));
                    table.Get(chars, 0, chars.Length).ShouldBeSameAs(observed[i]);
                }
                else
                {
                    observed[i] = table.Add(chars, 0, chars.Length);
                    table.Get(key).ShouldBeSameAs(observed[i]);
                }
            }

            results[worker] = observed;
        });

        for (int i = 0; i < keyCount; i++)
        {
            string expected = results[0][i];
            for (int worker = 1; worker < workerCount; worker++)
            {
                results[worker][i].ShouldBeSameAs(expected);
            }
        }
    }

    [Fact]
    public void AttributeExpressedMetadataPreservesExactLocationAndTracksRename()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string content = """
            <Project>
              <ItemGroup>
                <Compile Include="a.cs" CustomMeta="val" />
              </ItemGroup>
            </Project>
            """;
        TransientTestFile file = env.CreateFile("attr-meta.proj", content);
        using var pc = new ProjectCollection();
        ProjectRootElement root = ProjectRootElement.Open(file.Path, pc);

        ProjectItemElement item = root.Items.ShouldHaveSingleItem();
        ProjectMetadataElement metadata = item.Metadata.ShouldHaveSingleItem();

        metadata.ExpressedAsAttribute.ShouldBeTrue();
        item.Location.File.ShouldBe(file.Path);
        item.Location.Line.ShouldBe(3);
        item.Location.Column.ShouldBe(5);
        metadata.Location.File.ShouldBe(file.Path);
        metadata.Location.Line.ShouldBe(3);
        metadata.Location.Column.ShouldBe(28);

        // XmlElementWithLocation/XmlAttributeWithLocation LineNumber/LinePosition match lazy Location.
        item.XmlElement.HasLineInfo().ShouldBeTrue();
        item.XmlElement.LineNumber.ShouldBe(item.Location.Line);
        item.XmlElement.LinePosition.ShouldBe(item.Location.Column);
        XmlAttributeWithLocation includeAttr = item.XmlElement.GetAttributeWithLocation("Include");
        includeAttr.HasLineInfo().ShouldBeTrue();
        includeAttr.LineNumber.ShouldBe(includeAttr.Location.Line);
        includeAttr.LinePosition.ShouldBe(includeAttr.Location.Column);

        string renamedPath = Path.Combine(Path.GetDirectoryName(file.Path)!, "renamed.proj");
        root.FullPath = renamedPath;

        item.Location.File.ShouldBe(renamedPath);
        metadata.Location.File.ShouldBe(renamedPath);
        metadata.Location.Line.ShouldBe(3);
        metadata.Location.Column.ShouldBe(28);
    }

    [Fact]
    public void OpenProjectDoesNotEagerlyMaterializeElementLocations()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string content = """
            <Project>
              <PropertyGroup Condition="'$(A)' == ''">
                <Prop>Value</Prop>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="a.cs" CustomMeta="val">
                  <SubMeta>sub</SubMeta>
                </Compile>
              </ItemGroup>
              <Target Name="Build">
                <Message Text="Hi" Importance="low" />
              </Target>
            </Project>
            """;
        TransientTestFile file = env.CreateFile("lazy-loc.proj", content);
        using var pc = new ProjectCollection();
        ProjectRootElement root = ProjectRootElement.Open(file.Path, pc);

        FieldInfo elemLocField = typeof(XmlElementWithLocation).GetField("_elementLocation", BindingFlags.Instance | BindingFlags.NonPublic)!;
        FieldInfo attrLocField = typeof(XmlAttributeWithLocation).GetField("_elementLocation", BindingFlags.Instance | BindingFlags.NonPublic)!;

        foreach (ProjectElement element in root.AllChildren)
        {
            elemLocField.GetValue(element.XmlElement).ShouldBeNull();
            foreach (XmlAttribute attr in element.XmlElement.Attributes)
            {
                attrLocField.GetValue(attr).ShouldBeNull();
            }
        }

        // Materializing one element populates only that element's cache.
        ProjectPropertyElement prop = root.Properties.ShouldHaveSingleItem();
        ElementLocation materialized = prop.Location;
        materialized.File.ShouldBe(file.Path);
        materialized.Line.ShouldBe(3);
        elemLocField.GetValue(prop.XmlElement).ShouldBeSameAs(materialized);
    }

    [Fact]
    public void ConcurrentLazyLocationAccessReturnsSameInstance()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string content = """
            <Project>
              <PropertyGroup>
                <P1 Condition="'$(X)' == ''">1</P1>
                <P2 Condition="'$(Y)' == ''">2</P2>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="a.cs" CustomMeta="v" />
              </ItemGroup>
            </Project>
            """;
        TransientTestFile file = env.CreateFile("concurrent-loc.proj", content);
        using var pc = new ProjectCollection();
        ProjectRootElement root = ProjectRootElement.Open(file.Path, pc);

        ProjectElement[] elements = root.AllChildren.ToArray();
        const int workers = 8;
        ElementLocation[][] observedElemLocs = new ElementLocation[workers][];
        ElementLocation?[][] observedCondLocs = new ElementLocation?[workers][];

        Parallel.For(0, workers, w =>
        {
            observedElemLocs[w] = new ElementLocation[elements.Length];
            observedCondLocs[w] = new ElementLocation?[elements.Length];
            for (int i = 0; i < elements.Length; i++)
            {
                observedElemLocs[w][i] = elements[i].Location;
                observedCondLocs[w][i] = elements[i].ConditionLocation;
            }
        });

        for (int i = 0; i < elements.Length; i++)
        {
            ElementLocation expected = observedElemLocs[0][i];
            ElementLocation? expectedCond = observedCondLocs[0][i];
            expected.File.ShouldBe(file.Path);
            expected.Line.ShouldBeGreaterThan(0);

            for (int w = 1; w < workers; w++)
            {
                observedElemLocs[w][i].ShouldBeSameAs(expected);
                observedCondLocs[w][i].ShouldBeSameAs(expectedCond);
            }
        }
    }

    private static ElementLocation? RoundTrip(ElementLocation location)
    {
        IElementLocation translatableLocation = location;
        TranslationHelpers.GetWriteTranslator().Translate(ref translatableLocation, ElementLocation.FactoryForDeserialization);

        IElementLocation? deserializedLocation = null;
        TranslationHelpers.GetReadTranslator().Translate(ref deserializedLocation, ElementLocation.FactoryForDeserialization);

        return (ElementLocation?)deserializedLocation;
    }

    private static XmlDocumentWithLocation LoadXmlDocumentWithLocation(string file, bool readOnly)
    {
        var document = new XmlDocumentWithLocation(loadAsReadOnly: readOnly)
        {
            FullPath = file,
            XmlResolver = null,
        };

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };

        using XmlReader reader = XmlReader.Create(file, settings);
        document.Load(reader);
        return document;
    }

    private static string GetLocations(TestEnvironment env, string content, bool readOnly)
    {
        string file = env.CreateFile($"locations-{readOnly}.proj", content).Path;
        XmlDocumentWithLocation document = LoadXmlDocumentWithLocation(file, readOnly);
        document.IsReadOnly.ShouldBe(readOnly);

        XmlNodeList? allNodes = document.SelectNodes("//*|//@*");
        allNodes.ShouldNotBeNull();

        var locations = new StringBuilder();
        foreach (XmlNode node in allNodes)
        {
            foreach (PropertyInfo property in node.GetType()
                .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (property.Name == "Location" && property.GetValue(node) is ElementLocation location)
                {
                    locations.Append($"{node.Name}=={node.Value ?? string.Empty}: {location.LocationString}\r\n");
                }
            }
        }

        locations.Length.ShouldBeGreaterThan(0);
        return locations.ToString().Replace(file, @"c:\foo\bar.csproj");
    }

    private sealed class TestElementLocation(string file, int line, int column) : ElementLocation
    {
        public override string File { get; } = file;

        public override int Line { get; } = line;

        public override int Column { get; } = column;
    }
}
