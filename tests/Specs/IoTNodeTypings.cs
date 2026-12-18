using Cmf.CLI.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using Cmf.CLI.Commands.New.IoT;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Spectre.Console;
using Spectre.Console.Testing;
using Xunit;

namespace tests.Specs;

public class IoTNodeTypings
{
    [Theory]
    [InlineData("driver", "10.2.7", "18")]
    [InlineData("driver", "11.0.0", "20")]
    [InlineData("driver", "12.0.0", "24")]
    [InlineData("driver-dotnet", "11.0.0", "20")]
    [InlineData("driver-dotnet", "12.0.0", "24")]
    [InlineData("driver-dotnet-framework", "11.0.0", "20")]
    [InlineData("driver-dotnet-framework", "12.0.0", "24")]
    [InlineData("taskLibrary", "10.2.7", "18", "2.29.4", "6.0.1")]
    [InlineData("taskLibrary", "11.0.0", "20", "2.29.4", "6.0.2")]
    [InlineData("taskLibrary", "12.0.1", "24", "2.30.1", "6.0.2")]
    [InlineData("businessScenario", "11.1.0", "20")]
    [InlineData("businessScenario", "12.0.0", "24")]
    public void Generate_MatchesDependenciesToProjectRuntime(string generator, string mesVersion,
        string nodeMajor, string moment = null, string inversify = null)
    {
        WithIoTProject(mesVersion, (fileSystem, console) =>
        {
            for (var i = 0; i < 5; i++)
            {
                console.Input.PushTextWithEnter("");
            }
            if (generator == "taskLibrary")
            {
                console.Input.PushTextWithEnter(" ");
            }
            for (var i = 0; i < 8; i++)
            {
                console.Input.PushTextWithEnter("");
            }

            var directory = fileSystem.DirectoryInfo.New("/repo/IoT");
            switch (generator)
            {
                case "driver": new GenerateDriverCommand(fileSystem).Execute(directory); break;
                case "driver-dotnet": new GenerateDotnetDriverCommand(fileSystem).Execute(directory); break;
                case "driver-dotnet-framework": new GenerateDotnetFrameworkDriverCommand(fileSystem).Execute(directory); break;
                case "taskLibrary": new GenerateTaskLibraryCommand(fileSystem).Execute(directory); break;
                case "businessScenario": new GenerateBusinessScenarioCommand(fileSystem).Execute(directory); break;
                default: throw new ArgumentOutOfRangeException(nameof(generator));
            }

            var packages = fileSystem.Directory.GetFiles("/repo/IoT/src", "package.json", SearchOption.AllDirectories)
                .Select(path => JObject.Parse(fileSystem.File.ReadAllText(path)))
                .Where(package => package["devDependencies"]?["@types/node"] != null);
            var package = packages.Should().ContainSingle().Subject;
            package["devDependencies"]["@types/node"].Value<string>().Should().Be($"^{nodeMajor}.0.0");
            if (generator == "taskLibrary")
            {
                package["dependencies"]["moment"].Value<string>().Should().Be(moment);
                package["dependencies"]["inversify"].Value<string>().Should().Be(inversify);
                foreach (var script in new[] { "test", "test:cover", "watch" })
                {
                    package["scripts"][script].Value<string>().Should().Contain("\"test/**/*.test.js\"",
                        "Mocha must expand the recursive pattern so Linux shells do not skip nested task tests");
                }
            }
        });
    }

