using Cmf.CLI.Commands;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using Xunit;

namespace tests.Specs;

public class UpgradeWorkflowsTests
{
    private readonly MockFileSystem fs = new();
    private readonly UpgradeReport report = new();
    private const string Master = "/repo/Data/MasterData/1.0.0/controller.json";
    private const string Workflow = "/repo/Data/Flows/Core/setup.json";
    private const string Start = "INFO\tMigrating masterdata file: /tmp/abc/masterdata/controller.json\n";
    private const string Completed = Start + "✓ Migration completed successfully!\n";
    private const string Manifest = "/repo/Data/cmfpackage.json";
    private const string Registry = "https://packages.example.test/npm/";

    public UpgradeWorkflowsTests()
    {
        fs.AddFile(Manifest, new MockFileData("""
            {
              "version": "2.0.0", "packageType":"IoTData",
              "contentToPack": [
                {"contentType":"MasterData","source":"MasterData/$(version)/*"},
                {"contentType":"MasterData","source":"MasterData/1.0.0/*"},
                {"contentType":"AutomationWorkFlows","source":"Flows/*"}
              ]
            }
            """));
    }

    private List<Action> Plan(UpgradeWorkspace workspace, Func<IDirectoryInfo, string, string[], string> capture = null,
        string source = "10.2.16")
    {
        var file = workspace.Stage().Single(f => f.Name == "cmfpackage.json");
        var migrations = new List<Action>();
        new UpgradeWorkflows(fs, capture, report).Plan(migrations, workspace, file, UpgradeTemplates.Read(file),
            NuGetVersion.Parse("12.0.1"), new Uri(Registry), null, NuGetVersion.Parse(source));
        return migrations;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MigratesOnlyReferencedJsonAndUsesPublishedControllerVersion(bool published)
    {
        fs.AddFile(Master, new MockFileData("""
            {
              "<DM>AutomationController": {"1":{"Name":"Example"}},
              "AutomationControllerWorkflow": {"2":{"IsFile":"Yes","Workflow":"mdfile://Core/setup.json"}}
            }
            """));
        fs.AddFile(Workflow, new MockFileData("""{"tasks":[]}"""));
        fs.AddFile("/repo/Data/Flows/Core/other.json", new MockFileData("{}"));
        fs.AddFile("/repo/Data/MasterData/1.0.0/ordinary.json", new MockFileData("{}"));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));

        var steps = Plan(workspace, (work, command, args) =>
        {
            if (command == "npm")
            {
                args.Should().Contain("@criticalmanufacturing/connect-iot-controller");
                return published ? """["12.0.1"]""" : """["12.0.0"]""";
            }
            command.Should().Be("npx");
            args.Should().Contain("@criticalmanufacturing/connect-iot-workflow-migration-tool@12.0.1");
            args.Should().ContainInOrder("--registry", Registry, "./masterdata", "--workflowsFolder", "./workflows", "--version", "12.0.1", "--registry", Registry);
            args.Contains("--controllerVersion").Should().Be(published);
            work.GetFiles("*.json", System.IO.SearchOption.AllDirectories).Select(f => f.Name)
                .Should().BeEquivalentTo(new[] { "controller.json", "setup.json" });
            fs.File.WriteAllText(fs.Path.Combine(work.FullName, "workflows", "Core", "setup.json"), """{"tasks":[{"name":"new"}]}""");
            return Completed;
        });

