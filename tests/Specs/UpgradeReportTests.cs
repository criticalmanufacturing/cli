using System;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Cmf.CLI.Commands;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using Xunit;

namespace tests.Specs;

[Collection("Temporary CLI project")]
public sealed class UpgradeReportTests
{
    private const string Config = "/project/.project-config.json";
    private const string Package = "/project/Business/cmfpackage.json";
    private const string Report = "/project-reports/upgrade.json";
    private const string Repeat = "/project-reports/repeat.json";
    private static readonly NuGetVersion Target = NuGetVersion.Parse("12.0.1");
    private readonly MockFileSystem fs = new();
    private readonly UpgradeProject command;

    public UpgradeReportTests()
    {
        fs.AddFile(Config, new MockFileData("""{"MESVersion":"11.2.0","customToken":"secret-marker"}"""));
        fs.AddFile(Package, new MockFileData("""
            {
              "packageId":"Cmf.Custom.Business", "packageType":"Business", "version":"1.0.0",
              "dependencies":[{"id":"Cmf.Environment","version":"11.2.0"}]
            }
            """));
        fs.Directory.SetCurrentDirectory("/project/Business");
        fs.Directory.CreateDirectory("/project-reports");
        command = new UpgradeProject(fs);
    }

    private JObject Read(string path)
    {
        var json = fs.File.ReadAllText(path);
        json.Should().NotContain("secret-marker").And.NotContain("/project/").And.NotContain("cmf-upgrade-");
        var report = JObject.Parse(json);
        Assert.Equal(1, (int)report["schemaVersion"]);
        Assert.False(string.IsNullOrWhiteSpace((string)report["stage"]));
        Assert.IsType<JArray>(report["changedFiles"]);
        Assert.IsType<JArray>(report["reviewItems"]);
        return report;
    }

    [Fact]
    public void RejectsConflictingCasingOfManagedConfigurationKeysBeforePublishing()
    {
        const string input = """{"MESVersion":"11.2.0","mesVersion":"11.2.0"}""";
        fs.File.WriteAllText(Config, input);
        var original = fs.File.ReadAllText(Package);

        Assert.Throws<CliException>(() => command.Execute(Target, null, Report));

        Assert.Equal(input, fs.File.ReadAllText(Config));
        Assert.Equal(original, fs.File.ReadAllText(Package));
        Assert.False((bool)Read(Report)["published"]);
    }

    [Theory]
    [InlineData(false, "net6.0")]
    [InlineData(true, "net8.0")]
    public void RepeatReportsAnOlderFrameworkWithoutRetargetingCustomCode(bool inherited, string framework)
    {
        command.Execute(Target, null, Report);
        const string project = "/project/Business/Custom.csproj";
        var owner = inherited ? "/project/Directory.Build.props" : project;
        var xml = $"<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework></PropertyGroup></Project>";
        fs.AddFile(project, new MockFileData("<Project/>"));
        fs.File.WriteAllText(owner, xml);

        command.Execute(Target, null, Repeat);

        var report = Read(Repeat);
        Assert.Equal("needs_review", (string)report["status"]);
        Assert.Empty(report["changedFiles"]);
        var item = Assert.Single(report["reviewItems"]);
        Assert.Equal("TARGET_FRAMEWORK", (string)item["code"]);
        Assert.Equal("Business/Custom.csproj", (string)item["path"]);
        Assert.Equal(framework, (string)item["subject"]);
        Assert.Equal(xml, fs.File.ReadAllText(owner));
    }

    [Fact]
    public void StaleIoTLockBlocksPublicationAndIdentifiesTheDependency()
    {
        fs.AddFile("/project/IoT/cmfpackage.json", new MockFileData(
            """{"packageId":"Cmf.Custom.IoT","packageType":"IoT","version":"1.0.0"}"""));
        fs.AddFile("/project/IoT/package.json", new MockFileData("""{"dependencies":{"cmf-lbos":"12.0.1"}}"""));
        fs.AddFile("/project/IoT/package-lock.json", new MockFileData("""
            {"lockfileVersion":3,"packages":{
              "":{"dependencies":{"cmf-lbos":"12.0.1"}},
              "node_modules/cmf-lbos":{"version":"12.0.0"}
            }}
            """));
        var original = fs.File.ReadAllText(Config);

        Assert.Throws<CliException>(() => command.Execute(Target, null, Report));

        Assert.Equal(original, fs.File.ReadAllText(Config));
        var report = Read(Report);
        Assert.Equal("needs_review", (string)report["status"]);
        Assert.False((bool)report["published"]);
        var item = Assert.Single(report["reviewItems"]);
        Assert.Equal("NPM_LOCK_MISMATCH", (string)item["code"]);
        Assert.Equal("IoT/package-lock.json", (string)item["path"]);
        Assert.Equal("cmf-lbos", (string)item["subject"]);
    }

