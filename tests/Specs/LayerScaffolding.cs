using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using Cmf.CLI.Builders;
using Cmf.CLI.Commands.New;
using Cmf.CLI.Commands.New.IoT;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json.Linq;
using Spectre.Console;
using Xunit;

namespace tests.Specs;

public class LayerScaffolding : IDisposable
{
    private readonly MockFileSystem fs = new();
    private readonly Mock<IProcessStartInfoCLI> process = new();
    private readonly List<string> commands = [];
    private readonly ServiceProvider previousServices = ExecutionContext.ServiceProvider;
    private readonly IFileSystem previousFileSystem = ExecutionContext.Instance?.FileSystem;
    private readonly IAnsiConsole previousConsole = AnsiConsole.Console;
    private readonly Spectre.Console.Testing.TestConsole console = new();
    private readonly ServiceProvider services;
    private IDirectoryInfo Root => fs.DirectoryInfo.New("/repo");

    public LayerScaffolding()
    {
        process.SetupAllProperties();
        process.Setup(p => p.Start()).Callback(() => commands.Add(process.Object.Arguments));
        services = new ServiceCollection()
            .AddSingleton(process.Object)
            .AddSingleton<IProjectConfigService, ProjectConfigService>()
            .AddSingleton<IVersionService>(new VersionService("cmf-layer-tests"))
            .AddSingleton<IDependencyVersionService, DependencyVersionService>()
            .BuildServiceProvider();
        ExecutionContext.ServiceProvider = services;
        console.Profile.Capabilities.Interactive = true;
        AnsiConsole.Console = console;
    }

    private void Initialize(string version = "12.0.0", string repository = "Customization")
    {
        fs.AddFile("/repo/.project-config.json", new MockFileData($$"""
            {
                "MESVersion": "{{version}}", "RepositoryType": "{{repository}}",
                "Tenant": "acme", "ProjectName": "Plant", "NGXSchematicsVersion": "1.3.7",
                "NPMRegistry": "https://registry.example/"
            }
            """));
        fs.AddFile("/repo/cmfpackage.json", new MockFileData("""
            {"packageId":"Cmf.Custom","packageType":"Root","version":"1.0.0","dependencies":[]}
            """));
        if (repository == "App")
        {
            fs.AddFile("/repo/cmfapp.json", new MockFileData("""
                {"id":"plant","licensedApplication":"PlantLicense"}
                """));
        }
        fs.Directory.SetCurrentDirectory("/repo");
        IoTNodeTypings.CopyTemplates(fs);
        ExecutionContext.Initialize(fs);
    }

    public void Dispose()
    {
        AnsiConsole.Console = previousConsole;
        ExecutionContext.ServiceProvider = previousServices;
        if (previousFileSystem != null)
        {
            ExecutionContext.Initialize(previousFileSystem);
        }
        services.Dispose();
    }

    internal static void Invoke(Cmf.CLI.Core.Commands.BaseCommand handler, params string[] args)
    {
        var command = new System.CommandLine.Command("test");
        handler.Configure(command);
        var parsed = command.Parse(args);
        parsed.Errors.Should().BeEmpty();
        parsed.Invoke().Should().Be(0);
    }

    private JObject Json(string path) => JObject.Parse(fs.File.ReadAllText(path));

    [Theory]
    [InlineData("10.2.7", false)]
    [InlineData("11.0.0", false)]
    [InlineData("10.2.7", true)]
    public void IoT_CreatesBothPackagesAndLinksOnlyAngularProjects(string version, bool angular)
    {
        Initialize(version);
        fs.AddDirectory("/repo/Cmf.Custom.HTML");
        Invoke(new IoTCommand(fs), "--version", "1.2.3", "--htmlPackageLocation", "/repo/Cmf.Custom.HTML",
            "--isAngularPackage", angular.ToString());

        var manifest = Json("/repo/Cmf.Custom.IoT/Cmf.Custom.IoT.Packages/cmfpackage.json");
        manifest["packageType"].Value<string>().Should().Be("IoT");
        Json("/repo/Cmf.Custom.IoT/Cmf.Custom.IoT.Data/cmfpackage.json")["packageType"].Value<string>().Should().Be("IoTData");
        if (angular)
        {
            manifest["relatedPackages"][0]["path"].Value<string>().Should().Be("../../Cmf.Custom.HTML");
            commands.Should().Contain(c => c.Contains("ngx-iot-schematics"));
        }
        else
        {
            commands.Should().NotContain(c => c.Contains("ngx-iot-schematics"));
        }
    }