        steps.Should().ContainSingle();
        steps.Single()();
        fs.File.ReadAllText(Workflow).Should().Be("""{"tasks":[]}""");
        workspace.Publish().Should().Be(1);
        JObject.Parse(fs.File.ReadAllText(Workflow))["tasks"][0]["name"].Value<string>().Should().Be("new");
    }

    [Fact]
    public void MixedCaseManifestResolvesVersionedMasterDataAndWorkflowPaths()
    {
        fs.File.WriteAllText(Manifest, """
            {
              "PackageId":"Cmf.Custom.Data", "PackageType":"Data", "VERSION":"1.0.0",
              "ContentToPack":[
                {"ContentTYPE":"MasterData","Source":"MasterData/1.0.0/*"},
                {"ContentType":"AutomationWorkFlows","SOURCE":"Flows/$(version)/*"}
              ]
            }
            """);
        fs.AddFile(Master, new MockFileData("""
            {"AutomationControllerWorkflow":[{"IsFile":true,"Workflow":"mdfile://Core/setup.json"}]}
            """));
        fs.AddFile("/repo/Data/Flows/1.0.0/Core/setup.json", new MockFileData("{}"));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));

        Plan(workspace).Should().ContainSingle();
    }

    [Fact]
    public void OrdinaryAndStandaloneMasterDataDoNotRunControllerMigration()
    {
        fs.AddFile(Master, new MockFileData("""{"<DM>AutomationWorkflow":[{"Workflow":"standalone.json"}],"AutomationControllerWorkflow":[]}"""));
        fs.AddFile("/repo/Data/MasterData/1.0.0/other.json", new MockFileData("""{"Materials":[]}"""));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));

        Plan(workspace).Should().BeEmpty();
        report.ReviewItems.Should().ContainSingle().Which.Code.Should().Be("IOT_STANDALONE");
        report.Blocked.Should().BeFalse();
    }

    [Fact]
    public void SameTargetReportFindsStandaloneWithoutResolvingControllersOrRegistry()
    {
        fs.AddFile(Master, new MockFileData("""
            {
              "<DM>AutomationWorkflow":[{"Workflow":"standalone.json"}],
              "AutomationControllerWorkflow":[{"IsFile":true,"Workflow":"missing.json"}]
            }
            """));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));
        var file = workspace.Stage().Single(f => f.Name == "cmfpackage.json");
        var migrations = new List<Action>();
        var version = NuGetVersion.Parse("12.0.1");

        new UpgradeWorkflows(fs, report: report).Plan(migrations, workspace, file, UpgradeTemplates.Read(file),
            version, null, null, version);

        migrations.Should().BeEmpty();
        var item = report.ReviewItems.Should().ContainSingle().Which;
        item.Code.Should().Be("IOT_STANDALONE");
        item.Path.Replace('\\', '/').Should().Be("Data/MasterData/1.0.0/controller.json");
        report.Blocked.Should().BeFalse();
        workspace.Publish().Should().Be(0);
    }

    [Theory]
    [InlineData("../outside.json")]
    [InlineData("missing.json")]
    [InlineData("mdfile://../../escape.json")]
    public void RejectsUnresolvedOrEscapingControllerInputs(string relative)
    {
        fs.AddFile(Master, new MockFileData($$"""
            {"AutomationControllerWorkflow":[{"IsFile":true,"Workflow":"{{relative}}"}]}
            """));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));

        Action act = () => Plan(workspace);

        act.Should().Throw<CliException>().WithMessage("*controller.json*");
        report.ReviewItems.Should().BeEmpty();
        report.Blocked.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData(Start + "Migration script execution failed. Migration completed successfully")]
    [InlineData(Start + "No metadata found for task 'setup' in package 'core'\n✓ Migration completed successfully!")]
    [InlineData(Start + "Task 'setup' in package 'core' contains v1 migration scripts\n✓ Migration completed successfully!")]
    public void UnverifiedMigrationCannotPublishPartialResults(string output)
    {
        fs.AddFile(Master, new MockFileData("""{"AutomationControllerWorkflow":[{"IsFile":"No","Workflow":"{}"}]}"""));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));
        var migration = Plan(workspace, (work, command, _) =>
        {
            if (command == "npm")
                return "[]";
            fs.File.WriteAllText(fs.Path.Combine(work.FullName, "masterdata", "controller.json"), "{}");
            return output;
        }).Single();

        var exception = migration.Should().Throw<CliException>().Which;
        exception.Message.Should().Contain("controller.json").And.NotContain(workspace.Root.FullName);
        workspace.Publish().Should().Be(0);
    }

    [Fact]
    public void ReportsOnlyKnownProductTaskIdentifiersAndNeverCopiesFreeText()
    {
        fs.AddFile(Master, new MockFileData("""{"AutomationControllerWorkflow":[{"Workflow":"{}"}]}"""));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));
        var output = Start +
            "WARN\tNo metadata found for task 'equipmentSetup' in package '@criticalmanufacturing/connect-iot-controller-engine-core-tasks'\n" +
            "WARN\tTask 'send_2' in package 'core' contains v1 migration scripts\n" +
            "WARN\tNo metadata found for task 'https://private.invalid/?key=example' in package 'core'\n" +
            "✓ Migration completed successfully!";
        var migrate = Plan(workspace, (_, command, _) => command == "npm" ? "[]" : output).Single();

        migrate.Should().Throw<CliException>();

        report.Blocked.Should().BeTrue();
        report.ReviewItems.Select(item => (item.Code, item.Subject)).Should().BeEquivalentTo(new[]
        {
            ("IOT_MISSING_TASK_METADATA", "equipmentSetup"),
            ("IOT_UNSUPPORTED_SCRIPT", "send_2"),
            ("IOT_MISSING_TASK_METADATA", (string)null)
        });
        foreach (var item in report.ReviewItems)
            item.Path.Replace('\\', '/').Should().Be("Data/MasterData/1.0.0/controller.json");
        workspace.Publish().Should().Be(0);
    }

    [Fact]
    public void DiagnosticAfterSuccessDoesNotIncriminateTheLastFile()
    {
        fs.AddFile(Master, new MockFileData("""{"AutomationControllerWorkflow":[{"Workflow":"{}"}]}"""));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));
        var output = Completed + "No metadata found for task 'example' in package 'core'";
        var migrate = Plan(workspace, (_, command, _) => command == "npm" ? "[]" : output).Single();

        migrate.Should().Throw<CliException>();
        report.ReviewItems.Should().ContainSingle().Which.Path.Should().Be("Data/MasterData/1.0.0");
    }

    [Fact]
    public void RepeatedSuccessForOneFileCannotHideSkippedController()
    {
        const string data = """{"AutomationControllerWorkflow":[{"Workflow":"{}"}]}""";
        fs.AddFile(Master, new MockFileData(data));
        fs.AddFile("/repo/Data/MasterData/1.0.0/second.json", new MockFileData(data));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));

        var migrate = Plan(workspace, (_, command, _) => command == "npm" ? "[]" :
            Completed + Completed + Start.Replace("controller.json", "second.json")).Single();

        migrate.Should().Throw<CliException>().WithMessage("*second.json*");
        report.Blocked.Should().BeFalse();
        report.ReviewItems.Should().BeEmpty();
        workspace.Publish().Should().Be(0);
    }

    [Theory]
    [InlineData("10.2.16", """["connect-iot-controller-engine-core-tasks"]""", true)]
    [InlineData("11.1.0", "\"[\\\"@criticalmanufacturing/connect-iot-controller-engine-mes-tasks\\\"]\"", true)]
    [InlineData("11.1.0", """["connect-iot-controller-engine-custom-utilities-tasks"]""", false)]
    [InlineData("12.0.0", """["connect-iot-controller-engine-core-tasks"]""", false)]
    public void RejectsOnlyRemovedBundledPackagesWhenCrossingTheRemoval(string source, string packages, bool blocked)
    {
        fs.AddFile(Master, new MockFileData($$"""
            {"<DM>AutomationController":[{"TasksPackages":{{packages}} }],"AutomationControllerWorkflow":[{"Workflow":"{}"}]}
            """));
        using var workspace = new UpgradeWorkspace(fs.DirectoryInfo.New("/repo"));
        var migrate = Plan(workspace, (_, command, _) => command == "npm" ? "[]" : Completed, source).Single();

        if (blocked)
        {
            migrate.Should().Throw<CliException>().WithMessage("*controller.json*");
            report.ReviewItems.Should().ContainSingle().Which.Code.Should().Be("IOT_BUNDLED_TASKS");
        }
        else
            migrate.Should().NotThrow();
        report.Blocked.Should().Be(blocked);
        workspace.Publish().Should().Be(0);
    }
}
