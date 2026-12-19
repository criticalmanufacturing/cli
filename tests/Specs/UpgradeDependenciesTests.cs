using Cmf.CLI.Commands;
using Cmf.CLI.Utilities;
using FluentAssertions;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Compression;
using Xunit;

namespace tests.Specs;

public class UpgradeDependenciesTests
{
    private readonly MockFileSystem fs = new();
    private readonly NuGetVersion target = NuGetVersion.Parse("12.0.1");
    private const string Project = "/repo/tests/App.csproj";
    private const string Central = "/repo/Directory.Packages.props";
    private const string Assets = "/repo/tests/obj/project.assets.json";

    private void Apply(Func<IFileInfo, bool, int> restore) =>
        UpgradeDependencies.Apply(fs.DirectoryInfo.New("/repo"), [fs.FileInfo.New(Project)], target, restore);

    [Fact]
    public void OnlySelectsInheritedPropsForProjectsInScope()
    {
        const string explicitFramework = "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";
        fs.AddFile("/repo/Directory.Build.props", new MockFileData(explicitFramework));
        fs.AddFile("/repo/tools/Unrelated.csproj", new MockFileData("<Project />"));
        fs.AddFile(Project, new MockFileData(explicitFramework));
        fs.AddFile("/repo/Business/Directory.Build.props", new MockFileData(explicitFramework));
        fs.AddFile("/repo/Business/A.csproj", new MockFileData("<Project />"));
        var root = fs.DirectoryInfo.New("/repo");
        var owned = new[] { fs.FileInfo.New(Project), fs.FileInfo.New("/repo/Business/A.csproj") };

        var selected = UpgradeDependencies.FrameworkProps(root, root.GetFiles("*", SearchOption.AllDirectories),
            owned, "net8.0", "net10.0");

        selected.Should().ContainSingle().Which.Directory.Name.Should().Be("Business");
    }

    [Fact]
    public void BlocksPropsChangeSharedWithAnUnrelatedProject()
    {
        fs.AddFile("/repo/Directory.Build.props", new MockFileData("""
            <Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
            """));
        fs.AddFile(Project, new MockFileData("<Project />"));
        fs.AddFile("/repo/tools/Tool.csproj", new MockFileData("<Project />"));
        var root = fs.DirectoryInfo.New("/repo");

        Action select = () => UpgradeDependencies.FrameworkProps(root, root.GetFiles("*", SearchOption.AllDirectories),
            [fs.FileInfo.New(Project)], "net8.0", "net10.0");

        select.Should().Throw<CliException>().WithMessage("*Directory.Build.props*Tool.csproj*");
    }