    [Fact]
    public void BusinessAndData_LinkActionsProjectToApplicationSolution()
    {
        Initialize("11.0.0", "App");
        Invoke(new BusinessCommand(fs));
        var business = fs.DirectoryInfo.New("/repo/Cmf.Custom.Business");
        fs.File.ReadAllText("Cmf.Custom.Business/ApplicationVersion/Version.csproj").Should().Contain("PlantLicense");
        Invoke(new DataCommand(fs), "--businessPackage", business.FullName);

        commands.Should().Contain(c => c.Contains("Business.sln") && c.Contains("Cmf.Custom.acme.Actions.csproj"));
        var related = Json("Cmf.Custom.Data/cmfpackage.json")["relatedPackages"][0];
        related["path"].Value<string>().Should().Be("../Cmf.Custom.Business");
        related["preBuild"].Value<bool>().Should().BeTrue();
    }

    [Fact]
    public void Feature_ScopesBusinessLayerAndPreventsMixedRootLayers()
    {
        Initialize();
        Invoke(new FeatureCommand(fs), "Cmf.Custom.Packing");
        var feature = fs.DirectoryInfo.New("/repo/Features/Cmf.Custom.Packing");
        new BusinessCommand(fs).Execute(feature, "2.0.0", false);
        Json("Features/Cmf.Custom.Packing/Cmf.Custom.Packing.Business/cmfpackage.json")["version"]
            .Value<string>().Should().Be("2.0.0");
        Action mixed = () => new BusinessCommand(fs).Execute(Root, "2.0.0", false);
        mixed.Should().Throw<CliException>().WithMessage("*features already exist*");
    }

    [Theory]
    [InlineData("10.2.7")]
    [InlineData("11.1.0")]
    [InlineData("12.0.0")]
    public void Help_OnlyLegacyTemplatesNeedTheAngularLibrary(string version)
    {
        Initialize(version);
        Invoke(new HelpCommand(fs));
        Json("Cmf.Custom.Help/cmfpackage.json")["packageType"].Value<string>().Should().Be("Help");
        if (version == "12.0.0")
        {
            commands.Should().BeEmpty();
        }
        else
        {
            commands.Should().Contain(c => c.Contains("generate") && c.Contains("library"));
            Json("Cmf.Custom.Help/angular.json").ToString().Should().Contain("projects/cmf-docs-area-cmf-custom-help/assets");
        }
    }

    [Theory]
    [InlineData("11.1.0", "null", "*package.json*")]
    [InlineData("12.0.0", """{"devDependencies":{},"scripts":{}}""", "*Angular serve configuration*")]
    public void Html_RejectsMalformedSchematicOutput(string version, string packageJson, string message)
    {
        Initialize(version, "App");
        process.Setup(p => p.Start()).Callback(() =>
        {
            if (!process.Object.Arguments.Contains("ngx-schematics")) return;
            fs.AddFile("Cmf.Custom.HTML/package.json", new MockFileData(packageJson));
            fs.AddFile("Cmf.Custom.HTML/angular.json", new MockFileData("{}"));
        });
        Action create = () => new HTMLCommand(fs).Execute(Root, "1.0.0");

        create.Should().Throw<CliException>().WithMessage(message);
    }

    [Fact]
    public void Deployment_ReplacesAppTokensAndToleratesMissingApplications()
    {
        Initialize("12.0.0", "App");
        fs.AddFile("dist/web/assets/config.json", new MockFileData("""
            {
                "host":{"name":"local","enableSsl":false,"address":"localhost","port":80,"other":"keep"},
                "lboGenerator":{"urlSuffix":"old"},"version":"previous","environmentName":"dev","defaultDomain":"local"
            }
            """));
        fs.AddFile("dist/web/index.html", new MockFileData("<title>MES</title>"));
        fs.AddFile("dist/web/ngsw.json", new MockFileData("""{"index":"$(APPLICATION_BASE_HREF)/index.html"}"""));
        var package = CmfPackage.Load(fs.FileInfo.New("cmfpackage.json"), fileSystem: fs);
        var command = new NgBuildFileTokenReplacerCommand(fs, ["missing", "web"], package);
        command.Exec();

        fs.File.ReadAllText("dist/web/assets/config.json").Should()
            .Contain("$(TENANT_NAME)").And.Contain("$(APPLICATION_PUBLIC_HTTP_TLS_ENABLED)")
            .And.Contain("$(APPLICATION_PUBLIC_HTTP_ADDRESS)").And.Contain("$(APPLICATION_PUBLIC_HTTP_PORT)")
            .And.Contain("$(APPLICATION_BASE_HREF)lbogenerator").And.Contain("12.0.0").And.Contain("keep");
        fs.File.ReadAllText("dist/web/index.html").Should().Be("<title>Plant</title>");
        Json("dist/web/ngsw.json")["index"].Value<string>().Should().Be("$(APPLICATION_BASE_HREF)index.html");
    }