    [Fact]
    public void ReportsExactIoTPrereleaseOnUpgradeAndRepeatWithoutChangingRanges()
    {
        fs.AddFile("/project/IoT/cmfpackage.json", new MockFileData(
            """{"packageId":"Cmf.Custom.IoT","packageType":"IoT","version":"1.0.0"}"""));
        const string input = """
            {"dependencies":{
                "@criticalmanufacturing/connect-iot-driver":"11.2.0-20260101.1",
                "cmf-lbos":"^11.2.0-20260101.1"
            }}
            """;
        const string path = "/project/IoT/package.json";
        fs.AddFile(path, new MockFileData(input));

        foreach (var destination in new[] { Report, Repeat })
        {
            command.Execute(Target, null, destination);
            var report = Read(destination);
            Assert.Equal("needs_review", (string)report["status"]);
            Assert.True((bool)report["published"]);
            var item = Assert.Single(report["reviewItems"]);
            Assert.Equal("INDEPENDENT_DEPENDENCY", (string)item["code"]);
            Assert.Equal("@criticalmanufacturing/connect-iot-driver", (string)item["subject"]);
            Assert.Equal(input, fs.File.ReadAllText(path));
        }
    }

    [Fact]
    public void RepeatReportsAnOlderIoTPinWithoutOverwritingIt()
    {
        command.Execute(Target, null, Report);
        fs.AddFile("/project/IoT/cmfpackage.json", new MockFileData(
            """{"packageId":"Cmf.Custom.IoT","packageType":"IoT","version":"1.0.0"}"""));
        fs.AddFile("/project/IoT/package.json", new MockFileData("""{"dependencies":{"cmf-lbos":"11.2.0"}}"""));

        command.Execute(Target, null, Repeat);

        var report = Read(Repeat);
        Assert.Equal("needs_review", (string)report["status"]);
        Assert.Empty(report["changedFiles"]);
        var item = Assert.Single(report["reviewItems"]);
        Assert.Equal("INDEPENDENT_DEPENDENCY", (string)item["code"]);
        Assert.Equal("cmf-lbos", (string)item["subject"]);
    }

    [Fact]
    public void InvalidReviewPathDoesNotReportAnUnpublishedUpgradeAsCompleted()
    {
        var report = UpgradeReport.Create(fs.DirectoryInfo.New("/project"), Target, Report);
        Assert.Throws<CliException>(() => report.Block("IOT_BUNDLED_TASKS", "Data/bad:name.json"));
        report.RecordFailure();

        var result = Read(Report);
        Assert.Equal("failed", (string)result["status"]);
        Assert.False((bool)result["published"]);
        Assert.Empty(result["reviewItems"]);
    }

    [Fact]
    public void ReportsPublishedPathsRelativeToTheProjectAndNoChangesOnRepeat()
    {
        command.Execute(Target, null, Report);
        var first = Read(Report);
        Assert.Equal("11.2.0", (string)first["source"]);
        Assert.Equal("12.0.1", (string)first["target"]);
        Assert.Equal("completed", (string)first["status"]);
        Assert.True((bool)first["published"]);
        first["changedFiles"].Values<string>().Should().BeEquivalentTo(new[] { ".project-config.json", "Business/cmfpackage.json" });
        Assert.Empty(first["reviewItems"]);
        Assert.Contains("12.0.1", fs.File.ReadAllText(Package));

        command.Execute(Target, null, Repeat);
        var repeat = Read(Repeat);
        Assert.Equal("12.0.1", (string)repeat["source"]);
        Assert.Equal("completed", (string)repeat["status"]);
        Assert.True((bool)repeat["published"]);
        Assert.Empty(repeat["changedFiles"]);
        Assert.Empty(repeat["reviewItems"]);
    }

    [Fact]
    public void InvalidSourceVersionDoesNotExposeTheOffendingValueInTheReport()
    {
        fs.File.WriteAllText(Config, """{"MESVersion":"secret-marker"}""");

        Assert.Throws<CliException>(() => command.Execute(Target, null, Report));

        var report = Read(Report);
        Assert.Equal("failed", (string)report["status"]);
        Assert.False((bool)report["published"]);
    }

    [Fact]
    public void DestinationCreatedAfterValidationIsNeverReplaced()
    {
        var report = UpgradeReport.Create(fs.DirectoryInfo.New("/project"), Target, Report);
        fs.AddFile(Report, new MockFileData("concurrent"));

        Assert.Throws<CliException>(() => report.Write([]));
        Assert.Equal("concurrent", fs.File.ReadAllText(Report));
    }

    [Fact]
    public void ConcurrentReportCreationRollsBackPublishedProjectFiles()
    {
        var root = fs.DirectoryInfo.New("/project");
        var report = UpgradeReport.Create(root, Target, Report);
        using var workspace = new UpgradeWorkspace(root);
        workspace.Stage();
        var original = fs.File.ReadAllText(Config);
        fs.File.WriteAllText(fs.Path.Join(workspace.Root.FullName, ".project-config.json"), "{}");
        fs.File.WriteAllText(fs.Path.Join(workspace.Root.FullName, "added.json"), "{}");
        fs.AddFile(Report, new MockFileData("concurrent"));

        Assert.Throws<CliException>(() => workspace.Publish(report));

        Assert.Equal("concurrent", fs.File.ReadAllText(Report));
        Assert.False(fs.File.Exists("/project/added.json"));
        Assert.Equal(original, fs.File.ReadAllText(Config));
    }

