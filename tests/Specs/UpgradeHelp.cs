using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using Cmf.CLI.Commands;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace tests.Specs;

[Collection("Temporary CLI project")]
public class UpgradeHelp
{
    private const string Assets = "/legacy/projects/cmf-docs-area-demo-help/assets/";
    private const string SkipMessage = "This Help package already uses MkDocs. No conversion is required.";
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
    public void ResolvesQualifiedLinksWithinTheRequestedAreaAndSection()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["cmf-docs-area-red/red.index.md"] = "index.md",
            ["cmf-docs-area-red/red.techspec/01_topic.md"] = "techspec/01_topic.md",
            ["cmf-docs-area-red/red.guide/topic.md"] = "guide/topic.md",
            ["cmf-docs-area-blue/blue.lockout.md"] = "lockout.md"
        });
        const string input = """
            [Right](/red/red.techspec>topic) [Other](/blue/blue.lockout)
            [Home](/red/index) [Root](/index)
            [Wrong area](/red/red.lockout) [Wrong section](/red/red.missing>topic)
            [Application](/Billing/lockout)
            """;

        links.Convert(input, "cmf-docs-area-red/red.index.md", "index.md").Should()
            .Contain("[Right](techspec/01_topic.md) [Other](lockout.md)")
            .And.Contain("[Home](index.md) [Root](index.md)")
            .And.Contain("[Wrong area](/red/red.lockout) [Wrong section](/red/red.missing>topic)")
            .And.Contain("[Application](/Billing/lockout)");
        links.Unresolved.Should().Be(3);
    }

    [Fact]
    public void HonorsGeneratedPrefixesAndDoesNotInterpretSectionIdsAsAreaNames()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["cmf-docs-area-main/main.index.md"] = "index.md",
            ["cmf-docs-area-main/main.ops/setup.md"] = "ops/setup.md",
            ["cmf-docs-area-ops/ops.setup.md"] = "setup.md",
            ["cmf-docs-area-main/main.guide/reset-all.md"] = "guide/reset-all.md",
            ["cmf-docs-area-main/main.guide/factory_restart.md"] = "guide/factory_restart.md",
            ["cmf-docs-area-main/main.techspec/tools-feat/start-feat.md"] = "techspec/tools-feat/start-feat.md",
            ["cmf-docs-area-main/main.guide/start.md"] = "guide/start.md"
        }, "Demo.Help", "Demo.Legacy");
        const string input = """
            [Legacy](/Demo.Legacy/ops>setup) [Package](/demo-help/demo-help.ops>setup)
            [Section](/ops>setup) [Area](/ops/setup)
            [Feature](/main/main.techspec>tools>start)
            [Reset](/main/main.guide>reset) [Restart](/main/main.guide>restart)
            """;
        links.Convert(input, "cmf-docs-area-main/main.index.md", "index.md").Should()
            .Contain("[Legacy](ops/setup.md) [Package](ops/setup.md)")
            .And.Contain("[Section](ops/setup.md) [Area](setup.md)")
            .And.Contain("[Feature](techspec/tools-feat/start-feat.md)")
            .And.Contain("[Reset](/main/main.guide>reset) [Restart](/main/main.guide>restart)");
        links.Unresolved.Should().Be(2);
    }

    [Fact]
    public void PrefersExactSourcePathsWhenThePackagePrefixIsAlsoAnArea()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["cmf-docs-area-extra/extra.index.md"] = "index.md",
            ["cmf-docs-area-extra/guide/setup.md"] = "guide/setup.md",
            ["cmf-docs-area-extra/extra.ops/check.md"] = "ops/check.md",
            ["cmf-docs-area-demo-help/demo-help.guide/01_setup.md"] = "guide/01_setup.md",
            ["cmf-docs-area-demo-help/demo-help.ops/start.md"] = "ops/start.md"
        }, "Demo.Help");
        const string input = """
            [Setup](/demo-help/guide>setup) [Check](/demo-help/extra.ops>check)
            [Start](/demo-help/demo-help.ops>start)
            """;
        links.Convert(input, "cmf-docs-area-extra/extra.index.md", "index.md").Should()
            .Contain("[Setup](guide/setup.md) [Check](ops/check.md)")
            .And.Contain("[Start](ops/start.md)");
        links.Unresolved.Should().Be(0);
    }

    [Fact]
    public void ConvertsAlternateMarkdownExtensionsAndOnlyRewritesActualHtmlAttributes()
    {
        fs.AddFile(Assets + "demo-help.guide/more.markdown", new MockFileData("""
            {{macro}}
            <a data-href="info" href="../demo-help.index.md">Home</a>
            <img data-src="preview" src="../images/logo.png">
            """));
        ConvertWithTemplate();
        fs.File.ReadAllText("/new/docs/Demo/guide/more.markdown").Should()
            .Contain("render_macros: false")
            .And.Contain("""<a data-href="info" href="../../index.html">""")
            .And.Contain("""<img data-src="preview" src="../../images/Logo.png">""");
    }

    [Fact]
    public void PreservesSharedAssetsAndOnlyExcludesTheReleaseNotesGeneratorFile()
    {
        fs.AddFile("/legacy/projects/cmf-docs-area-shared/assets/pic.png", new MockFileData("picture"));
        fs.AddFile(Assets + "demo-help.releasenotes/packagetemplate", new MockFileData("@PackageId@"));
        fs.AddFile(Assets + "custom/packagetemplate", new MockFileData("keep"));
        fs.File.WriteAllText(Assets + "demo-help.index.md", "![Shared](/shared/pic.png)");
        ConvertWithTemplate();

        fs.File.ReadAllText("/new/docs/Demo/index.md").Should().Be("![Shared](pic.png)");
        fs.File.ReadAllText("/new/docs/Demo/pic.png").Should().Be("picture");
        fs.File.Exists("/new/docs/Demo/releasenotes/packagetemplate").Should().BeFalse();
        fs.File.ReadAllText("/new/docs/Demo/custom/packagetemplate").Should().Be("keep");
    }

    [Fact]
    public void KeepsCompleteFileNamesThatMatchTheAreaId()
    {
        fs.AddFile(Assets + "demo-help.MD", new MockFileData("![Logo](demo-help.png)"));
        fs.AddFile(Assets + "demo-help.png", new MockFileData("image"));
        ConvertWithTemplate();

        fs.File.ReadAllText("/new/docs/Demo/demo-help.md").Should().Be("![Logo](demo-help.png)");
        fs.File.ReadAllText("/new/docs/Demo/demo-help.png").Should().Be("image");
    }

    [Fact]
    public void RejectsPackagesContainingOnlyAssets()
    {
        foreach (var path in fs.AllFiles.Where(path => path.EndsWith(".md")).ToList())
        {
            fs.File.Delete(path);
        }
        Action preview = () => new UpgradeHelpCommand(fs).Execute("/legacy", "/new", "Demo", true);
        preview.Should().Throw<CliException>().WithMessage("*Angular Help*");
    }

    [Fact]
    public void WarnsWhenANamedTemplateHasNoGeneratedPage()
    {
        fs.File.Delete(Assets + "page.md_template");
        fs.AddFile(Assets + "demo-help.techspec_template", new MockFileData("# Custom spec"));
        fs.AddFile(Assets + "demo-help.guide_template", new MockFileData("# Guide"));
        CaptureLog(() => new UpgradeHelpCommand(fs).Execute("/legacy", "/new", "Demo", true))
            .Should().Contain("demo-help.techspec_template")
            .And.Contain("generateBasedOnTemplates").And.NotContain("demo-help.guide_template");
    }

    private static string CaptureLog(Action action)
    {
        using var console = new Spectre.Console.Testing.TestConsole();
        var previous = Log.AnsiConsole;
        var level = Log.Level;
        try
        {
            Log.AnsiConsole = console;
            Log.Level = LogLevel.Information;
            action();
            return console.Output;
        }
        finally
        {
            Log.AnsiConsole = previous;
            Log.Level = level;
        }
    }

    [Theory]
    [InlineData("mkdocs.yml", false, false)]
    [InlineData("mkdocs.yaml", true, true)]
    public void SkipsStandaloneMkDocsWithoutAnOutputOrProject(string config, bool preview, bool customFolder)
    {
        var folder = customFolder ? "manual/pages" : "docs";
        fs.AddFile("/portal/" + config, new MockFileData("site_name: Example\n" +
            (customFolder ? "docs_dir: 'manual/pages' # user documentation" : "")));
        fs.AddFile($"/portal/{folder}/guide/intro.md", new MockFileData("# Introduction"));
        var before = fs.AllFiles.ToArray();
        string[] args = preview ? ["/portal", "--dry-run"] : ["/portal"];
        CaptureLog(() => LayerScaffolding.Invoke(new UpgradeHelpCommand(fs), args))
            .Should().Contain(SkipMessage);
        fs.AllFiles.Should().BeEquivalentTo(before);
    }

    [Fact]
    public void SkipsPreviouslyConvertedPackageEvenWithAnExistingOutput()
    {
        ConvertWithTemplate();
        fs.AddFile("/existing/keep", new MockFileData("unchanged"));
        var before = fs.AllFiles.ToArray();
        CaptureLog(() => LayerScaffolding.Invoke(new UpgradeHelpCommand(fs), "/new", "-o", "/existing"))
            .Should().Contain(SkipMessage);
        fs.AllFiles.Should().BeEquivalentTo(before);
        fs.File.ReadAllText("/existing/keep").Should().Be("unchanged");
    }

    [Theory]
    [InlineData("site_name: Example", false)]
    [InlineData("site_name: # missing", true)]
    [InlineData("site_name: Example\ndocs_dir: missing", true)]
    [InlineData("site_name: Example\ndocs_dir: ../legacy", true)]
    public void RejectsIncompleteOrUnsafeMkDocsSites(string config, bool addPage)
    {
        fs.AddFile("/portal/mkdocs.yml", new MockFileData(config));
        if (addPage)
        {
            fs.AddFile("/portal/docs/index.md", new MockFileData("# Home"));
        }
        Action run = () => new UpgradeHelpCommand(fs).Execute("/portal", "/new", "Demo", false);
        run.Should().Throw<CliException>();
        fs.Directory.Exists("/new").Should().BeFalse();
    }

    [Fact]
    public void RejectsMixedSourcesAndNonHelpManifestsInsteadOfSkipping()
    {
        fs.AddFile("/legacy/mkdocs.yml", new MockFileData("site_name: Example"));
        fs.AddFile("/legacy/docs/index.md", new MockFileData("# Home"));
        Action run = () => new UpgradeHelpCommand(fs).Execute("/legacy", "/new", "Demo", false);
        run.Should().Throw<CliException>().WithMessage("*both MkDocs*Angular*");
        fs.File.WriteAllText("/legacy/cmfpackage.json", Manifest.Replace("\"Help\"", "\"Data\""));
        run.Should().Throw<CliException>().WithMessage("*Angular Help*");
        fs.Directory.Exists("/new").Should().BeFalse();
    }

    [Fact]
    public void StillRequiresOutputForAngular()
    {
        Action run = () => new UpgradeHelpCommand(fs).Execute("/legacy", null, "Demo", false);
        run.Should().Throw<CliException>().WithMessage("*--output*");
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

    private sealed class SymlinkFactAttribute : FactAttribute
    {
        public SymlinkFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "Creating Windows symlinks requires extra privileges.";
        }
    }

    [SymlinkFact]
    public void RejectsSourceAndAncestorAliasesThatHideOutputInsideTheSource()
    {
        var disk = new FileSystem();
        var root = disk.Directory.CreateTempSubdirectory("cmf-help-links-");
        try
        {
            var parent = root.CreateSubdirectory("parent");
            var source = parent.CreateSubdirectory("legacy");
            var assets = source.CreateSubdirectory("projects/demo/assets");
            disk.File.WriteAllText(disk.Path.Combine(source.FullName, "cmfpackage.json"), Manifest);
            disk.File.WriteAllText(disk.Path.Combine(assets.FullName, "index.md"), "# Home");
            var direct = disk.Path.Combine(root.FullName, "alias");
            var ancestor = disk.Path.Combine(root.FullName, "alias-parent");
            disk.Directory.CreateSymbolicLink(direct, source.FullName);
            disk.Directory.CreateSymbolicLink(ancestor, parent.FullName);

            var output = disk.Path.Combine(source.FullName, "converted");
            foreach (var input in new[] { direct, disk.Path.Combine(ancestor, "legacy") })
            {
                var command = new UpgradeHelpCommand(disk);
                Action preview = () => command.Execute(input, output, "Demo", true);
                Action write = () => command.Execute(input, output, "Demo", false);
                preview.Should().Throw<CliException>().WithMessage("*symbolic link*alias*");
                write.Should().Throw<CliException>().WithMessage("*symbolic link*alias*");
                disk.Directory.Exists(output).Should().BeFalse();
            }
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData("/legacy/new", "Demo")]
    [InlineData("/legacy", "Demo")]
    [InlineData("/new", "..")]
    [InlineData("/new", "a/b")]
    [InlineData("/new", "index.html")]
    [InlineData("/new", "404.html")]
    [InlineData("/new", "sitemap.xml")]
    [InlineData("/new", "sitemap.xml.gz")]
    [InlineData("/new", ".demo")]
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
            [Home](demo-help.index.md) [Original](index.md) [Absolute](/demo-help/index.md)
            [Details](demo-help.guide/index.md)
            """);
        ConvertWithTemplate();

        fs.File.ReadAllText("/new/docs/Demo/index.md").Should().Be("# Home");
        fs.File.ReadAllText("/new/docs/Demo/legacy-index.md").Should().Be("# Original home");
        fs.File.ReadAllText("/new/docs/Demo/guide/legacy-index.md").Should().Be("# Original guide");
        fs.File.ReadAllText("/new/docs/Demo/guide/index.md").Should()
            .Contain("[Home](../index.md) [Original](../legacy-index.md) [Absolute](../legacy-index.md)")
            .And.Contain("[Details](legacy-index.md)");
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

    [Fact]
    public void UsesMkDocsPublishedNamesForHtmlLinks()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/index.md"] = "index.md",
            ["demo/guide/README.md"] = "guide/README.md",
            ["demo/sub/Index.md"] = "sub/Index.md"
        });
        const string source = """<a href="guide/README.md">Guide</a> <a href="sub/Index.md">Sub</a>""";
        links.Convert(source, "demo/index.md", "index.md").Should()
            .Be("""<a href="guide/index.html">Guide</a> <a href="sub/Index/index.html">Sub</a>""");
    }

    [Fact]
    public void RewritesReferenceDefinitionsAndBalancedPathsOutsideCode()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["demo/index.md"] = "index.md",
            ["demo/demo.ops/pic(1).png"] = "ops/pic(1).png",
            ["demo/demo.ops/manual(v(2)).pdf"] = "ops/manual(v(2)).pdf",
            ["demo/demo.ops/user guide.pdf"] = "ops/user guide.pdf"
        });
        const string input = """
            ![Photo][img] ![Inline](demo.ops/pic(1).png)
            [Manual](demo.ops/manual(v(2)).pdf) [Guide][doc]

            [img]: demo.ops/pic(1).png?v=1#full "Photo"
            [doc]: <demo.ops/user guide.pdf>
            ```md
            [example]: demo.ops/pic(1).png
            ```
            """;
        links.Convert(input, "demo/index.md", "index.md").Should()
            .Contain("![Photo][img] ![Inline](ops/pic%281%29.png)")
            .And.Contain("[Manual](ops/manual%28v%282%29%29.pdf) [Guide][doc]")
            .And.Contain("[img]: ops/pic%281%29.png?v=1#full \"Photo\"")
            .And.Contain("[doc]: <ops/user%20guide.pdf>")
            .And.Contain("[example]: demo.ops/pic(1).png");
        links.Unresolved.Should().Be(0);
    }

    [Theory]
    [InlineData("legacy-index.md")]
    [InlineData("README.md")]
    [InlineData("index.html")]
    [InlineData("faq/README.md")]
    [InlineData("assets")]
    [InlineData("guide/index.md")]
    [InlineData("IMAGES/logo.PNG")]
    public void RefusesConflictingTargetsBeforeWriting(string name)
    {
        fs.AddFile(Assets + "index.md", new MockFileData("Original"));
        fs.AddFile(Assets + name, new MockFileData("different"));
        var command = new UpgradeHelpCommand(fs);
        Action preview = () => command.Execute("/legacy", "/new", "Demo", true);
        preview.Should().Throw<CliException>().WithMessage("*Multiple files*");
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
    public void PreservesYamlAliasesAndLinksWhileConvertingPageBody()
    {
        var links = new HelpLinks(new(StringComparer.OrdinalIgnoreCase)
        {
            ["area/index.md"] = "index.md",
            ["area/area.next.md"] = "next.md"
        });
        const string header = "---\r\ntitle: \"Guide [[Station]]\"\r\ndescription: \"[Next](area.next.md)\"\r\n";
        var input = header + "...\r\n[Next](area.next.md) [[Station]] {{title}}";

        links.Convert(input, "area/index.md", "index.md").Should().Be(
            header + "render_macros: false\r\n...\r\n[Next](next.md) \\[[Station]] {{title}}");
        links.Unresolved.Should().Be(0);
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