    [Fact]
    public void Converter_ExportsTypedParametersAndGeneratedTemplate()
    {
        Initialize();
        fs.AddDirectory("templates");
        fs.AddDirectory("src");
        console.Input.PushTextWithEnter("formatReading");
        console.Input.PushTextWithEnter("Format Reading");
        Select((int)DataTypeInputOutput.Decimal);
        Select((int)DataTypeInputOutput.String);
        console.Input.PushTextWithEnter("y");
        console.Input.PushTextWithEnter("precision");
        Select((int)IoTValueType.Integer);
        console.Input.PushTextWithEnter("y");
        console.Input.PushTextWithEnter("units");
        Select((int)IoTValueType.Enum);
        console.Input.PushTextWithEnter("n");

        Invoke(new GenerateConverterCommand(fs), Root.FullName);

        var converter = Json("templates/converter_formatReading.json")["converters"][0];
        converter["parameters"]["precision"].Value<string>().Should().Be("Integer");
        converter["parameters"]["units"]["dataType"].Value<string>().Should().Be("Enum");
        fs.File.ReadAllText("src/index.ts").Should().Contain("export { FormatReadingConverter }");
    }

    [Fact]
    public void Plugin_UsesScopedNameAndExecutablePrefix()
    {
        Initialize();
        Invoke(new Cmf.CLI.Commands.NewPluginCommand(fs), @"\@acme/cli-plant", "plant", "Plant commands");
        var package = Json("cmf-plant/npm/package.json");
        package["name"].Value<string>().Should().Be("@acme/cli-plant");
        package["bin"]["cmf-plant"].Value<string>().Should().Be("./run.js");
    }

    [Fact]
    public void IoTBump_UpdatesOwnedManifestsAndLeavesDependenciesUntouched()
    {
        Initialize();
        fs.AddFile("IoT/cmfpackage.json", new MockFileData("""
            {"packageId":"Cmf.Custom.IoT.Packages","version":"1.0.0","packageType":"IoT"}
            """));
        foreach (var path in new[] { "IoT/src/driver", "IoT/node_modules/vendor" })
        {
            fs.AddFile($"{path}/package.json", new MockFileData("""{"version":"1.0.0"}"""));
            fs.AddFile($"{path}/metadata.ts", new MockFileData("export const meta = { version: '1.0.0' };"));
        }
        var package = CmfPackage.Load(fs.FileInfo.New("IoT/cmfpackage.json"), fileSystem: fs);
        new Cmf.CLI.Handlers.IoTPackageTypeHandler(package).Bump("1.2.3", null);

        Json("IoT/src/driver/package.json")["version"].Value<string>().Should().Be("1.2.3");
        fs.File.ReadAllText("IoT/src/driver/metadata.ts").Should().Contain("1.2.3");
        Json("IoT/node_modules/vendor/package.json")["version"].Value<string>().Should().Be("1.0.0");
        fs.File.ReadAllText("IoT/node_modules/vendor/metadata.ts").Should().Contain("1.0.0");
    }

    [Fact]
    public void IoTLink_LinksEachBuiltLibraryToTheAngularProject()
    {
        Initialize();
        fs.AddFile("IoT/cmfpackage.json", new MockFileData("""
            {"packageId":"Cmf.Custom.IoT.Packages","version":"1.0.0","packageType":"IoT",
             "relatedPackages":[{"path":"../Web"}]}
            """));
        fs.AddFile("Web/cmfpackage.json", new MockFileData("""
            {"packageId":"Cmf.Custom.HTML","version":"1.0.0","packageType":"HTML"}
            """));
        fs.AddFile("Web/angular.json", new MockFileData("{}"));
        fs.AddDirectory("IoT/dist/driver");
        fs.AddDirectory("IoT/dist/tasks");

        Invoke(new IoTLibCommand(fs), "IoT");

        commands.Should().HaveCount(2);
        commands.Should().Contain(c => c.Contains("link") && c.Contains("driver"));
        commands.Should().Contain(c => c.Contains("link") && c.Contains("tasks"));
        process.Object.WorkingDirectory.Should().Be(fs.Path.GetFullPath("Web"));
    }

    private void Select(int index)
    {
        for (var i = 0; i < index; i++) console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
    }

