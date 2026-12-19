using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Cmf.CLI.Commands;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using Xunit;

namespace tests.Specs;

public class UpgradeUiTests
{
    private readonly MockFileSystem fs = new();
    private readonly IDirectoryInfo source;
    private readonly IDirectoryInfo staged;
    private readonly List<string[]> calls = [];
    private readonly NuGetVersion from = NuGetVersion.Parse("11.2.0");
    private readonly NuGetVersion to = NuGetVersion.Parse("12.0.1");
    private const string Package = """
        {
          "dependencies": { "@angular/core": "^20.0.0", "custom": "1.0.0" },
          "devDependencies": { "@angular/cli": "^20.0.0", "@criticalmanufacturing/ngx-schematics": "release-1120" }
        }
        """;
    private const string Ngx = "node_modules/@criticalmanufacturing/ngx-schematics/";

    public UpgradeUiTests()
    {
        source = fs.Directory.CreateDirectory("/source");
        staged = fs.Directory.CreateDirectory("/staged");
        fs.AddFile("/source/package.json", new MockFileData(Package));
        Stage("package.json", Package.Replace("release-1120", "release-1201"));
        Stage("angular.json", "{}");
        Stage("node_modules/@angular/core/package.json", """{"version":"22.1.1"}""");
        Stage("node_modules/@angular/cli/package.json", """{"version":"22.1.2"}""");
        Stage(Ngx + "package.json", """{"ng-update":{"migrations":"./migrations.json"}}""");
        Stage(Ngx + "migrations.json", """
            {"schematics":{
              "update-12-0-0":{"version":"12.0.0"},
              "update-11-3-0":{"version":"11.3.0"},
              "update-11-2-0":{"version":"11.2.0"},
              "update-12-0-2":{"version":"12.0.2"},
              "other":{"version":"12.0.0","optional":true}
            }}
            """);
        const string previous = "node_modules/.cmf-angular-21/node_modules/@angular/core/";
        Stage(previous + "package.json", """{"ng-update":{"migrations":"schematics/migrations.json"}}""");
        Stage(previous + "schematics/migrations.json", """
            {"schematics":{"required":{"version":"21.0.0"},"skip":{"version":"21.0.0","optional":true}}}
            """);
        Stage("node_modules/.cmf-angular-21/node_modules/@schematics/angular/migrations/migration-collection.json", """
            {"schematics":{
                "old":{"version":"20.1.0"},
                "workspace":{"version":"21.0.0"},
                "optional":{"version":"21.0.0","optional":true}
            }}
            """);
    }

    private void Stage(string path, string content) =>
        fs.AddFile(fs.Path.Combine(staged.FullName, path), new MockFileData(content));

    private void Run(IDirectoryInfo directory, string command, string[] arguments)
    {
        directory.FullName.Should().Be(staged.FullName);
        calls.Add(arguments);
        if (command == "npm" && !arguments.Contains("--prefix"))
            fs.File.WriteAllText("/staged/package-lock.json", """
                {"lockfileVersion":3,"packages":{"node_modules/@angular/core":{"version":"22.1.1"},"node_modules/@angular/cli":{"version":"22.1.2"}}}
                """);
    }

