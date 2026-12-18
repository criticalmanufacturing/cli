using System;
using System.IO;
using System.IO.Abstractions;
using Cmf.CLI.Commands;
using Cmf.CLI.Utilities;
using Xunit;

namespace tests.Specs;

[Collection("Temporary CLI project")]
public sealed class UpgradeWorkspaceTests : IDisposable
{
    private readonly IFileSystem fs = new FileSystem();
    private readonly IDirectoryInfo project;
    private const string Config = ".project-config.json";
    private const string Source = "src/app.ts";

    public UpgradeWorkspaceTests()
    {
        project = fs.Directory.CreateTempSubdirectory("cmf-upgrade-test-");
        Write(project, Config, "{}");
        Write(project, Source, "original");
    }

    private void Write(IDirectoryInfo root, string name, string content)
    {
        var path = fs.Path.Combine(root.FullName, name);
        fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path));
        fs.File.WriteAllText(path, content);
    }

    private string Read(string name) => fs.File.ReadAllText(fs.Path.Combine(project.FullName, name));

    [Theory]
    [InlineData("ui/.npmrc", false)]
    [InlineData("NuGet.config", true)]
    [InlineData("compose.local.yaml", true)]
    [InlineData("certs/client.PFX", false)]
    public void ProtectedGeneratorOutputsPreventTheEntireCopy(string name, bool exists)
    {
        if (exists)
            Write(project, name, "original settings");
        using var workspace = new UpgradeWorkspace(project);
        workspace.Stage();
        Write(workspace.Root, Source, "updated");
        Write(workspace.Root, name, "generated settings");

        Assert.Throws<CliException>(() => workspace.Publish());
        Assert.Equal("original", Read(Source));
        if (exists)
            Assert.Equal("original settings", Read(name));
        else
            Assert.False(fs.File.Exists(fs.Path.Combine(project.FullName, name)));
    }

    [Fact]
    public void PublishesChangedAndNewSourcesButSkipsNestedProjectsAndCaches()
    {
        Write(project, "nested/" + Config, "{}");
        Write(project, "nested/app.ts", "independent");
        Write(project, "node_modules/library/index.js", "dependency");
        using var workspace = new UpgradeWorkspace(project);
        Assert.Equal(2, workspace.Stage().Length);

        Write(workspace.Root, Source, "updated");
        Write(workspace.Root, "src/app.config.ts", "new");
        Write(workspace.Root, ".angular/cache/data", "generated");
        Write(workspace.Root, "node_modules/library/index.js", "updated dependency");

        Assert.Equal("original", Read(Source));
        Assert.Equal(2, workspace.Publish());
        Assert.Equal("updated", Read(Source));
        Assert.Equal("new", Read("src/app.config.ts"));
        Assert.Equal("independent", Read("nested/app.ts"));
        Assert.Equal("dependency", Read("node_modules/library/index.js"));
        Assert.False(fs.Directory.Exists(fs.Path.Combine(project.FullName, ".angular")));
    }

    [Fact]
    public void ConcurrentEditPreventsPublicationOfTheWholeBatch()
    {
        using var workspace = new UpgradeWorkspace(project);
        workspace.Stage();
        Write(workspace.Root, Source, "updated");
        Write(workspace.Root, Config, """{"MESVersion":"12.0.1"}""");
        Write(project, Config, """{"Tenant":"local"}""");

        Assert.Throws<CliException>(() => workspace.Publish());
        Assert.Equal("""{"Tenant":"local"}""", Read(Config));
        Assert.Equal("original", Read(Source));
    }

    [Theory]
    [InlineData("src/")]
    [InlineData("sub/")]
    [InlineData(null)]
    public void StagingCannotCreateNestedProjectsOrDeleteExistingSourceFiles(string nestedFolder)
    {
        using var workspace = new UpgradeWorkspace(project);
        workspace.Stage();
        Write(workspace.Root, Config, """{"MESVersion":"12.0.1"}""");
        if (nestedFolder != null)
            Write(workspace.Root, nestedFolder + Config, "{}");
        else
            fs.File.Delete(fs.Path.Combine(workspace.Root.FullName, Source));

        Assert.Throws<CliException>(() => workspace.Publish());
        Assert.Equal("original", Read(Source));
        Assert.Equal("{}", Read(Config));
        if (nestedFolder != null)
            Assert.False(fs.File.Exists(fs.Path.Combine(project.FullName, nestedFolder, Config)));
    }

    [Fact]
    public void FailedDirectoryCreationRollsBackEarlierWrites()
    {
        using var workspace = new UpgradeWorkspace(project);
        workspace.Stage();
        Write(workspace.Root, Source, "updated");
        Write(workspace.Root, "src/new.ts", "new");
        Write(workspace.Root, "z-blocked/module.ts", "last");
        // The last destination's parent became a regular file after staging.
        Write(project, "z-blocked", "concurrent");

        Assert.ThrowsAny<IOException>(() => workspace.Publish());
        Assert.Equal("original", Read(Source));
        Assert.False(fs.File.Exists(fs.Path.Combine(project.FullName, "src", "new.ts")));
        Assert.Equal("concurrent", Read("z-blocked"));
    }

    [UnixFact]
    public void StagedLinkCannotPublishFilesFromTheOriginalWorkspace()
    {
        using var workspace = new UpgradeWorkspace(project);
        workspace.Stage();
        Write(workspace.Root, Source, "updated");
        fs.Directory.CreateSymbolicLink(fs.Path.Combine(workspace.Root.FullName, "linked"), project.FullName);

        Assert.Throws<CliException>(() => workspace.Publish());
        Assert.Equal("original", Read(Source));
        Assert.False(fs.Directory.Exists(fs.Path.Combine(project.FullName, "linked")));
    }

    public void Dispose() => project.Delete(recursive: true);

    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute() { if (OperatingSystem.IsWindows()) Skip = "Symlink creation may require elevation on Windows."; }
    }
}
