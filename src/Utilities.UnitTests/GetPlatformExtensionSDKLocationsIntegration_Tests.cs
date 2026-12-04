// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using Microsoft.Build.Evaluation;
#if FEATURE_WIN32_REGISTRY
using Microsoft.Win32;
#endif
using Shouldly;
using Xunit;

#nullable disable

namespace Microsoft.Build.UnitTests;

public sealed class GetPlatformExtensionSDKLocationsIntegration_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    /// <summary>
    ///  Verify that the GetPlatformExtensionSDKLocation method can be correctly called during evaluation time as a msbuild function.
    /// </summary>
    [Fact]
    public void VerifyGetInstalledSDKLocations()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);

        TransientTestFolder testDirectoryRoot = env.CreateFolder();
        TransientTestFolder platformFolder = testDirectoryRoot.CreateDirectory(Path.Combine("MyPlatform", "8.0"));
        TransientTestFolder sdkFolder = platformFolder.CreateDirectory(Path.Combine("ExtensionSDKs", "SDkWithManifest", "2.0"));
        string platformDirectory = platformFolder.Path + Path.DirectorySeparatorChar;
        string sdkDirectory = sdkFolder.Path + Path.DirectorySeparatorChar;

        string tempProjectContents = ObjectModelHelpers.CleanupFileContents("""
            <Project DefaultTargets="ExpandSDKReferenceAssemblies" ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                <PropertyGroup>
                    <TargetPlatformIdentifier>MyPlatform</TargetPlatformIdentifier>
                    <TargetPlatformVersion>8.0</TargetPlatformVersion>
                    <SDKLocation1>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=2.0','MyPlatform','8.0'))</SDKLocation1>
                    <SDKLocation2>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=V2.0','MyPlatform','8.0'))</SDKLocation2>
                    <SDKLocation3>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKLocation('MyPlatform','8.0'))</SDKLocation3>
                    <SDKName>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKDisplayName('MyPlatform','8.0'))</SDKName>
                </PropertyGroup>

                <Import Project="$(MSBuildBinPath)\Microsoft.Common.targets"/>
            </Project>
            """);

        env.SetEnvironmentVariable("MSBUILDSDKREFERENCEDIRECTORY", testDirectoryRoot.Path);
        env.SetEnvironmentVariable("MSBUILDDISABLEREGISTRYFORSDKLOOKUP", "true");

        platformFolder.CreateFile("SDKManifest.xml", "HI");
        sdkFolder.CreateFile("SDKManifest.xml", "HI");
        TransientTestFile testProjectFile = testDirectoryRoot.CreateFile("testproject.csproj", tempProjectContents);

        using ProjectCollection pc = new();
        Project project = pc.LoadProject(testProjectFile.Path);
        string propertyValue1 = project.GetPropertyValue("SDKLocation1");
        string propertyValue2 = project.GetPropertyValue("SDKLocation2");
        string propertyValue3 = project.GetPropertyValue("SDKLocation3");
        string sdkName = project.GetPropertyValue("SDKName");

        propertyValue1.ShouldBe(sdkDirectory, StringCompareShould.IgnoreCase);
        propertyValue2.Length.ShouldBe(0);
        propertyValue3.ShouldBe(platformDirectory, StringCompareShould.IgnoreCase);

        // No displayname set in the SDK manifest, so it mocks one up
        sdkName.ShouldBe("MyPlatform 8.0");
    }

    /// <summary>
    ///  Verify that the GetPlatformExtensionSDKLocation method can be correctly called during evaluation time as a msbuild function.
    /// </summary>
    [Fact]
    public void VerifyGetInstalledSDKLocations2()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);

        TransientTestFolder testDirectoryRoot = env.CreateFolder();
        TransientTestFolder platformFolder = testDirectoryRoot.CreateDirectory(Path.Combine("MyPlatform", "8.0"));
        TransientTestFolder sdkFolder = platformFolder.CreateDirectory(Path.Combine("ExtensionSDKs", "SDkWithManifest", "2.0"));
        string platformDirectory = platformFolder.Path + Path.DirectorySeparatorChar;
        string sdkDirectory = sdkFolder.Path + Path.DirectorySeparatorChar;

        string tempProjectContents = ObjectModelHelpers.CleanupFileContents($"""
            <Project DefaultTargets="ExpandSDKReferenceAssemblies" ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                <PropertyGroup>
                    <TargetPlatformIdentifier>MyPlatform</TargetPlatformIdentifier>
                    <TargetPlatformVersion>8.0</TargetPlatformVersion>
                    <SDKDirectoryRoot>{testDirectoryRoot.Path}</SDKDirectoryRoot>
                    <SDKLocation1>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=2.0','MyPlatform','8.0', '$(SDKDirectoryRoot)',''))</SDKLocation1>
                    <SDKLocation2>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=V2.0','MyPlatform','8.0', '$(SDKDirectoryRoot)',''))</SDKLocation2>
                    <SDKLocation3>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKLocation('MyPlatform','8.0', '$(SDKDirectoryRoot)',''))</SDKLocation3>
                    <SDKName>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKDisplayName('MyPlatform','8.0', '$(SDKDirectoryRoot)', ''))</SDKName>
                </PropertyGroup>

                <Import Project="$(MSBuildBinPath)\Microsoft.Common.targets"/>
            </Project>
            """);

        const string PlatformSDKManifestContents = """
            <FileList
                DisplayName = "My cool platform SDK!">
            </FileList>
            """;

        env.SetEnvironmentVariable("MSBUILDDISABLEREGISTRYFORSDKLOOKUP", "true");

        platformFolder.CreateFile("SDKManifest.xml", PlatformSDKManifestContents);
        sdkFolder.CreateFile("SDKManifest.xml", "HI");
        TransientTestFile testProjectFile = testDirectoryRoot.CreateFile("testproject.csproj", tempProjectContents);

        using ProjectCollection pc = new();
        Project project = pc.LoadProject(testProjectFile.Path);
        string propertyValue1 = project.GetPropertyValue("SDKLocation1");
        string propertyValue2 = project.GetPropertyValue("SDKLocation2");
        string propertyValue3 = project.GetPropertyValue("SDKLocation3");
        string sdkName = project.GetPropertyValue("SDKName");

        propertyValue1.ShouldBe(sdkDirectory, StringCompareShould.IgnoreCase);
        propertyValue3.ShouldBe(platformDirectory, StringCompareShould.IgnoreCase);
        propertyValue2.Length.ShouldBe(0);
        sdkName.ShouldBe("My cool platform SDK!");
    }

