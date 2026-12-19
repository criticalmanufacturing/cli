using Cmf.CLI.Constants;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Constants;
using Cmf.CLI.Core.Enums;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;

namespace Cmf.CLI.Commands;

/// <summary>Project-wide orchestration for --to. Legacy package upgrade commands remain independent.</summary>
internal sealed class UpgradeProject(IFileSystem fs)
{
    private const int MinimumMesMajor = 10;

    internal void Execute(NuGetVersion target, string manifest, string reportPath = null)
    {
        var root = FileSystemUtilities.GetProjectRoot(fs, throwException: true);
        var report = reportPath == null ? null : UpgradeReport.Create(root, target, reportPath);
        try
        {
            Upgrade(root, target, manifest, report);
        }
        catch
        {
            report?.RecordFailure();
            throw;
        }
    }

    private void Upgrade(IDirectoryInfo root, NuGetVersion target, string manifest, UpgradeReport report)
    {
        var config = fs.FileInfo.New(fs.Path.Join(root.FullName, CoreConstants.ProjectConfigFileName));
        if ((config.Attributes & FileAttributes.ReparsePoint) != 0 || (root.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new CliException(string.Format(CliMessages.UpgradeUnsafePath, config.FullName));
        var project = new ProjectConfigService().Load(config);
        var source = project.MESVersion ?? throw new CliException(string.Format(CliMessages.UpgradeSourceVersionRequired, config.FullName));
        if (report != null)
            report.Source = VersionUtilities.GetVersionText(source);
        if (target < source)
            throw new CliException(string.Format(CliMessages.UpgradeDowngrade, source, target));
        if (source.Major < MinimumMesMajor)
            throw new CliException(string.Format(CliMessages.UpgradeUnsupported, source));

        for (int major = source.Major; major <= target.Major; major++)
        {
            if (!DependencyVersionService.HasProfile(major))
                throw new CliException(string.Format(CliMessages.UpgradeProfileMissing, major));
        }

        if (manifest != null)
        {
            manifest = fs.Path.GetFullPath(manifest);
            if (!fs.File.Exists(manifest))
                throw new CliException(string.Format(CliMessages.UpgradePackageInvalid, manifest));
        }

        Log.Information(string.Format(CliMessages.UpgradeStaging, source, target));
        report?.Enter("staging");
        using var workspace = new UpgradeWorkspace(root);
        var files = workspace.Stage();
        var staged = workspace.Root;
        var versions = ExecutionContext.ServiceProvider?.GetService<IDependencyVersionService>() ?? new DependencyVersionService();
        var templates = new UpgradeTemplates(fs, source, target, versions, project.NPMRegistry);
        report?.Enter("templates");
        var packages = files.Where(file => file.Name == CliConstants.CmfPackageFileName)
            .Select(file => (File: file, Package: UpgradeTemplates.Read(file))).ToList();
        if (packages.Count == 0)
            throw new CliException(string.Format(CliMessages.UpgradeNoPackages, root.FullName));

        var migrations = new List<Action>();
        var owners = new Dictionary<string, PackageType>();
        PackageType? Owner(IFileInfo file)
        {
            for (var dir = file.Directory; dir != null; dir = dir.Parent)
            {
                if (owners.TryGetValue(dir.FullName, out var owner))
                    return owner;
            }
            return null;
        }
        foreach (var (file, package) in packages)
        {
            var type = templates.UpdateManifest(file, package);
            owners.Add(file.DirectoryName, type);
            if ((source != target || report != null) && type is PackageType.Data or PackageType.IoTData)
            {
                report?.Enter("iot");
                new UpgradeWorkflows(fs, report: report).Plan(migrations, workspace, file, package, target, project.NPMRegistry, manifest, source);
                report?.Enter("templates");
            }
            if (type is PackageType.HTML or PackageType.Help or PackageType.Presentation)
            {
                var about = fs.FileInfo.New(fs.Path.Join(file.DirectoryName, "src", "assets", "config.json"));
                if (about.Exists)
                    templates.UpdateAbout(about);
            }
        }

        if (migrations.Count > 0)
            migrations.Insert(0, () =>
            {
                report?.Enter("iot");
                Log.Information(string.Format(CliMessages.UpgradeMigratingIoT, target));
            });

        var stagedConfig = fs.FileInfo.New(fs.Path.Join(staged.FullName, config.Name));
        templates.UpdateConfig(stagedConfig, owners.Values.Any(type => type is PackageType.HTML or PackageType.Presentation));
        var sdk = fs.FileInfo.New(fs.Path.Join(staged.FullName, "global.json"));
        if (sdk.Exists)
            templates.UpdateSdk(sdk);

        var container = fs.FileInfo.New(fs.Path.Join(staged.FullName, ".devcontainer", "devcontainer.json"));
        if (container.Exists)
            templates.UpdateContainer(container);

        var projects = files.Where(file => file.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) &&
            Owner(file) is PackageType.Business or PackageType.Tests or PackageType.Data or PackageType.IoTData).ToArray();
        var props = UpgradeDependencies.FrameworkProps(staged, files, projects,
            versions.DotNetTargetFramework(source), versions.DotNetTargetFramework(target));
        var frameworkChanges = projects.Concat(props).Where(templates.UpdateFramework).ToArray();
        var locks = new UpgradeNpmLocks(staged, target, report);
        foreach (var file in files.Where(file => file.Name == "package.json"))
        {
            var folder = file.Directory;
            var type = Owner(file);
            var angular = fs.File.Exists(fs.Path.Join(folder.FullName, "angular.json"));
            if (type == PackageType.Help && angular)
            {
                var relative = fs.Path.GetRelativePath(staged.FullName, folder.FullName);
                report?.Review("LEGACY_HELP", fs.Path.Join(relative, "angular.json"));
                if (source != target)
                    Log.Warning(string.Format(CliMessages.UpgradeHelpReview, relative));
            }
            if (type is not (PackageType.HTML or PackageType.Presentation or PackageType.IoT) &&
                !(owners.ContainsKey(folder.FullName) && type is (PackageType.Root or PackageType.Generic) && !angular))
                continue;
            var pins = templates.UpdateNpm(file, type, name =>
            {
                var path = fs.Path.GetRelativePath(staged.FullName, file.FullName);
                report?.Review("INDEPENDENT_DEPENDENCY", path, name);
                Log.Warning(string.Format(CliMessages.UpgradeDependencyReview, name, path, target));
            });
            if (angular && type is PackageType.HTML or PackageType.Presentation)
            {
                var original = fs.DirectoryInfo.New(fs.Path.Join(root.FullName, fs.Path.GetRelativePath(staged.FullName, folder.FullName)));
                migrations.Add(() =>
                {
                    report?.Enter("html");
                    Log.Information(string.Format(CliMessages.UpgradeMigratingUi, original.Name, target));
                    new UpgradeUi(fs, versions).Execute(original, folder, source, target, () =>
                    {
                        var path = fs.Path.GetRelativePath(staged.FullName, fs.Path.Join(folder.FullName, "angular.json"));
                        report?.Review("ANGULAR_BUILDER", path);
                        Log.Warning(string.Format(CliMessages.UpgradeBuilderReview, path));
                    });
                });
            }
            else if (pins.Count > 0)
                locks.Add(folder, pins);
        }

        if (projects.Length > 0)
        {
            report?.Enter("dotnet");
            Log.Information(string.Format(CliMessages.UpgradeCheckingPackages, target));
            var olderFrameworks = Enumerable.Range(MinimumMesMajor, target.Major - MinimumMesMajor)
                .Select(major => versions.DotNetTargetFramework(new NuGetVersion(major, 0, 0)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            olderFrameworks.Remove(versions.DotNetTargetFramework(target));
            UpgradeDependencies.Apply(staged, projects, target, frameworkChanges: frameworkChanges,
                previousFramework: versions.DotNetTargetFramework(source), report: report, stagedFiles: files,
                olderFrameworks: olderFrameworks);
        }
        foreach (var migrate in migrations)
            migrate();
        locks.Refresh();

        report?.Enter("publish");
        var changes = workspace.Publish(report);
        Log.Information(changes == 0
            ? string.Format(CliMessages.UpgradeAlreadyAtTarget, source)
            : string.Format(CliMessages.UpgradeComplete, changes, target));
    }
}
