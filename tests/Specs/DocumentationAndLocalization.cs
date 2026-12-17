using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using Cmf.CLI.Commands;
using Cmf.CLI.Commands.html;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace tests.Specs;

[CollectionDefinition("Temporary CLI project", DisableParallelization = true)]
public class TemporaryProjectCollection { }

[Collection("Temporary CLI project")]
public class DocumentationAndLocalization : IDisposable
{
    private readonly IFileSystem fs = new FileSystem();
    private readonly IDirectoryInfo root;
    private readonly string originalDirectory;
    private readonly ServiceProvider previousServices = ExecutionContext.ServiceProvider;
    private readonly IFileSystem previousFileSystem = ExecutionContext.Instance?.FileSystem;
    private readonly ServiceProvider services;
    private readonly List<string> commands = [];

    public DocumentationAndLocalization()
    {
        var process = new Mock<IProcessStartInfoCLI>();
        process.SetupAllProperties();
        process.SetupGet(p => p.EnvironmentVariables).Returns(new System.Collections.Specialized.StringDictionary());
        process.Setup(p => p.Start()).Callback(() => commands.Add(process.Object.Arguments));
        services = new ServiceCollection()
            .AddSingleton(process.Object)
            .AddSingleton<IDependencyVersionService, DependencyVersionService>()
            .AddSingleton<IProjectConfigService, ProjectConfigService>()
            .BuildServiceProvider();
        originalDirectory = fs.Directory.GetCurrentDirectory();
        root = fs.Directory.CreateTempSubdirectory("cmf-docs-");
        ExecutionContext.ServiceProvider = services;
        fs.Directory.SetCurrentDirectory(root.FullName);
    }

    public void Dispose()
    {
        fs.Directory.SetCurrentDirectory(originalDirectory);
        root.Delete(true);
        ExecutionContext.ServiceProvider = previousServices;
        if (previousFileSystem != null) ExecutionContext.Initialize(previousFileSystem);
        services.Dispose();
    }

    private void Project(string version = "12.0.0", string type = "Root")
    {
        fs.File.WriteAllText(".project-config.json", $$"""
            {"MESVersion":"{{version}}","ProjectName":"Plant","Tenant":"acme"}
            """);
        fs.File.WriteAllText("cmfpackage.json", $$"""
            {"packageId":"Cmf.Custom.Plant","version":"1.0.0","packageType":"{{type}}","baseLocalizationFiles":["locale"]}
            """);
    }

    [Theory]
    [InlineData("plant.intro", "cmf-custom-plant")]
    [InlineData("intro", "acme")]
    public void Documentation_ResolvesModernAndLegacyLinks(string menuId, string prefix)
    {
        Project(type: "Help");
        root.CreateSubdirectory("projects/guide/src");
        root.CreateSubdirectory("projects/guide/assets/pages");
        fs.File.WriteAllText("projects/guide/src/guide.metadata.ts", $"id: '{menuId}'");
        fs.File.WriteAllText("projects/guide/assets/pages_template", "# Contents\n@IndexData@");
        fs.File.WriteAllText("projects/guide/assets/pages/start.md", "# Start here\n## Overview\nRun setup.");
        LayerScaffolding.Invoke(new GenerateBasedOnTemplatesCommand());
        fs.File.ReadAllText("projects/guide/assets/pages.md").Should().Contain($"* [Start here](/{prefix}/pages>start)");

        fs.File.WriteAllText("projects/guide/assets/pages_template", "@TableData@");
        fs.File.WriteAllText("projects/guide/assets/pages/start.md", "# Start here\n## Overview\nRun setup.\n  Verify.\n## Details\nOmitted");
        new GenerateBasedOnTemplatesCommand().Execute(root);
        fs.File.ReadAllText("projects/guide/assets/pages.md").Should()
            .Contain("Run setup.<br/>&nbsp;&nbsp;Verify.").And.NotContain("Omitted");
    }

    [Fact]
    public void ExtractI18n_UsesDedicatedTargetAndDropsInheritedTranslations()
    {
        Project();
        fs.File.WriteAllText("angular.json", """
            {"projects":{"web":{"projectType":"application","architect":{"build":{"configurations":{"i18n-extract":{}}}}}}}
            """);
        fs.File.WriteAllText("view.html", "<h1>Plant</h1>");
        fs.File.WriteAllText("messages.xlf", """
            <xliff xmlns="urn:oasis:names:tc:xliff:document:1.2"><file><body>
              <trans-unit id="local"><context context-type="sourcefile">view.html</context></trans-unit>
              <trans-unit id="inherited"><context context-type="sourcefile">absent.html</context></trans-unit>
            </body></file></xliff>
            """);
        LayerScaffolding.Invoke(new ExtractI18nCommand());
        commands.Should().ContainSingle().Which.Should().Contain("web:build:production,i18n-extract");
        fs.File.ReadAllText("messages.xlf").Should().Contain("local").And.NotContain("inherited");
    }

    [Fact]
    public void Localize_ValidatesInputsBeforeExtractingAndTranslating()
    {
        Project();
        var command = new LocalizeCommand();
        Action missing = () => command.Execute(root);
        missing.Should().Throw<CliException>().WithMessage("*locale*");
        commands.Should().BeEmpty();

        root.CreateSubdirectory("locale");
        LayerScaffolding.Invoke(command);
        commands.Should().HaveCount(2);
        commands[0].Should().Contain("extract-i18n").And.Contain("json");
        commands[1].Should().Contain("localize").And.Contain("locale");
    }

    [Fact]
    public void LinkLbos_BuildsLocalLibrariesAndCleansTemporaryDependencies()
    {
        Project();
        root.CreateSubdirectory("Libs/LBOs/TypeScript/node_modules");
        LayerScaffolding.Invoke(new LinkLBOsCommand());
        commands.Should().HaveCount(2);
        commands[0].Should().Contain("install");
        commands[1].Should().Contain("build");
        fs.Directory.Exists("Libs/LBOs/TypeScript/node_modules").Should().BeFalse();
    }
}