#if FEATURE_REGISTRY_SDKS
    /// <summary>
    ///  Setup some fake entries in the registry and verify we get the correct sdk from there.
    /// </summary>
    [Fact]
    public void VerifyGetInstalledSDKLocations3()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestRegistryKey registryKey = env.CreateRegistryKey();

        TransientTestFolder testDirectoryRoot = env.CreateFolder();
        TransientTestFolder platformFolder = testDirectoryRoot.CreateDirectory(Path.Combine("MyPlatform", "8.0"));
        TransientTestFolder sdkFolder = platformFolder.CreateDirectory(Path.Combine("ExtensionSDKs", "SDkWithManifes", "2.0"));
        string platformDirectory = platformFolder.Path + Path.DirectorySeparatorChar;
        string sdkDirectory = sdkFolder.Path + Path.DirectorySeparatorChar;

        string tempProjectContents = ObjectModelHelpers.CleanupFileContents($"""
            <Project DefaultTargets="ExpandSDKReferenceAssemblies" ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                <PropertyGroup>
                    <TargetPlatformIdentifier>MyPlatform</TargetPlatformIdentifier>
                    <TargetPlatformVersion>8.0</TargetPlatformVersion>
                    <SDKRegistryRoot>{registryKey.SubKeyPath}</SDKRegistryRoot>
                    <SDKDiskRoot>Somewhere</SDKDiskRoot>
                    <SDKLocation1>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=2.0','MyPlatform','8.0', '$(SDKDirectoryRoot)','$(SDKRegistryRoot)'))</SDKLocation1>
                    <SDKLocation2>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformExtensionSDKLocation('SDkWithManifest, Version=V2.0','MyPlatform','8.0', '$(SDKDirectoryRoot)','$(SDKRegistryRoot)'))</SDKLocation2>
                    <SDKLocation3>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKLocation('MyPlatform','8.0', '$(SDKDirectoryRoot)','$(SDKRegistryRoot)'))</SDKLocation3>
                    <SDKName>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKDisplayName('MyPlatform','8.0', '$(SDKDirectoryRoot)', '$(SDKRegistryRoot)'))</SDKName>
                </PropertyGroup>

                <Import Project="$(MSBuildBinPath)\Microsoft.Common.targets"/>
            </Project>
            """);

        const string PlatformSDKManifestContents = """
            <FileList
                DisplayName = "MyPlatform from the registry"
                PlatformIdentity = "MyPlatform, version=8.0"
                TargetFramework = ".NETCore, version=v4.5; .NETFramework, version=v4.5"
                MinVSVersion = "12.0"
                MinOSVersion = "6.2.1"
                MaxOSVersionTested = "6.2.1"
                UnsupportedDowntarget = "MyPlatform, version=8.0">

                <File Reference = "Windows">
                    <ToolboxItems VSCategory = "Toolbox.Default"/>
                </File>
            </FileList>
            """;

        using (RegistryKey sdkKey = registryKey.Key.CreateSubKey(@"MyPlatform\v8.0\ExtensionSDKS\SDKWithManifest\2.0"))
        {
            sdkKey.SetValue("", sdkDirectory);
        }

        using (RegistryKey platformKey = registryKey.Key.CreateSubKey(@"MyPlatform\v8.0"))
        {
            platformKey.SetValue("", platformDirectory);
        }

        sdkFolder.CreateFile("SDKManifest.xml", "HI");
        platformFolder.CreateFile("SDKManifest.xml", PlatformSDKManifestContents);

        TransientTestFile testProjectFile = testDirectoryRoot.CreateFile("testproject.csproj", tempProjectContents);

        using ProjectCollection pc = new();
        Project project = pc.LoadProject(testProjectFile.Path);
        string propertyValue1 = project.GetPropertyValue("SDKLocation1");
        string propertyValue2 = project.GetPropertyValue("SDKLocation2");
        string propertyValue3 = project.GetPropertyValue("SDKLocation3");
        string sdkName = project.GetPropertyValue("SDKName");

        propertyValue1.ShouldBe(sdkDirectory, StringCompareShould.IgnoreCase);
        propertyValue3.ShouldBe(platformDirectory, StringCompareShould.IgnoreCase);
        propertyValue2.Length.ShouldBe(0);
        sdkName.ShouldBe("MyPlatform from the registry");
    }

    /// <summary>
    ///  Verify that the GetPlatformSDKPropsFileLocation method can be correctly called for pre-OneCore SDKs
    ///  during evaluation time as a msbuild function.
    /// </summary>
    [Fact]
    public void VerifyGetPreOneCoreSDKPropsLocation()
    {
        // This is the mockup layout for SDKs before One Core SDK.
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestRegistryKey registryKey = env.CreateRegistryKey();

        TransientTestFolder testDirectoryRoot = env.CreateFolder();
        TransientTestFolder platformFolder = testDirectoryRoot.CreateDirectory(Path.Combine("MyPlatform", "8.0"));
        TransientTestFolder propsFolder = platformFolder.CreateDirectory(Path.Combine("DesignTime", "CommonConfiguration", "Neutral"));
        string platformDirectory = platformFolder.Path + Path.DirectorySeparatorChar;
        string propsDirectory = propsFolder.Path;

        string tempProjectContents = ObjectModelHelpers.CleanupFileContents($"""
            <Project DefaultTargets="ExpandSDKReferenceAssemblies" ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                <PropertyGroup>
                    <TargetPlatformIdentifier>MyPlatform</TargetPlatformIdentifier>
                    <TargetPlatformVersion>8.0</TargetPlatformVersion>
                    <SDKRegistryRoot>{registryKey.SubKeyPath}</SDKRegistryRoot>
                    <SDKDiskRoot>Somewhere</SDKDiskRoot>
                    <PlatformSDKLocation>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKLocation('MyPlatform', '8.0', '$(SDKDirectoryRoot)', '$(SDKRegistryRoot)'))</PlatformSDKLocation>
                    <PropsLocation>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKPropsFileLocation('',' ','MyPlatform',' ','8.0', '$(SDKDirectoryRoot)', '$(SDKRegistryRoot)'))</PropsLocation>
                </PropertyGroup>

                <Import Project="$(MSBuildBinPath)\Microsoft.Common.targets"/>
            </Project>
            """);

        using (RegistryKey platformKey = registryKey.Key.CreateSubKey(@"MyPlatform\v8.0"))
        {
            platformKey.SetValue("InstallationFolder", platformDirectory);
        }

        platformFolder.CreateFile("SDKManifest.xml", "Test");

        using ProjectCollection pc = new();
        Project project = ObjectModelHelpers.CreateInMemoryProject(pc, tempProjectContents);

        string propertyValue = project.GetPropertyValue("PlatformSDKLocation");
        string propsLocation = project.GetPropertyValue("PropsLocation");

        propertyValue.ShouldBe(platformDirectory, StringCompareShould.IgnoreCase);
        propsLocation.ShouldBe(propsDirectory, StringCompareShould.IgnoreCase);
    }

    /// <summary>
    ///  Verify that the GetPlatformSDKPropsFileLocation method can be correctly called for OneCore SDK during
    ///  evaluation time as a msbuild function.
    /// </summary>
    [Fact]
    public void VerifyGetOneCoreSDKPropsLocation()
    {
        // This is the mockup layout for One Core SDK.
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestRegistryKey registryKey = env.CreateRegistryKey();

        TransientTestFolder testDirectoryRoot = env.CreateFolder();
        TransientTestFolder platformFolder = testDirectoryRoot.CreateDirectory(Path.Combine("OneCoreSDK", "1.0"));
        TransientTestFolder propsFolder = platformFolder.CreateDirectory(
            Path.Combine("DesignTime", "CommonConfiguration", "Neutral", "MyPlatform", "0.8.0.0"));
        TransientTestFolder platformFolder2 = platformFolder.CreateDirectory(Path.Combine("Platforms", "MyPlatform", "0.8.0.0"));
        string platformDirectory = platformFolder.Path + Path.DirectorySeparatorChar;
        string propsDirectory = propsFolder.Path;

        string tempProjectContents = ObjectModelHelpers.CleanupFileContents($"""
            <Project DefaultTargets="ExpandSDKReferenceAssemblies" ToolsVersion="msbuilddefaulttoolsversion" xmlns="msbuildnamespace">
                <PropertyGroup>
                    <TargetPlatformIdentifier>MyPlatform</TargetPlatformIdentifier>
                    <TargetPlatformVersion>8.0</TargetPlatformVersion>
                    <SDKRegistryRoot>{registryKey.SubKeyPath}</SDKRegistryRoot>
                    <SDKDiskRoot>Somewhere</SDKDiskRoot>
                    <PlatformSDKLocation>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKLocation('OneCoreSDK', '1.0', '', '$(SDKRegistryRoot)'))</PlatformSDKLocation>
                    <PropsLocation>$([Microsoft.Build.Utilities.ToolLocationHelper]::GetPlatformSDKPropsFileLocation('OneCoreSDK','1.0','MyPlatform',' ','0.8.0.0', '', '$(SDKRegistryRoot)'))</PropsLocation>
                </PropertyGroup>

                <Import Project="$(MSBuildBinPath)\Microsoft.Common.targets"/>
            </Project>
            """);

        using (RegistryKey platformKey = registryKey.Key.CreateSubKey(@"OneCoreSDK\1.0"))
        {
            platformKey.SetValue("InstallationFolder", platformDirectory);
        }

        platformFolder.CreateFile("SDKManifest.xml", "Test");
        platformFolder2.CreateFile("Platform.xml", "Test");

        using ProjectCollection pc = new();
        Project project = ObjectModelHelpers.CreateInMemoryProject(pc, tempProjectContents);

        string propertyValue = project.GetPropertyValue("PlatformSDKLocation");
        string propsLocation = project.GetPropertyValue("PropsLocation");

        propertyValue.ShouldBe(platformDirectory, StringCompareShould.IgnoreCase);
        propsLocation.ShouldBe(propsDirectory, StringCompareShould.IgnoreCase);
    }
#endif
}