    [Fact]
    public void Task_OnlyExportsTheFinalSetOfInputsOutputsAndSettings()
    {
        Initialize();
        fs.AddFile("package.json", new MockFileData("""
            {"criticalManufacturing":{"tasksLibrary":{"dependsOnProtocol":[],"dependsOnScope":[]}}}
            """));
        fs.AddDirectory("templates");
        fs.AddDirectory("src");
        void Enter(string value = "") => console.Input.PushTextWithEnter(value);
        void ChangeFirst(Choices action)
        {
            Select((int)action);
            Select(0);
        }

        Enter("sample");
        Enter("Sample");
        Enter(); // Default icon
        Enter("y"); // Protocol task
        Enter("n"); // Requires a driver
        Select((int)Lifecycle.Experimental);
        Enter("Preview");
        Select(0); // Default task base

        Select((int)Choices.Add);
        Enter("debug");
        Enter("Debug");
        Select((int)DataTypeInputOutput.Boolean);
        Enter("true");
        ChangeFirst(Choices.Remove);
        Select((int)Choices.Done);

        Select((int)Choices.Add);
        Enter("trace");
        Enter("Trace");
        Select((int)DataTypeInputOutput.String);
        ChangeFirst(Choices.Remove);
        Select((int)Choices.Done);

        void Setting(string name, string value)
        {
            Enter("General/Sensor");
            Enter(name);
            Enter("Rate");
            Enter(name);
            Select((int)DataTypeSetting.Integer);
            Enter(value);
            Enter("Polling rate");
        }

        Select((int)Choices.Add);
        Setting("obsolete", "1");
        ChangeFirst(Choices.Edit);
        Setting("obsolete", "5");
        ChangeFirst(Choices.Remove);
        Select((int)Choices.Add);
        Setting("rate", "10");
        Select((int)Choices.Done);

        Invoke(new GenerateTaskCommand(fs), Root.FullName);

        var task = Json("templates/task_sample.json")["tasks"][0];
        task["inputs"]["debug"].Should().BeNull();
        task["outputs"]["trace"].Should().BeNull();
        task["lifecycleMessage"].Value<string>().Should().Be("Preview");
        var settings = task["settings"]["General"]["Sensor"];
        settings.Should().HaveCount(1);
        settings[0]["defaultValue"].Value<int>().Should().Be(10);
    }

    [Fact]
    public void Migration_ExpandsVersionAndInvokesToolPerMasterDataFolder()
    {
        Initialize();
        fs.AddFile("IoT/cmfpackage.json", new MockFileData("""
            {
              "packageId":"Cmf.Custom.IoT.Data","version":"1.0.0","packageType":"IoTData",
              "contentToPack":[
                {"source":"MasterData/$(version)/*","target":"MasterData","contentType":"MasterData"},
                {"source":"Additional/*","target":"MasterData","contentType":"MasterData"},
                {"source":"Flows/*","target":"AutomationWorkFlows","contentType":"AutomationWorkFlows"}
              ]
            }
            """));
        var package = CmfPackage.Load(fs.FileInfo.New("IoT/cmfpackage.json"), fileSystem: fs);
        UpgradeBaseUtilities.UpdateIoTMasterdataFiles(fs, package, "12.0.0", "migration.json");

        commands.Should().HaveCount(2);
        commands[0].Should().Contain(fs.Path.Combine("MasterData", "1.0.0"));
        commands[1].Should().Contain("Additional");
        foreach (var command in commands)
        {
            command.Should().Contain("connect-iot-workflow-migration-tool").And.Contain("Flows")
                .And.Contain("migration.json").And.Contain("https://registry.example/").And.Contain("12.0.0");
        }
    }

    [Fact]
    public void DependencyTree_IncludesNestedPackagesAndReportsMissingVersions()
    {
        Initialize();
        CmfPackage Load(string id)
        {
            fs.AddFile($"{id}/cmfpackage.json", new MockFileData($$"""
                {"packageId":"{{id}}","version":"1.0.0","packageType":"Root","dependencies":[]}
                """));
            return CmfPackage.Load(fs.FileInfo.New($"{id}/cmfpackage.json"), fileSystem: fs);
        }
        var root = Load("Plant");
        var feature = Load("Packing");
        root.Dependencies.Add(new Dependency("Packing", "1.0.0") { CmfPackage = feature });
        root.Dependencies.Add(new Dependency("Audit", "1.1.0") { Mandatory = false });
        feature.Dependencies.Add(new Dependency("Labels", "1.0.0") { CmfPackage = Load("Labels") });
        feature.Dependencies.Add(new Dependency("Printer", "2.0.0") { Mandatory = true });

        console.Write(GenericUtilities.BuildTree(root));

        console.Output.Should().Contain("Plant@1.0.0").And.Contain("Packing@1.0.0")
            .And.Contain("Labels@1.0.0").And.Contain("MISSING Printer@2.0.0").And.Contain("MISSING Audit@1.1.0");
    }
}
