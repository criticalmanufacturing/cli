using System;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using Cmf.CLI.Commands;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace tests.Specs;

public class UpgradeHelp
{
    private const string Assets = "/legacy/projects/cmf-docs-area-demo-help/assets/";
    private const string Manifest = """{"packageType":"Help","packageId":"Demo.Help","version":"2.3.4","custom":42,"targetLayer":"reference"}""";

    private readonly MockFileSystem fs = new(new Dictionary<string, MockFileData>
    {
        ["/legacy/cmfpackage.json"] = new(Manifest),
        [Assets + "demo-help.index.md"] = new("# Home"),
        [Assets + "demo-help.guide.md"] = new("# Guide"),
        [Assets + "demo-help.guide/demo.help.item.md"] = new("# Item"),
        [Assets + "images/Logo.png"] = new(new byte[] { 0, 255, 18 }),
        [Assets + "__generatedMenuItems.json"] = new("{}"),
        [Assets + "page.md_template"] = new("placeholder")
    });

    private void ConvertWithTemplate()
    {
        IoTNodeTypings.CopyTemplates(fs);
        using var services = new ServiceCollection()
            .AddSingleton<IVersionService>(new VersionService("cmf-help-tests"))
            .BuildServiceProvider();
        var previous = ExecutionContext.ServiceProvider;
        try
        {
            ExecutionContext.ServiceProvider = services;
            LayerScaffolding.Invoke(new UpgradeHelpCommand(fs), "/legacy", "--output", "/new", "--project-name", "Demo");
        }
        finally
        {
            ExecutionContext.ServiceProvider = previous;
        }
    }

    [Fact]
    public void ConvertsPagesAndBinaryAssetsWithoutChangingSource()
    {
        fs.AddFile(Assets + "index.md", new MockFileData("# Home"));
        fs.File.WriteAllText(Assets + "demo-help.guide.md", """
            ---
            title: Guide
            render_macros: true
            ---
            # Guide
            {{placeholder}} [[literal]]
            [Item](/demo-help/demo-help.guide>demo.help.item?query=1#heading)
            ![Logo](images/logo.png "Title")
            <img src="/images/Logo.png">
            <a href="demo-help.index.md">Home</a>
            """);
        ConvertWithTemplate();

        var manifest = JObject.Parse(fs.File.ReadAllText("/new/cmfpackage.json"));
        manifest.Value<string>("targetLayer").Should().Be("project-help");
        manifest.SelectToken("contentToPack[0].source").Value<string>().Should().Be("site/**");
        manifest.Value<string>("packageId").Should().Be("Demo.Help");
        manifest.Value<string>("version").Should().Be("2.3.4");
        manifest.Value<int>("custom").Should().Be(42);
        fs.File.ReadAllText("/legacy/cmfpackage.json").Should().Be(Manifest);
        fs.File.ReadAllText(Assets + "demo-help.guide.md").Should().Contain("render_macros: true");
        fs.File.ReadAllBytes("/new/docs/Demo/images/Logo.png").Should().Equal(0, 255, 18);
        fs.File.ReadAllText("/new/docs/Demo/guide/index.md").Should()
            .Contain("title: Guide").And.Contain("render_macros: false").And.NotContain("render_macros: true")
            .And.Contain(@"\[[literal]]").And.Contain("[Item](item.md?query=1#heading)")
            .And.Contain("![Logo](../images/Logo.png \"Title\")").And.Contain("<img src=\"../images/Logo.png\">")
            .And.Contain("<a href=\"../index.html\">");
        fs.File.Exists("/new/docs/Demo/legacy-index.md").Should().BeFalse();
        fs.File.ReadAllText("/new/docs/Demo/.pages").Should().Contain("- ...");
        fs.AllFiles.Where(p => p.Contains("new")).Should().NotContain(p => p.Contains("__generated") || p.EndsWith("_template"));
    }