    [Fact]
    public void DoesNotPublishGeneratedApplicationLoaderOnTheBrowserBuilder()
    {
        const string input = """
            {"projects":{
              "old":{"architect":{"build":{"builder":"@angular-devkit/build-angular:browser","options":{"main":"src/main.ts"}}}},
              "app":{"architect":{"build":{"builder":"@angular/build:application","options":{}}}},
              "custom":{"architect":{"build":{"builder":"@angular-devkit/build-angular:browser","options":{"loader":{".css":"empty"}}}}}
            }}
            """;
        fs.File.WriteAllText("/staged/angular.json", input);
        void Migrate(IDirectoryInfo directory, string command, string[] arguments)
        {
            Run(directory, command, arguments);
            if (!arguments.Contains("--name=update-12-0-0"))
                return;
            var workspace = JObject.Parse(input);
            foreach (var project in new[] { "old", "app" })
                workspace["projects"][project]["architect"]["build"]["options"]["loader"] = new JObject { [".css"] = "empty" };
            fs.File.WriteAllText("/staged/angular.json", workspace.ToString());
        }

        var reviews = 0;
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), Migrate);
        upgrade.Execute(source, staged, from, to, () => reviews++);

        var projects = JObject.Parse(fs.File.ReadAllText("/staged/angular.json"))["projects"];
        var options = projects["old"]["architect"]["build"]["options"];
        options["loader"].Should().BeNull();
        options["main"].Value<string>().Should().Be("src/main.ts");
        foreach (var project in new[] { "app", "custom" })
            projects[project]["architect"]["build"]["options"]["loader"][".css"].Value<string>().Should().Be("empty");
        reviews.Should().Be(1);

        fs.File.WriteAllText("/source/package.json", fs.File.ReadAllText("/staged/package.json"));
        upgrade.Execute(source, staged, to, to, () => reviews++).Should().BeEmpty();
        reviews.Should().Be(2);
    }

    [Fact]
    public void MigratesEveryCrossedMajorThenRunsOnlyTheApplicableCmUpdatesInOrder()
    {
        fs.AddFile("/source/package-lock.json", new MockFileData("""
            {"packages":{"node_modules/@angular/core":{"version":"20.1.1"},"node_modules/@angular/cli":{"version":"20.1.3"}}}
            """));

        var steps = new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, from, to);

        steps.Should().Equal("npm install", "@angular/core@21", "angular-21/required", "angular-21/workspace",
            "@angular/core", "@angular/cli",
            "update-11-3-0", "update-12-0-0", "npm install --package-lock-only");
        calls[2].Should().ContainSingle(arg => arg.EndsWith("migrations.json:required"));
        calls[1].Should().Contain("@schematics/angular@21");
        calls[3].Should().ContainSingle(arg => arg.EndsWith("migration-collection.json:workspace"));
        calls[4].Should().Contain("--from=22.0.0-0").And.Contain("--to=22.1.1");
        calls[5].Should().Contain("--from=22.0.0-0").And.Contain("--to=22.1.2");
        calls[6].Should().Contain("--name=update-11-3-0").And.Contain("--migrate-only");
        fs.File.Exists("/staged/package-lock.json").Should().BeTrue();
        fs.File.ReadAllText("/source/package.json").Should().Be(Package);
        var result = JObject.Parse(fs.File.ReadAllText("/staged/package.json"));
        result["dependencies"]["@angular/core"].Value<string>().Should().Be("^22.0.0");
        result["dependencies"]["custom"].Value<string>().Should().Be("1.0.0");
    }

    [Fact]
    public void FailureInIntermediateCliMigrationStopsTheUpgradeBeforeTheNextMajor()
    {
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), (directory, command, args) =>
        {
            Run(directory, command, args);
            if (args.Any(arg => arg.EndsWith(":workspace")))
                throw new CliException("migration failed");
        });

        var run = () => upgrade.Execute(source, staged, from, to);

        run.Should().Throw<CliException>().WithMessage("*angular-21/workspace*");
        calls.SelectMany(c => c).Should().NotContain("update");
        fs.File.ReadAllText("/source/package.json").Should().Be(Package);
    }

    [Fact]
    public void UsesProductReleaseMetadataAndPreservesOrderWithinTheSameVersion()
    {
        fs.File.WriteAllText("/source/package.json", Package.Replace("^20.0.0", "^15.2.0").Replace("release-1120", "release-10216"));
        fs.File.WriteAllText("/staged/package.json", Package.Replace("^20.0.0", "^15.2.0").Replace("release-1120", "release-1201"));
        for (int major = 16; major <= 20; major++)
        {
            var modules = $"node_modules/.cmf-angular-{major}/node_modules/";
            Stage(modules + "@angular/core/package.json", """{"ng-update":{"migrations":"schematics/migrations.json"}}""");
            var collection = new JObject
            {
                ["schematics"] = new JObject { ["required"] = new JObject { ["version"] = $"{major}.0.0" } }
            };
            Stage(modules + "@angular/core/schematics/migrations.json", collection.ToString());
            Stage(modules + "@schematics/angular/migrations/migration-collection.json", collection.ToString().Replace("required", "workspace"));
        }
        fs.File.WriteAllText("/staged/" + Ngx + "migrations.json", """
            {"schematics":{
              "update-12-0-0":{"version":"12.0.0"},
              "update-1-2-0":{"version":"11.0.0"},
              "update-2-0-0":{"version":"11.0.0"}
            }}
            """);

        var steps = new UpgradeUi(fs, new DependencyVersionService(), Run)
            .Execute(source, staged, NuGetVersion.Parse("10.2.16"), to);

        steps.Where(step => step.StartsWith("angular-")).Should().Equal(Enumerable.Range(16, 6)
            .SelectMany(major => new[] { $"angular-{major}/required", $"angular-{major}/workspace" }));
        steps.TakeLast(5).Should().Equal("@angular/core", "@angular/cli", "update-1-2-0", "update-2-0-0", "update-12-0-0");
    }

    [Fact]
    public void PreservesTargetTemplateVersionsAndDoesNotIntroduceATemporaryLock()
    {
        fs.File.WriteAllText("/staged/package.json", Package.Replace("^20.0.0", "~22.1.0").Replace("release-1120", "release-1201"));

        new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, from, to);

        fs.File.ReadAllText("/staged/package.json").Should().Contain("~22.1.0");
        fs.File.Exists("/staged/package-lock.json").Should().BeFalse();
    }

    [Fact]
    public void AlignsLibraryPeersWithoutRunningAnotherWorkspaceMigration()
    {
        const string library = """{"peerDependencies":{"@angular/core":"^20.0.0","custom":"^20.0.0"}}""";
        const string path = "projects/shared/package.json";
        fs.AddFile("/source/" + path, new MockFileData(library));
        Stage(path, library);
        fs.File.WriteAllText("/staged/angular.json", """
            {"projects":{"shared":{"projectType":"library","root":"projects/shared"}}}
            """);

        new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, from, to);

        var peers = JObject.Parse(fs.File.ReadAllText("/staged/" + path))["peerDependencies"];
        peers["@angular/core"].Value<string>().Should().Be("^22.0.0");
        peers["custom"].Value<string>().Should().Be("^20.0.0");
        calls.Count(args => args.Contains("--name=update-12-0-0")).Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("latest")]
    [InlineData("release-1120")]
    public void MissingOrUnpinnedCmDeclarationDoesNotInstallPackages(string version)
    {
        var target = JObject.Parse(Package);
        if (version == null)
            target["devDependencies"]["@criticalmanufacturing/ngx-schematics"].Parent.Remove();
        else
            target["devDependencies"]["@criticalmanufacturing/ngx-schematics"] = version;
        fs.File.WriteAllText("/staged/package.json", target.ToString());
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), Run);

        var action = () => upgrade.Execute(source, staged, from, to);

        action.Should().Throw<CliException>().WithMessage("*@criticalmanufacturing/ngx-schematics*");
        calls.Should().BeEmpty();
    }

    [Fact]
    public void AngularOnlyWorkspaceDoesNotDiscoverUnrelatedCmMigrations()
    {
        var package = JObject.Parse(Package);
        package["devDependencies"]["@criticalmanufacturing/ngx-schematics"].Parent.Remove();
        fs.File.WriteAllText("/source/package.json", package.ToString());
        fs.File.WriteAllText("/staged/package.json", package.ToString());

        var steps = new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, from, to);

        steps.Should().Contain("@angular/core").And.NotContain("update-12-0-0");
    }

    [Fact]
    public async Task UiReportsOnlyTheFirstSafeNpmCodeAlongsideTheFailedStep()
    {
        var diagnostic = "npm error code ERESOLVE\nnpm error private information\nnpm error code E401\n";
        using var errors = new MemoryStream(Encoding.UTF8.GetBytes(diagnostic + new string('x', 32_768)));
        var code = await UpgradeNpm.ReadErrorCodeAsync(errors);
        errors.Position.Should().Be(errors.Length);
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), (directory, command, _) =>
            throw new UpgradeNpm.Failure(command, directory.Name, 1, code));

        var action = () => upgrade.Execute(source, staged, from, to);

        var message = action.Should().Throw<CliException>().Which.Message;
        message.Should().Contain("npm install").And.Contain("ERESOLVE").And.NotContain("private").And.NotContain("E401");
    }

    [Theory]
    [InlineData("npm ERR! code E401\r\nnpm ERR! private information", "E401")]
    [InlineData("npm error code ETARGET", "ETARGET")]
    [InlineData("npm error code E401private", null)]
    [InlineData("npm error code EUNKNOWN", null)]
    [InlineData("private information ERESOLVE", null)]
    public async Task RecognizesOnlyKnownNpmErrorCodes(string message, string expected)
    {
        using var errors = new MemoryStream(Encoding.UTF8.GetBytes(message));
        (await UpgradeNpm.ReadErrorCodeAsync(errors)).Should().Be(expected);
    }

    [Fact]
    public void StopsAtFirstFailureWithoutLeakingScriptOutputOrRunningLaterSchematics()
    {
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), (directory, command, args) =>
        {
            Run(directory, command, args);
            if (args.Contains("--name=update-11-3-0"))
                throw new CliException("private npm diagnostic");
        });

        var action = () => upgrade.Execute(source, staged, from, to);

        var error = action.Should().Throw<CliException>().Which;
        error.Message.Should().Contain("update-11-3-0").And.NotContain("private npm diagnostic");
        calls.SelectMany(c => c).Should().NotContain("--name=update-12-0-0");
        fs.File.Exists("/staged/package-lock.json").Should().BeFalse();
        fs.File.ReadAllText("/source/package.json").Should().Be(Package);
    }

    [Theory]
    [InlineData("node_modules/@angular/core/package.json", """{"version":"20.0.0"}""")]
    [InlineData(Ngx + "package.json", "{}")]
    [InlineData(Ngx + "package.json", """{"ng-update":{"migrations":"../../../untrusted.json"}}""")]
    [InlineData(Ngx + "migrations.json", """{"schematics":{"update-11-0-0":{}}}""")]
    [InlineData(Ngx + "migrations.json", """{"schematics":{"update-11-0-0":{"version":"11.0.0"}}}""")]
    public void RefusesStaleOrUnsupportedMigrationsBeforeRunningThem(string path, string contents)
    {
        fs.File.WriteAllText(fs.Path.Combine(staged.FullName, path), contents);
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), Run);

        var action = () => upgrade.Execute(source, staged, from, to);

        action.Should().Throw<CliException>();
        calls.Should().ContainSingle();
    }

    [Fact]
    public void AlignsLintDependenciesWithAngularAndKeepsCustomTypeScriptPin()
    {
        var package = JObject.Parse(Package);
        var development = package["devDependencies"];
        development["typescript"] = "5.4.4";
        development["eslint"] = "^8.33.0";
        development["@typescript-eslint/parser"] = "6.10.1";
        fs.File.WriteAllText("/source/package.json", package.ToString());
        fs.File.WriteAllText("/staged/package.json", package.ToString().Replace("release-1120", "release-1201"));

        new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, from, to);

        var result = JObject.Parse(fs.File.ReadAllText("/staged/package.json"))["devDependencies"];
        var profile = new DependencyVersionService().Angular(to);
        result["typescript"].Value<string>().Should().Be("5.4.4");
        result["eslint"].Value<string>().Should().Be("^" + profile.ESLint);
        result["@typescript-eslint/parser"].Value<string>().Should().Be("^" + profile.TSESLint);
    }

    [Fact]
    public void IncompleteLockDoesNotFallBackToTheRequestedVersion()
    {
        fs.AddFile("/source/package-lock.json", new MockFileData("""{"lockfileVersion":3,"packages":{}}"""));
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), Run);

        Assert.Throws<CliException>(() => upgrade.Execute(source, staged, from, to));
        calls.Should().BeEmpty();
    }

    [Fact]
    public void RegeneratedLockMustMatchTheInstalledVersionsUsedForMigrations()
    {
        fs.AddFile("/source/package-lock.json", new MockFileData("""
            {"lockfileVersion":1,"dependencies":{"@angular/core":{"version":"20.1.1"},"@angular/cli":{"version":"20.1.3"}}}
            """));
        var upgrade = new UpgradeUi(fs, new DependencyVersionService(), (directory, command, args) =>
        {
            Run(directory, command, args);
            if (args.Contains("--package-lock-only"))
                fs.File.WriteAllText("/staged/package-lock.json", fs.File.ReadAllText("/staged/package-lock.json").Replace("22.1.1", "22.1.3"));
        });

        Assert.Throws<CliException>(() => upgrade.Execute(source, staged, from, to));
        calls.Last().Should().Contain("--package-lock-only");
    }

    [Fact]
    public void SameReleaseDoesNotInstallOrRunMigrations()
    {
        var package = Package.Replace("^20.0.0", "^22.0.0").Replace("release-1120", "release-1201");
        fs.File.WriteAllText("/source/package.json", package);
        fs.File.WriteAllText("/staged/package.json", package);

        new UpgradeUi(fs, new DependencyVersionService(), Run).Execute(source, staged, to, to).Should().BeEmpty();

        calls.Should().BeEmpty();
        fs.File.ReadAllText("/staged/package.json").Should().Be(package);
    }
}