    [Fact]
    public void BlocksAnExternalConsumerBeforeSavingTheSharedMinimum()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project><ItemGroup>
              <PackageReference Include="Cmf.Core.PageObjects" />
              <PackageReference Include="MSTest.TestFramework" />
            </ItemGroup></Project>
            """));
        const string original = """
            <Project><ItemGroup>
              <PackageVersion Include="Cmf.Core.PageObjects" Version="12.0.1" />
              <PackageVersion Include="MSTest.TestFramework" Version="2.2.3" />
            </ItemGroup></Project>
            """;
        fs.AddFile(Central, new MockFileData(original));
        fs.AddFile(Assets, new MockFileData("""
            {"targets":{"net10.0":{
              "Cmf.Core.PageObjects/12.0.1":{"type":"package","dependencies":{"MSTest.TestFramework":"4.4.1"}},
              "MSTest.TestFramework/2.2.3":{"type":"package"}
            }}}
            """));
        fs.AddFile("/repo/Tools/Tool.csproj", new MockFileData("""
            <Project><ItemGroup><PackageReference Include="mstest.testframework" /></ItemGroup></Project>
            """));
        fs.AddFile("/repo/Tools/packages.lock.json", new MockFileData("{}"));
        var root = fs.DirectoryInfo.New("/repo");
        var calls = new List<string>();

        Action upgrade = () => UpgradeDependencies.Apply(root, [fs.FileInfo.New(Project)], target, (project, _) =>
        {
            calls.Add(project.Name);
            return 0;
        }, stagedFiles: root.GetFiles("*", SearchOption.AllDirectories));

        upgrade.Should().Throw<CliException>().WithMessage("*Directory.Packages.props*Tool.csproj*");
        calls.Should().Equal("App.csproj");
        fs.File.ReadAllText(Central).Should().Be(original);
        fs.File.ReadAllText("/repo/Tools/packages.lock.json").Should().Be("{}");
    }

    [Fact]
    public void BlocksTransitiveExternalLockWithoutRestoringOutsideTheSelection()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project><ItemGroup><PackageReference Include="Cmf.Core.PageObjects" Version="12.0.0" /></ItemGroup></Project>
            """));
        fs.AddFile(Assets, new MockFileData("""{"targets":{"net10.0":{"Cmf.Core.PageObjects/12.0.1":{"type":"package"}}}}"""));
        fs.AddFile("/repo/Shared/Bridge.csproj", new MockFileData("""
            <Project><ItemGroup><ProjectReference Include="../tests/App.csproj" /></ItemGroup></Project>
            """));
        fs.AddFile("/repo/Tools/Tool.csproj", new MockFileData("""
            <Project><ItemGroup><ProjectReference Include="../Shared/Bridge.csproj" /></ItemGroup></Project>
            """));
        fs.AddFile("/repo/Tools/packages.lock.json", new MockFileData("{}"));
        var root = fs.DirectoryInfo.New("/repo");
        var calls = new List<string>();

        Action upgrade = () => UpgradeDependencies.Apply(root, [fs.FileInfo.New(Project)], target, (project, _) =>
        {
            calls.Add(project.Name);
            return 0;
        }, stagedFiles: root.GetFiles("*", SearchOption.AllDirectories));

        upgrade.Should().Throw<CliException>().WithMessage("*ProjectReference*Tool.csproj*");
        calls.Should().Equal("App.csproj");
        fs.File.ReadAllText("/repo/Tools/packages.lock.json").Should().Be("{}");
    }

    [Fact]
    public void PatchRechecksDirectAndTransitiveProjectReferenceLocksOnlyOnce()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project><ItemGroup><PackageReference Include="Cmf.Core.PageObjects" Version="12.0.0" /></ItemGroup></Project>
            """));
        fs.AddFile(Assets, new MockFileData("""{"targets":{"net10.0":{"Cmf.Core.PageObjects/12.0.1":{"type":"package"}}}}"""));
        fs.AddFile("/repo/peer/Peer.csproj", new MockFileData("""
            <Project><ItemGroup><ProjectReference Include="..\tests\App.csproj" /></ItemGroup></Project>
            """));
        fs.AddFile("/repo/top/Top.csproj", new MockFileData("""
            <Project><ItemGroup><ProjectReference Include="../peer/Peer.csproj" /></ItemGroup></Project>
            """));
        fs.AddFile("/repo/other/Unrelated.csproj", new MockFileData("<Project />"));
        foreach (var folder in new[] { "tests", "peer", "top", "other" })
            fs.AddFile($"/repo/{folder}/packages.lock.json", new MockFileData("{}"));
        var calls = new List<(string, bool)>();
        var root = fs.DirectoryInfo.New("/repo");

        UpgradeDependencies.Apply(root, root.GetFiles("*.csproj", SearchOption.AllDirectories), target, (project, locked) =>
        {
            calls.Add((project.Name, locked));
            return 0;
        });

        calls.Should().BeEquivalentTo(new[]
        {
            ("App.csproj", false), ("Peer.csproj", false), ("Top.csproj", false),
            ("App.csproj", true), ("Peer.csproj", true), ("Top.csproj", true)
        });
    }

    [Fact]
    public void FollowsEachTargetGraphAndPreservesCompatibleHigherPins()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project>
              <PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks><VersionPrefix>1.0</VersionPrefix><VersionSuffix>dev</VersionSuffix></PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Cmf.MES.PageObjects"><Version>10.2.16</Version></PackageReference>
                <PackageReference Include="Cmf.Custom.Client" Version="10.2.16" />
                <PackageReference Include="Cmf.Common.TestUtilities" Version="2.3.4" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="MSTest.TestFramework" Version="3.5.0" />
              </ItemGroup>
              <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                <PackageReference Include="MSTest.TestFramework" Version="2.2.3" />
              </ItemGroup>
            </Project>
            """));

        int calls = 0;
        Apply((_, _) =>
        {
            fs.AddFile(Assets, new MockFileData("""
                { "targets": {
                   "net8.0": {
                     "Cmf.MES.PageObjects/12.0.1": { "type":"package", "dependencies":{"MSTest.TestFramework":"3.1.0"} },
                     "MSTest.TestFramework/3.5.0": { "type":"package" }
                   },
                   "net10.0": {
                     "Cmf.MES.PageObjects/12.0.1": { "type":"package", "dependencies":{"Cmf.Core.PageObjects":"12.0.1"} },
                     "Cmf.Core.PageObjects/12.0.1": { "type":"package", "dependencies":{"mstest.testframework":"[4.4.1, 5.0.0)"} },
                     "Other/1.0.0": { "type":"package", "dependencies":{"MSTest.TestFramework":"9.0.0"} },
                     "MSTest.TestFramework/4.4.1": { "type":"package" }
                   }
                } }
                """));
            return ++calls == 1 ? 1 : 0;
        });

        calls.Should().Be(2);
        fs.File.ReadAllText(Project).Should().Contain("<Version>12.0.1</Version>")
            .And.Contain("Version=\"3.5.0\"").And.Contain("Version=\"4.4.1\"")
            .And.Contain("Version=\"2.3.4\"").And.Contain("Version=\"10.2.16\"")
            .And.Contain("<VersionPrefix>1.0</VersionPrefix><VersionSuffix>dev</VersionSuffix>");
    }

    [Fact]
    public void PageObjectsFollowTheProductWhileUtilitiesAndGeneratedSdksKeepTheirPins()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project><ItemGroup>
              <PackageReference Include="Cmf.Core.Controls.PageObjects" Version="10.2.16" />
              <PackageReference Include="Cmf.Core.Dashboards.PageObjects" Version="10.2.16" />
              <PackageReference Include="Cmf.Common.CustomActionUtilities" Version="10.1.0" />
              <PackageReference Include="Cmf.Common.TestUtilities" Version="2.3.4" />
              <PackageReference Include="Cmf.LightBusinessObjects" Version="12.0.1-20261203052327" />
            </ItemGroup></Project>
            """));
        fs.AddFile(Assets, new MockFileData("""
            {"targets":{"net10.0":{
              "Cmf.Core.Controls.PageObjects/12.0.1":{"type":"package"},
              "Cmf.Core.Dashboards.PageObjects/12.0.1":{"type":"package"}
            }}}
            """));

        Apply((_, _) => 0);

        fs.File.ReadAllText(Project).Should().Contain("Cmf.Core.Controls.PageObjects\" Version=\"12.0.1\"")
            .And.Contain("Cmf.Core.Dashboards.PageObjects\" Version=\"12.0.1\"")
            .And.Contain("Version=\"10.1.0\"").And.Contain("Version=\"2.3.4\"")
            .And.Contain("Version=\"12.0.1-20261203052327\"");
    }

    [Fact]
    public void IncompatibleGeneratedSdkRequiresReviewWithoutReplacingLocalPin()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project><ItemGroup>
              <PackageReference Include="Cmf.Core.PageObjects" Version="12.0.1" />
              <PackageReference Include="Cmf.LightBusinessObjects" Version="10.2.16-local" />
            </ItemGroup></Project>
            """));
        fs.AddFile(Assets, new MockFileData("""
            {"targets":{"net10.0":{
              "Cmf.Core.PageObjects/12.0.1":{"type":"package","dependencies":{"Cmf.LightBusinessObjects":"12.0.1"}}
            }}}
            """));

        Action act = () => Apply((_, _) => 0);

        act.Should().Throw<CliException>().WithMessage("*Cmf.LightBusinessObjects*");
        fs.File.ReadAllText(Project).Should().Contain("10.2.16-local");
    }

    [Fact]
    public void PartialUpgradeUsesNearestCentralVersionWithoutIntroducingOverrides()
    {
        var original = """<Project><ItemGroup><PackageReference Include="Cmf.Core.PageObjects" /><PackageReference Include="MSTest.TestFramework" /></ItemGroup></Project>""";
        fs.AddFile(Project, new MockFileData(original));
        fs.AddFile(Central, new MockFileData("""
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="Cmf.Core.PageObjects" Version="12.0.1" />
                <PackageVersion Include="MSTest.TestFramework" Version="2.2.3" />
                <PackageVersion Include="Cmf.Foundation.Unused" Version="10.2.16" />
              </ItemGroup>
            </Project>
            """));
        fs.AddFile(Assets, new MockFileData("""
            { "targets": { "net10.0": {
                "Cmf.Core.PageObjects/12.0.1": { "type":"package", "dependencies":{"MSTest.TestFramework":"4.4.1"} },
                "MSTest.TestFramework/4.4.1": { "type":"package" }
            } } }
            """));

        const string reference = """<Project><ItemGroup><PackageReference Include="MSTest.TestFramework" /></ItemGroup></Project>""";
        fs.AddFile("/repo/peer/Peer.csproj", new MockFileData(reference));
        fs.AddFile("/repo/peer/packages.lock.json", new MockFileData("{}"));
        fs.AddFile("/repo/nested/Other.csproj", new MockFileData(reference));
        fs.AddFile("/repo/nested/Directory.Packages.props", new MockFileData("<Project />"));
        fs.AddFile("/repo/override/Override.csproj", new MockFileData(reference.Replace(" />", " VersionOverride=\"5.0.0\" />")));
        fs.AddFile("/repo/independent/Independent.csproj", new MockFileData(reference.Replace("MSTest.TestFramework", "Other")));
        var root = fs.DirectoryInfo.New("/repo");
        var peers = new List<bool>();
        UpgradeDependencies.Apply(root, root.GetFiles("*.csproj", SearchOption.AllDirectories), target, (project, locked) =>
        {
            if (project.Name != "App.csproj")
            {
                project.Name.Should().Be("Peer.csproj");
                fs.File.ReadAllText(Central).Should().Contain("Version=\"4.4.1\"");
                peers.Add(locked);
            }
            return 0;
        });

        peers.Should().Equal(false, true);
        fs.File.ReadAllText(Project).Should().Be(original);
        fs.File.ReadAllText(Central).Should().Contain("Version=\"4.4.1\"").And.Contain("Version=\"10.2.16\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BlocksWhenFrameworkChangeSilentlyDropsAnActiveDependency(bool inherited)
    {
        const string framework = "<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
        var project = $$"""
            <Project>
              {{(inherited ? "" : framework)}}
              <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                <PackageReference Include="Cmf.Core.PageObjects" Version="11.1.0" />
              </ItemGroup>
            </Project>
            """;
        fs.AddFile(Project, new MockFileData(project));
        if (inherited)
            fs.AddFile("/repo/Directory.Build.props", new MockFileData($"<Project>{framework}</Project>"));
        var changed = fs.FileInfo.New(inherited ? "/repo/Directory.Build.props" : Project);

        Action upgrade = () => UpgradeDependencies.Apply(fs.DirectoryInfo.New("/repo"), [fs.FileInfo.New(Project)], target,
            (_, _) => throw new InvalidOperationException(), frameworkChanges: [changed], previousFramework: "net8.0");

        upgrade.Should().Throw<CliException>().WithMessage("*Cmf.Core.PageObjects*App.csproj*");
        fs.File.ReadAllText(Project).Should().Be(project);
    }

    [Fact]
    public void AcceptsAnAlternativeDeclarationOfTheSamePackageForTheNewFramework()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <PackageReference Condition="'$(TargetFramework)' == 'net8.0'" Include="Cmf.Core.PageObjects" Version="11.1.0" />
                <PackageReference Condition="'$(TargetFramework)' == 'net10.0'" Include="cmf.core.pageobjects" Version="12.0.0" />
                <PackageReference Condition="'$(Configuration)' == 'Debug'" Include="Other" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """));
        fs.AddFile(Assets, new MockFileData("""{"targets":{"net10.0":{"Cmf.Core.PageObjects/12.0.1":{"type":"package"}}}}"""));
        var file = fs.FileInfo.New(Project);

        UpgradeDependencies.Apply(fs.DirectoryInfo.New("/repo"), [file], target, (_, _) => 0,
            frameworkChanges: [file], previousFramework: "net8.0");

        fs.File.ReadAllText(Project).Should().Contain("Version=\"11.1.0\"").And.Contain("Version=\"12.0.1\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RechecksLockForMigratedFrameworkEvenWithoutProductReferences(bool inherited)
    {
        const string framework = "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
        fs.AddFile(Project, new MockFileData(inherited ? "<Project />" : framework));
        fs.AddFile("/repo/tests/packages.lock.json", new MockFileData("{}"));
        fs.AddFile("/repo/Directory.Build.props", new MockFileData(framework));
        fs.AddFile("/repo/unaffected/Other.csproj", new MockFileData(framework));
        var changed = fs.FileInfo.New(inherited ? "/repo/Directory.Build.props" : Project);
        var root = fs.DirectoryInfo.New("/repo");
        var restores = new List<bool>();

        UpgradeDependencies.Apply(root, root.GetFiles("*.csproj", SearchOption.AllDirectories), target, (project, locked) =>
        {
            project.Name.Should().Be("App.csproj");
            restores.Add(locked);
            return 0;
        }, frameworkChanges: [changed]);

        restores.Should().Equal(false, true);
    }

    [Theory]
    [InlineData("""<PackageReference Include="Cmf.Custom.Data" Version="10.2.16" />""")]
    [InlineData("""<Reference Include="Cmf.LightBusinessObjects"><HintPath>Libs/Cmf.LightBusinessObjects.dll</HintPath></Reference>""")]
    [InlineData("""<PackageReference Include="Cmf.LightBusinessObjects" Version="12.0.1-local" />""")]
    [InlineData("""<PackageReference Include="Cmf.Common.CustomActionUtilities" Version="10.1.0" />""")]
    [InlineData("""<PackageReference Include="Cmf.Core.PageObjects" Version="<%= $CLI_PARAM_MESVersion %>" />""")]
    public void NoRestoreForIndependentPackagesOrUnrenderedTemplates(string reference)
    {
        fs.AddFile(Project, new MockFileData($"<Project><ItemGroup>{reference}</ItemGroup></Project>"));
        Apply((_, _) => throw new InvalidOperationException());
    }

    [Theory]
    [InlineData("""<PackageReference Include="Cmf.Core.PageObjects" Version="$(ProductVersion)" />""")]
    [InlineData("""<PackageReference Include="Cmf.Core.PageObjects" />""")]
    [InlineData("""<PackageReference Include="Cmf.Core.PageObjects" Version="12.0.1" /><ProjectReference Include="../../outside/App.csproj" />""")]
    public void UnsupportedEditsAndExternalProjectsFailBeforeRestore(string reference)
    {
        var contents = $"<Project><ItemGroup>{reference}</ItemGroup></Project>";
        fs.AddFile(Project, new MockFileData(contents));
        fs.AddFile("/outside/App.csproj", new MockFileData("<Project />"));

        Action act = () => Apply((_, _) => throw new InvalidOperationException());

        act.Should().Throw<CliException>().WithMessage("*App.csproj*");
        fs.File.ReadAllText(Project).Should().Be(contents);
    }

    [Fact]
    public void ConditionalCentralVersionsAreScopedByFrameworkAndKeepHigherProduct()
    {
        fs.AddFile(Project, new MockFileData("""
            <Project>
              <PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>
              <ItemGroup><PackageReference Include="cmf.core.pageobjects" /></ItemGroup>
            </Project>
            """));
        fs.AddFile(Central, new MockFileData("""
            <Project>
              <ItemGroup>
                <PackageVersion Include="Cmf.Core.PageObjects" Version="12.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                <PackageVersion Include="Cmf.Core.PageObjects" Version="12.0.2" Condition="'$(TargetFramework)' == 'net10.0'" />
              </ItemGroup>
            </Project>
            """));
        fs.AddFile(Assets, new MockFileData("""
            {"targets":{
              "net8.0":{"Cmf.Core.PageObjects/12.0.1":{"type":"package"}},
              "net10.0":{"Cmf.Core.PageObjects/12.0.2":{"type":"package"}}
            }}
            """));

        Apply((_, _) => 0);

        fs.File.ReadAllText(Central).Should().Contain("Version=\"12.0.1\"").And.Contain("Version=\"12.0.2\"");
    }

    [Fact]
    public void FailedRestoreCannotBeHiddenByAnExistingAssetsFile()
    {
        fs.AddFile(Project, new MockFileData("""<Project><ItemGroup><PackageReference Include="Cmf.Core.PageObjects" Version="12.0.1" /></ItemGroup></Project>"""));
        fs.AddFile(Assets, new MockFileData("""{"targets":{"net10.0":{"Cmf.Core.PageObjects/12.0.1":{"type":"package"}}},"logs":[{"code":"NU1301"}]}"""));

        Action act = () => Apply((_, _) => 1);

        act.Should().Throw<CliException>().WithMessage("*App.csproj*NU1301*");
    }

    [Fact]
    public void MissingTargetMustNotSilentlyUseNuGetFallback()
    {
        fs.AddFile(Project, new MockFileData("""<Project><ItemGroup><PackageReference Include="Cmf.Core.PageObjects" Version="10.2.16" /></ItemGroup></Project>"""));
        fs.AddFile(Assets, new MockFileData("""{"targets":{"net10.0":{"Cmf.Core.PageObjects/12.0.2":{"type":"package"}}}}"""));

        Action act = () => Apply((_, _) => 0);

        act.Should().Throw<CliException>().WithMessage("*Cmf.Core.PageObjects*12.0.1*");
    }

    [Fact]
    [Trait("TestCategory", "Integration")]
    public void OfflineRestoreRepairsRealDowngradeAndValidatesCentralLockOnRerun()
    {
        IFileSystem files = new FileSystem();
        var root = files.Directory.CreateTempSubdirectory("cmf upgrade ");
        string PathInRoot(string name) => files.Path.Combine(root.FullName, name);
        void AddPackage(string name, string version, string dependencies = "")
        {
            using var archive = new ZipArchive(files.File.Create(PathInRoot($"feed/{name}.{version}.nupkg")), ZipArchiveMode.Create);
            archive.CreateEntry("lib/net10.0/_._");
            using var writer = new StreamWriter(archive.CreateEntry($"{name}.nuspec").Open());
            writer.Write($"""
                <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                  <metadata>
                    <id>{name}</id><version>{version}</version><authors>Test</authors><description>Offline feed</description>
                    {dependencies}
                  </metadata>
                </package>
                """);
        }

        try
        {
            files.Directory.CreateDirectory(PathInRoot("feed"));
            files.File.WriteAllText(PathInRoot("NuGet.Config"), """
                <configuration>
                  <packageSources><clear /><add key="offline" value="./feed" /></packageSources>
                </configuration>
                """);
            AddPackage("MSTest.TestFramework", "2.2.3");
            AddPackage("MSTest.TestFramework", "4.4.1");
            AddPackage("Cmf.Core.PageObjects", "12.0.1", """
                <dependencies>
                  <group targetFramework="net8.0"><dependency id="MSTest.TestFramework" version="9.0.0" /></group>
                  <group targetFramework="net10.0"><dependency id="MSTest.TestFramework" version="4.4.1" /></group>
                </dependencies>
                """);
            var central = PathInRoot("Directory.Packages.props");
            files.File.WriteAllText(central, """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                    <CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Cmf.Core.PageObjects" Version="10.2.16" />
                    <PackageVersion Include="MSTest.TestFramework" Version="2.2.3" />
                  </ItemGroup>
                </Project>
                """);
            var project = files.FileInfo.New(PathInRoot("Test App.csproj"));
            files.File.WriteAllText(project.FullName, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <RestorePackagesPath>$(MSBuildProjectDirectory)/cache</RestorePackagesPath>
                    <NuGetAudit>false</NuGetAudit>
                    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
                    <RestoreLockedMode>true</RestoreLockedMode>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Cmf.Core.PageObjects" />
                    <PackageReference Include="MSTest.TestFramework" />
                  </ItemGroup>
                </Project>
                """);

            var peer = files.FileInfo.New(PathInRoot("peer/Consumer.csproj"));
            peer.Directory.Create();
            files.File.WriteAllText(peer.FullName, files.File.ReadAllText(project.FullName)
                .Replace("""<PackageReference Include="Cmf.Core.PageObjects" />""", ""));
            var dependent = files.FileInfo.New(PathInRoot("dependent/Dependent.csproj"));
            dependent.Directory.Create();
            files.File.WriteAllText(dependent.FullName, files.File.ReadAllText(peer.FullName)
                .Replace("""<PackageReference Include="MSTest.TestFramework" />""",
                    """<ProjectReference Include="../peer/Consumer.csproj" />"""));
            var dependentLock = PathInRoot("dependent/packages.lock.json");
            var peerLock = PathInRoot("peer/packages.lock.json");
            UpgradeDependencies.Apply(root, [peer, dependent], target, frameworkChanges: [peer]);
            files.File.ReadAllText(peerLock).Should().Contain("\"resolved\": \"2.2.3\"");
            files.File.ReadAllText(dependentLock).Should().Contain("\"resolved\": \"2.2.3\"");

            UpgradeDependencies.Apply(root, [peer, dependent, project], target);
            var upgraded = files.File.ReadAllText(central);
            var locked = files.File.ReadAllText(PathInRoot("packages.lock.json"));
            upgraded.Should().Contain("Version=\"12.0.1\"").And.Contain("Version=\"4.4.1\"");
            locked.Should().Contain("\"resolved\": \"4.4.1\"");
            var upgradedPeerLock = files.File.ReadAllText(peerLock);
            upgradedPeerLock.Should().Contain("\"resolved\": \"4.4.1\"");
            var upgradedDependentLock = files.File.ReadAllText(dependentLock);
            upgradedDependentLock.Should().Contain("\"resolved\": \"4.4.1\"");

            UpgradeDependencies.Apply(root, [peer, dependent, project], target);

            files.File.ReadAllText(central).Should().Be(upgraded);
            files.File.ReadAllText(PathInRoot("packages.lock.json")).Should().Be(locked);
            files.File.ReadAllText(peerLock).Should().Be(upgradedPeerLock);
            files.File.ReadAllText(dependentLock).Should().Be(upgradedDependentLock);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