    [Fact]
    public void GenerateTask_WritesTypedParametersAndExportsTask()
    {
        WithIoTProject("12.0.0", (fileSystem, console) =>
        {
            fileSystem.AddFile("/repo/IoT/package.json", new MockFileData("""
                { "criticalManufacturing": { "tasksLibrary": { "dependsOnProtocol": [], "dependsOnScope": [] } } }
                """));
            fileSystem.AddDirectory("/repo/IoT/templates");
            fileSystem.AddFile("/repo/IoT/src/index.ts", new MockFileData("// Existing tasks\n"));

            void Enter(string text = "") => console.Input.PushTextWithEnter(text);
            void Select(int index)
            {
                for (var i = 0; i < index; i++)
                {
                    console.Input.PushKey(ConsoleKey.DownArrow);
                }
                console.Input.PushKey(ConsoleKey.Enter);
            }

            Enter("readSensor");
            Enter("Read Sensor");
            Enter(); // Default icon
            Enter(); // Standalone task
            Select((int)Lifecycle.Productive);
            Select(0); // TaskBase

            Select((int)Choices.Add);
            Enter("attempts");
            Enter("Attempts");
            Select((int)DataTypeInputOutput.Integer);
            Enter("3");
            Select((int)Choices.Done);

            Select((int)Choices.Add);
            Enter("reading");
            Enter("Reading");
            Select((int)DataTypeInputOutput.Decimal);
            Select((int)Choices.Done);

            Select((int)Choices.Add);
            Enter("General/Sensor");
            Enter("units");
            Enter("Units");
            Enter("units");
            Select((int)DataTypeSetting.String);
            Enter("Celsius");
            Enter("Temperature units");
            Select((int)Choices.Done);

            new GenerateTaskCommand(fileSystem).Execute(fileSystem.DirectoryInfo.New("/repo/IoT"));

            var template = JObject.Parse(fileSystem.File.ReadAllText("/repo/IoT/templates/task_readSensor.json"));
            var task = template["tasks"].Single();
            task["displayName"].Value<string>().Should().Be("Read Sensor");
            task["inputs"]["attempts"]["defaultValue"].Value<int>().Should().Be(3);
            task["outputs"]["reading"]["dataType"].Value<string>().Should().Be("Decimal");
            task["settings"]["General"]["Sensor"].Single()["defaultValue"].Value<string>().Should().Be("Celsius");
            fileSystem.File.ReadAllText("/repo/IoT/src/index.ts").Should()
                .StartWith("// Existing tasks").And.Contain("export { ReadSensorTask }");
            fileSystem.File.ReadAllText("/repo/IoT/src/tasks/readSensor/readSensor.task.ts").Should()
                .Contain("public attempts: number = 3;").And.Contain("public reading: Task.Output<number>");
        });
    }

    internal static void CopyTemplates(MockFileSystem fileSystem)
    {
        IFileSystem physicalFileSystem = new FileSystem();
        var templateFeed = physicalFileSystem.Path.Join(AppContext.BaseDirectory, "resources", "template_feed");
        foreach (var template in physicalFileSystem.Directory.EnumerateFiles(templateFeed, "*", SearchOption.AllDirectories))
        {
            fileSystem.AddFile(template, new MockFileData(physicalFileSystem.File.ReadAllBytes(template)));
        }
    }

    private static void WithIoTProject(string mesVersion, Action<MockFileSystem, Spectre.Console.Testing.TestConsole> run)
    {
        var fileSystem = new MockFileSystem(new Dictionary<string, MockFileData>
        {
            ["/repo/.project-config.json"] = new($$"""
                { "MESVersion": "{{mesVersion}}", "NPMRegistry": "https://registry.example/" }
                """),
            ["/repo/IoT/cmfpackage.json"] = new("""
                { "packageId": "Cmf.Custom.IoT.Packages", "version": "1.0.0", "packageType": "IoT" }
                """)
        }, "/repo/IoT");
        CopyTemplates(fileSystem);

        using var services = new ServiceCollection()
            .AddSingleton<IProjectConfigService, ProjectConfigService>()
            .AddSingleton<IVersionService>(new VersionService("cmf-node-typings-tests"))
            .AddSingleton<IDependencyVersionService, DependencyVersionService>()
            .BuildServiceProvider();
        var previousServices = ExecutionContext.ServiceProvider;
        var previousFileSystem = ExecutionContext.Instance?.FileSystem;
        var previousConsole = AnsiConsole.Console;
        var console = new Spectre.Console.Testing.TestConsole();
        console.Profile.Capabilities.Interactive = true;
        try
        {
            ExecutionContext.ServiceProvider = services;
            AnsiConsole.Console = console;
            run(fileSystem, console);
        }
        finally
        {
            AnsiConsole.Console = previousConsole;
            ExecutionContext.ServiceProvider = previousServices;
            if (previousFileSystem != null)
            {
                ExecutionContext.Initialize(previousFileSystem);
            }
        }
    }
}