    [Fact]
    public void ProtectsAliasesInMermaidAndImageLabelsBeforeMarkdownRendering()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/intro.md"] = "intro.md",
            ["demo/pic.png"] = "pic.png"
        });
        const string input = """
            ```mermaid
            A --> B[["Subroutine"]]
            ```
            ![[Picture]](pic.png)
            \[[already escaped]]
            """;
        var converted = links.Convert(input, "demo/intro.md", "intro.md");
        converted.Should().Contain("B\\[[\"Subroutine\"]]").And.Contain("!\\[[Picture]](pic.png)")
            .And.EndWith(@"\[[already escaped]]");
    }

    [Fact]
    public void SupportsCrossAreaRoutesAndNestedSections()
    {
        fs.AddFile("/legacy/projects/cmf-docs-area-other/assets/other.section.md", new MockFileData("# Other"));
        fs.AddFile("/legacy/projects/cmf-docs-area-other/assets/other.section/topic/page.md", new MockFileData("# Topic"));
        fs.File.WriteAllText(Assets + "demo-help.index.md", "[Other](/other/other.section)");
        ConvertWithTemplate();
        fs.File.ReadAllText("/new/docs/Demo/index.md").Should().Be("[Other](section/index.md)");
    }

    [Fact]
    public void RejectsWrongPackageType()
    {
        fs.File.WriteAllText("/legacy/cmfpackage.json", Manifest.Replace("\"Help\"", "\"Data\""));
        var command = new UpgradeHelpCommand(fs);
        Action run = () => command.Execute("/legacy", "/new", "Demo", false);
        run.Should().Throw<CliException>().WithMessage("*Angular Help*");
    }

    [Fact]
    public void RejectsAssetTraversalAfterRemovingPrefix()
    {
        fs.AddFile(Assets + "demo-help.../other.md", new MockFileData("unsafe"));
        var command = new UpgradeHelpCommand(fs);
        Action run = () => command.Execute("/legacy", "/new", "Demo", false);
        run.Should().Throw<CliException>();
        fs.Directory.Exists("/new").Should().BeFalse();
    }

    [Fact]
    public void PreviewDoesNotWrite()
    {
        var before = fs.AllFiles.ToArray();
        new UpgradeHelpCommand(fs).Execute("/legacy", "/new", "Demo", true);
        fs.AllFiles.Should().BeEquivalentTo(before);
        fs.Directory.Exists("/new").Should().BeFalse();
    }

    [Theory]
    [InlineData("/legacy/new", "Demo")]
    [InlineData("/legacy", "Demo")]
    [InlineData("/new", "..")]
    [InlineData("/new", "a/b")]
    [InlineData("/new", null)]
    public void RejectsUnsafeDestinations(string output, string project)
    {
        var command = new UpgradeHelpCommand(fs);
        Action run = () => command.Execute("/legacy", output, project, false);
        run.Should().Throw<CliException>();
        fs.File.ReadAllText("/legacy/cmfpackage.json").Should().Be(Manifest);
    }

    [Fact]
    public void KeepsDistinctHomeAndSectionIndexesAndTheirLinks()
    {
        fs.AddFile(Assets + "index.md", new MockFileData("# Original home"));
        fs.AddFile(Assets + "demo-help.guide/index.md", new MockFileData("# Original guide"));
        fs.File.WriteAllText(Assets + "demo-help.guide.md", """
            [Home](demo-help.index.md) [Original](index.md)
            [Details](demo-help.guide/index.md)
            """);
        ConvertWithTemplate();

        fs.File.ReadAllText("/new/docs/Demo/index.md").Should().Be("# Home");
        fs.File.ReadAllText("/new/docs/Demo/legacy-index.md").Should().Be("# Original home");
        fs.File.ReadAllText("/new/docs/Demo/guide/legacy-index.md").Should().Be("# Original guide");
        fs.File.ReadAllText("/new/docs/Demo/guide/index.md").Should()
            .Contain("[Home](../index.md) [Original](../legacy-index.md)").And.Contain("[Details](legacy-index.md)");
    }

    [Fact]
    public void ResolvesPackagePrefixForDifferentAreaNameAndSkipsGeneratedMenuRegardlessOfCase()
    {
        const string other = "/legacy/projects/cmf-docs-area-other/assets/";
        fs.AddFile(other + "demo-help.topic.md", new MockFileData("[FAQ](/other/demo-help.faq)"));
        fs.AddFile(other + "__generatedmenuitems.json", new MockFileData("{}"));
        fs.File.WriteAllText(Assets + "demo-help.index.md", "[Other](/other/demo-help.topic)");
        ConvertWithTemplate();
        fs.File.ReadAllText("/new/docs/Demo/index.md").Should().Be("[Other](topic.md)");
        fs.File.ReadAllText("/new/docs/Demo/topic.md").Should().Be("[FAQ](faq/index.md)");
        fs.AllFiles.Where(p => p.Contains("new")).Should().NotContain(p => p.Contains("__generated"));
    }

    [Fact]
    public void ResolvesLocalAssetsBeforeAreaPathsAndUsesPublishedUrlsForRawHtml()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/ops/manual.md"] = "ops/manual.md",
            ["demo/ops/img/pic.png"] = "ops/img/Pic.png",
            ["demo/img/pic.png"] = "img/pic.png",
            ["demo/ops/ref.pdf"] = "ops/ref.pdf",
            ["demo/ops/next.md"] = "ops/next.md",
            ["demo/configuration.md"] = "configuration.md"
        });
        const string source = """
            ![Local](img\pic.png) [PDF](ops/ref.pdf)
            ![Split](
            img/pic.png)
            <img src="img\pic.png?v=2"> <a href="next.md#step">Next</a>
            <a href="/Administration/Configuration">MES</a>
            [Unsafe](../../img/pic.png)
            """;
        links.Convert(source, "demo/ops/manual.md", "ops/manual.md").ReplaceLineEndings("\n").Should()
            .Contain("![Local](img/Pic.png) [PDF](ref.pdf)")
            .And.Contain("![Split](\nimg/Pic.png)")
            .And.Contain("""<img src="../img/Pic.png?v=2"> <a href="../next/index.html#step">Next</a>""")
            .And.Contain("""<a href="/Administration/Configuration">MES</a>""")
            .And.Contain("[Unsafe](../../img/pic.png)");
        links.Unresolved.Should().Be(1);
    }

    [Theory]
    [InlineData("legacy-index.md")]
    [InlineData("guide/index.md")]
    [InlineData("IMAGES/logo.PNG")]
    public void RefusesConflictingTargetsBeforeWriting(string name)
    {
        fs.AddFile(Assets + "index.md", new MockFileData("Original"));
        fs.AddFile(Assets + name, new MockFileData("different"));
        var command = new UpgradeHelpCommand(fs);
        Action run = () => command.Execute("/legacy", "/new", "Demo", false);
        run.Should().Throw<CliException>().WithMessage("*Multiple files*");
        fs.Directory.Exists("/new").Should().BeFalse();
    }

    [Fact]
    public void ExistingDestinationIsPreserved()
    {
        fs.AddFile("/new/custom.md", new MockFileData("keep"));
        var command = new UpgradeHelpCommand(fs);
        Action run = () => command.Execute("/legacy", "/new", "Demo", false);
        run.Should().Throw<CliException>();
        fs.File.ReadAllText("/new/custom.md").Should().Be("keep");
    }

    [Fact]
    public void LeavesExternalUrlsExamplesAndAmbiguousLinksIntact()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/home.md"] = "home.md",
            ["demo/one/note.md"] = "one/note.md",
            ["demo/two/note.md"] = "two/note.md"
        });
        const string input = """
            [Remote](https://example.org/doc) [Mail](mailto:me@example.org) [Anchor](#here)
            [Ambiguous](/note) [Missing](absent.md)
            `[Sample](missing.md)`
            ```md
            ![Sample](missing.png)
            ```
            """;
        links.Convert(input, "demo/home.md", "home.md").Should().Be(input);
        links.Unresolved.Should().Be(2);
    }

    [Fact]
    public void SupportsLegacyRoutesAndProtectsCodeMacros()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/start.md"] = "start.md",
            ["demo/guide/01_intro.md"] = "guide/01_intro.md",
            ["demo/operations-feat/setup.md"] = "operations-feat/setup.md"
        });
        var result = links.Convert("[Intro](/intro) [Setup](/operations>setup)\n`{{sample}}`", "demo/start.md", "start.md");
        result.Should().StartWith("---\nrender_macros: false\n---\n")
            .And.Contain("[Intro](guide/01_intro.md) [Setup](operations-feat/setup.md)").And.Contain("`{{sample}}`");
        links.Unresolved.Should().Be(0);
    }
}
