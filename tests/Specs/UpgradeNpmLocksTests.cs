using Cmf.CLI.Commands;
using Cmf.CLI.Utilities;
using FluentAssertions;
using NuGet.Versioning;
using System;
using System.IO.Abstractions.TestingHelpers;
using Xunit;

namespace tests.Specs;

public class UpgradeNpmLocksTests
{
    private readonly MockFileSystem fs = new();
    private static readonly NuGetVersion Target = NuGetVersion.Parse("12.0.1");
    private const string Workspace = """
        {"lockfileVersion":3,"packages":{
          "":{"workspaces":["src/*"]},
          "src/a":{"dependencies":{"cmf-lbos":"release-1201"}},
          "src/b":{"dependencies":{"cmf-lbos":"release-1201"}},
          "node_modules/cmf-lbos":{"version":"12.0.1"}
        }}
        """;

    [Fact]
    public void Refresh_UpdatesOnlyChangedTagsOnceForTheOwningWorkspace()
    {
        var root = fs.Directory.CreateDirectory("/stage");
        fs.AddFile("/stage/package-lock.json", new MockFileData(Workspace.Replace("1201", "1200")));
        var calls = 0;
        var locks = new UpgradeNpmLocks(root, Target, null, (directory, command, args) =>
        {
            calls++;
            directory.FullName.Should().Be(root.FullName);
            command.Should().Be("npm");
            args.Should().Equal("update", "--package-lock-only", "--package-lock", "--ignore-scripts",
                "--no-audit", "--no-fund", "--workspace=./src/a", "--workspace=./src/b", "cmf-lbos");
            fs.File.WriteAllText("/stage/package-lock.json", Workspace);
        });
        foreach (var member in new[] { "src/a", "src/b", "unrelated" })
            locks.Add(fs.Directory.CreateDirectory("/stage/" + member),
                [new("dependencies", "cmf-lbos", "release-1201", Changed: true, Managed: true)]);

        locks.Refresh();

        calls.Should().Be(1);
    }

    [Fact]
    public void Refresh_PrefersTheNestedLockForAnIndependentInstall()
    {
        var root = fs.Directory.CreateDirectory("/stage");
        var folder = fs.Directory.CreateDirectory("/stage/src/a");
        fs.AddFile("/stage/package-lock.json", new MockFileData(Workspace));
        fs.AddFile("/stage/src/a/package-lock.json", new MockFileData("""
            {"lockfileVersion":3,"packages":{
              "":{"dependencies":{"cmf-lbos":"12.0.1"}},
              "node_modules/cmf-lbos":{"version":"12.0.1"}
            }}
            """));
        var calls = 0;
        var locks = new UpgradeNpmLocks(root, Target, null, (directory, _, args) =>
        {
            calls++;
            directory.FullName.Should().Be(folder.FullName);
            args[0].Should().Be("install");
            args.Should().NotContain(a => a.StartsWith("--workspace", StringComparison.Ordinal));
        });
        locks.Add(folder, [new("dependencies", "cmf-lbos", "12.0.1", Changed: true, Managed: true)]);

        locks.Refresh();

        calls.Should().Be(1);
    }

    [Fact]
    public void Refresh_RejectsStaleNestedResolutionEvenWhenHoistedVersionIsCorrect()
    {
        var root = fs.Directory.CreateDirectory("/stage");
        fs.AddFile("/stage/package-lock.json", new MockFileData("""
            {"lockfileVersion":3,"packages":{
              "":{"workspaces":["src/*"]},
              "src/a":{"dependencies":{"cmf-lbos":"12.0.1"}},
              "src/a/node_modules/cmf-lbos":{"version":"12.0.0"},
              "node_modules/cmf-lbos":{"version":"12.0.1"}
            }}
            """));
        var locks = new UpgradeNpmLocks(root, Target, null, (_, _, _) => throw new InvalidOperationException());
        locks.Add(fs.Directory.CreateDirectory("/stage/src/a"),
            [new("dependencies", "cmf-lbos", "12.0.1", Changed: false, Managed: true)]);

        var refresh = () => locks.Refresh();

        refresh.Should().Throw<CliException>().WithMessage("*cmf-lbos*package-lock.json*");
    }
}