    [Fact]
    public void BlockedReportContainsOnlyDistinctIssuesAndNoPlannedChanges()
    {
        var report = UpgradeReport.Create(fs.DirectoryInfo.New("/project"), Target, Report);
        report.Enter("iot");
        report.Block("IOT_MISSING_TASK_METADATA", "Data/Controller.json", "taskName");
        report.Block("IOT_MISSING_TASK_METADATA", "Data/Controller.json", "taskName");
        report.RecordFailure();

        var result = Read(Report);
        Assert.Equal("needs_review", (string)result["status"]);
        Assert.False((bool)result["published"]);
        Assert.Empty(result["changedFiles"]);
        Assert.Equal("iot", (string)result["stage"]);
        Assert.Equal("taskName", (string)Assert.Single(result["reviewItems"])["subject"]);
    }

    [Fact]
    public void DependencyReviewNeverIncludesArbitraryMsBuildText()
    {
        fs.AddFile("/project/Business/Example.csproj", new MockFileData("""
            <Project><ItemGroup><Reference Include="Cmf.Common.X?token=secret-marker" /></ItemGroup></Project>
            """));

        command.Execute(Target, null, Report);

        var item = Assert.Single(Read(Report)["reviewItems"]);
        Assert.Equal("INDEPENDENT_DEPENDENCY", (string)item["code"]);
        Assert.Null((string)item["subject"]);
    }

    [UnixFact]
    public void UnixFilenamesCannotBecomeTraversalPathsInTheReport()
    {
        var report = UpgradeReport.Create(fs.DirectoryInfo.New("/project"), Target, Report);
        Assert.Throws<CliException>(() => report.Write([@"..\outside/cmfpackage.json"]));
        Assert.False(fs.File.Exists(Report));
    }

    [Fact]
    public void DowngradeReportsFailureAndRethrowsWithoutPublishing()
    {
        Assert.Throws<CliException>(() => command.Execute(NuGetVersion.Parse("11.1.0"), null, Report));

        var report = Read(Report);
        Assert.Equal("11.2.0", (string)report["source"]);
        Assert.Equal("11.1.0", (string)report["target"]);
        Assert.Equal("failed", (string)report["status"]);
        Assert.False((bool)report["published"]);
        Assert.Empty(report["changedFiles"]);
        Assert.Contains("11.2.0", fs.File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("../inside.json")]
    [InlineData("/project-reports/../project/Business/inside.json")]
    [InlineData("/missing/upgrade.json")]
    [InlineData(Report)]
    public void InvalidDestinationCannotOverwriteAnExistingFileOrChangeTheProject(string path)
    {
        fs.AddFile(Report, new MockFileData("existing"));
        var config = fs.File.ReadAllText(Config);
        var package = fs.File.ReadAllText(Package);

        Assert.Throws<CliException>(() => command.Execute(Target, null, path));

        Assert.Equal("existing", fs.File.ReadAllText(Report));
        if (path != Report)
            Assert.False(fs.File.Exists(path));
        Assert.Equal(config, fs.File.ReadAllText(Config));
        Assert.Equal(package, fs.File.ReadAllText(Package));
    }

    [Fact]
    public void LegacyHelpRemainsUnderReviewAfterSuccessfulPublicationAndRepeat()
    {
        fs.AddFile("/project/Help/cmfpackage.json", new MockFileData(
            """{"packageId":"Cmf.Custom.Help","packageType":"Help","version":"1.0.0"}"""));
        fs.AddFile("/project/Help/angular.json", new MockFileData("{}"));
        fs.AddFile("/project/Help/package.json", new MockFileData("""{"custom":"secret-marker"}"""));

        foreach (var path in new[] { Report, Repeat })
        {
            command.Execute(Target, null, path);
            var report = Read(path);
            Assert.Equal("needs_review", (string)report["status"]);
            Assert.True((bool)report["published"]);
            var item = Assert.Single(report["reviewItems"]);
            Assert.Equal("LEGACY_HELP", (string)item["code"]);
            Assert.Equal("Help/angular.json", (string)item["path"]);
        }
    }

    [UnixFact]
    public void ExternalDirectoryLinkCannotRedirectTheReportIntoTheProject()
    {
        IFileSystem disk = new FileSystem();
        var temporary = disk.Directory.CreateTempSubdirectory("cmf-report-test-");
        try
        {
            var project = temporary.CreateSubdirectory("project");
            var link = disk.Path.Combine(temporary.FullName, "reports");
            disk.Directory.CreateSymbolicLink(link, project.FullName);
            var path = disk.Path.Combine(link, "upgrade.json");

            Assert.Throws<CliException>(() => UpgradeReport.Create(project, Target, path));
            Assert.False(disk.File.Exists(path));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "Symlink creation may require elevation on Windows."; }
    }
}
