using Cmf.CLI.Core;
using Cmf.CLI.Utilities;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Xml;

namespace Cmf.CLI.Commands;

/// <summary>Updates NuGet references in a staged project, using NuGet's evaluated graph for each target.</summary>
internal sealed class UpgradeDependencies(IDirectoryInfo root, UpgradeReport report, IReadOnlySet<string> olderFrameworks = null)
{
    private static readonly StringComparer PackageIds = StringComparer.OrdinalIgnoreCase;
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly IFileSystem fs = root.FileSystem;
    private readonly Dictionary<string, XmlDocument> documents = new(Paths);
    private readonly HashSet<XmlDocument> changed = [];
    private readonly HashSet<XmlElement> changedCentralVersions = [];
    private readonly HashSet<string> changedProjects = new(Paths);

    // Product families from the CLI templates. Cmf.Common utilities and generated LBOs
    // have independent releases, including local and timestamped SDK builds.
    internal static bool IsProduct(string id) =>
        PackageIds.Equals(id, "Cmf.Dev.Mes.TestScenarios") || PackageIds.Equals(id, "Cmf.Dev.Core.TestUtilities")
        || PackageIds.Equals(id, "Cmf.MES.PageObjects")
        || (id.StartsWith("Cmf.Core.", StringComparison.OrdinalIgnoreCase) && id.EndsWith(".PageObjects", StringComparison.OrdinalIgnoreCase))
        || id.StartsWith("Cmf.Foundation.", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Cmf.Navigo.", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("Cmf.MessageBus.", StringComparison.OrdinalIgnoreCase);

    private static bool IsIndependent(string id) =>
        PackageIds.Equals(id, "Cmf.LightBusinessObjects") || id.StartsWith("Cmf.Common.", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<IFileInfo> FrameworkProps(IDirectoryInfo root, IFileInfo[] files, IFileInfo[] projects,
        string previous, string target)
    {
        if (previous == target || projects.Length == 0)
            return [];

        var scope = new UpgradeDependencies(root, null);
        var owned = projects.Select(p => p.FullName).ToHashSet(Paths);
        var inherited = new HashSet<string>(Paths);
        foreach (var project in projects)
        {
            if (scope.Nearest(project, "Directory.Build.props") == null)
                continue;
            if (scope.Frameworks(project, out var owner).Contains(previous) && !Paths.Equals(owner, project.FullName))
                inherited.Add(owner);
        }
        if (inherited.Count == 0)
            return [];

        // A shared props change must not retarget a project outside the upgrade.
        foreach (var other in files.Where(f => f.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) && !owned.Contains(f.FullName)))
        {
            var props = scope.Nearest(other, "Directory.Build.props");
            if (inherited.Contains(props) && scope.Load(other.FullName).SelectSingleNode(
                    "/Project/PropertyGroup[not(@Condition)]/TargetFramework[not(@Condition)]") == null)
                throw new CliException(string.Format(CliMessages.UpgradeConflict,
                    root.FileSystem.Path.GetRelativePath(root.FullName, props),
                    root.FileSystem.Path.GetRelativePath(root.FullName, other.FullName)));
        }
        return files.Where(f => inherited.Contains(f.FullName));
    }

    internal static void Apply(IDirectoryInfo projectRoot, IEnumerable<IFileInfo> projects, NuGetVersion target,
        Func<IFileInfo, bool, int> restore = null, IEnumerable<IFileInfo> frameworkChanges = null,
        string previousFramework = null, UpgradeReport report = null, IEnumerable<IFileInfo> stagedFiles = null,
        IReadOnlySet<string> olderFrameworks = null)
    {
        var upgrade = new UpgradeDependencies(projectRoot, report, olderFrameworks);
        upgrade.Run(projects, target, restore ?? Restore, (frameworkChanges ?? []).Select(f => f.FullName).ToHashSet(Paths),
            previousFramework, stagedFiles ?? []);
    }

    private void Run(IEnumerable<IFileInfo> projects, NuGetVersion target, Func<IFileInfo, bool, int> restore,
        HashSet<string> frameworkChanges, string previousFramework, IEnumerable<IFileInfo> stagedFiles)
    {
        var affected = new List<IFileInfo>();
        var consumers = new List<IFileInfo>();
        var checkedProjects = new HashSet<string>(Paths);
        foreach (var project in projects)
        {
            var text = fs.File.ReadAllText(project.FullName);
            if (text.Contains("<%="))
                continue;

            var document = Load(project.FullName, text);
            var independent = References(project).Concat(document.GetElementsByTagName("Reference").OfType<XmlElement>())
                .Select(item => item.GetAttribute("Include").Split(',')[0]).Where(IsIndependent).Distinct(PackageIds);
            foreach (var id in independent)
            {
                var relative = fs.Path.GetRelativePath(root.FullName, project.FullName);
                var packageId = id.Length <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? id : null;
                report?.Review("INDEPENDENT_DEPENDENCY", relative, packageId);
                Log.Warning(string.Format(CliMessages.UpgradeDependencyReview, packageId ?? "Cmf.Common.*", relative, target));
            }

            var frameworks = Frameworks(project, out var frameworkFile);
            // A partially upgraded repository may already declare the target MES version.
            // Preserve a custom TFM rather than guessing which baseline it came from.
            if (frameworks is [string framework] && olderFrameworks?.Contains(framework) == true)
            {
                var relative = fs.Path.GetRelativePath(root.FullName, project.FullName);
                report?.Review("TARGET_FRAMEWORK", relative, framework);
                Log.Warning(string.Format(CliMessages.UpgradeFrameworkReview, relative, framework, target));
            }
            if (frameworkChanges.Contains(frameworkFile))
            {
                changedProjects.Add(project.FullName);
                if (previousFramework != null)
                    CheckFrameworkChange(project, previousFramework, frameworks);
            }

            var products = References(project).Where(item => IsProduct(item.GetAttribute("Include"))).ToArray();
            if (products.Length == 0)
            {
                consumers.Add(project);
                continue;
            }

            CheckReferences(project, checkedProjects);
            affected.Add(project);
            foreach (var tfm in frameworks)
            {
                foreach (var product in products.Where(item => Applies(item, tfm, project)))
                    Raise(project, product, target, tfm);
            }
        }

        // A project outside the selected packages can share a central pin or depend on an upgraded project.
        // Only inspect the staged inventory. Never run restore on these projects.
        var owned = affected.Concat(consumers).Select(p => p.FullName).ToHashSet(Paths);
        var external = stagedFiles.Where(f => f.Extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            && !owned.Contains(f.FullName) && !fs.File.ReadAllText(f.FullName).Contains("<%=")).ToArray();
        bool HasLock(IFileInfo project) => fs.File.Exists(fs.Path.Combine(project.DirectoryName, "packages.lock.json"));
        CliException Conflict(string source, IFileInfo project) => new(string.Format(CliMessages.UpgradeConflict,
            source, fs.Path.GetRelativePath(root.FullName, project.FullName)));

        // A downgrade (NU1605) can make restore fail, but NuGet still writes the dependency graph.
        // Re-evaluate after edits, including other projects sharing the same central version.
        int remaining = affected.Sum(project => References(project).Count());
        while (affected.Count != 0)
        {
            if (changedCentralVersions.Any(pin => changed.Contains(pin.OwnerDocument)) &&
                external.FirstOrDefault(UsesChangedCentralVersion) is { } shared)
                throw Conflict("Directory.Packages.props", shared);
            SaveChanges();
            CliException failure = null;
            foreach (var project in affected)
            {
                var exit = restore(project, false);
                var assets = fs.Path.Combine(project.DirectoryName, "obj", "project.assets.json");
                if (!fs.File.Exists(assets))
                    throw RestoreError(project, exit);

                var graph = JObject.Parse(fs.File.ReadAllText(assets));
                if (exit != 0)
                {
                    var codes = graph["logs"]?.Select(log => (string)log["code"]).Distinct() ?? [];
                    failure ??= RestoreError(project, string.Join(", ", codes.Prepend(exit.ToString())));
                }
                CheckTargets(project, graph);
            }

            if (changed.Count == 0)
            {
                if (failure != null)
                    throw failure;
                break;
            }
            if (remaining-- == 0)
                throw RestoreError(affected[0], "NU1605");
        }

        // Project locks include transitive dependencies. Restore consumers once, after central versions converge.
        if (changedCentralVersions.Count > 0)
        {
            foreach (var project in affected.Concat(consumers))
                if (UsesChangedCentralVersion(project))
                    changedProjects.Add(project.FullName);
        }
        if (changedProjects.Count > 0 && (consumers.Count > 0 || external.Any(HasLock)))
        {
            var dependents = affected.Concat(consumers).Concat(external)
                .SelectMany(project => ProjectReferences(project).Select(reference => (reference.Path, project.FullName)))
                .ToLookup(edge => edge.Path, edge => edge.FullName, Paths);
            var pending = new Queue<string>(changedProjects);
            while (pending.TryDequeue(out var path))
                foreach (var dependent in dependents[path])
                    if (changedProjects.Add(dependent))
                        pending.Enqueue(dependent);
            if (external.FirstOrDefault(p => changedProjects.Contains(p.FullName) && HasLock(p)) is { } dependentProject)
                throw Conflict("ProjectReference", dependentProject);
        }
        foreach (var project in consumers.Where(project => changedProjects.Contains(project.FullName)))
        {
            CheckReferences(project, checkedProjects);
            var exit = restore(project, false);
            if (exit != 0)
                throw RestoreError(project, exit);
            affected.Add(project);
        }

        foreach (var project in affected.Where(HasLock))
        {
            var exit = restore(project, true);
            if (exit != 0)
                throw RestoreError(project, exit);
        }
    }

    private void CheckTargets(IFileInfo project, JObject graph)
    {
        if (graph["targets"] is not JObject targets || !targets.HasValues)
            throw RestoreError(project, "project.assets.json");

        var direct = References(project).ToLookup(item => item.GetAttribute("Include"), PackageIds);
        foreach (var framework in targets.Properties())
        {
            var name = framework.Name.Split('/')[0];
            var tfm = (string)graph["project"]?["frameworks"]?[name]?["targetAlias"] ?? name;
            var packages = ((JObject)framework.Value).Properties().Where(p => (string)p.Value["type"] == "package")
                .ToDictionary(p => p.Name.Split('/')[0], p => p, PackageIds);
            var pending = new Queue<string>();
            foreach (var group in direct.Where(group => IsProduct(group.Key)))
            {
                foreach (var item in group.Where(item => Applies(item, tfm, project)))
                {
                    var pin = VersionNode(project, item, tfm);
                    if (!NuGetVersion.TryParse(pin.InnerText, out var expected))
                        throw Unsupported(project, group.Key);
                    if (!packages.TryGetValue(group.Key, out var package) || !NuGetVersion.Parse(package.Name.Split('/')[1]).Equals(expected))
                        throw new CliException(string.Format(CliMessages.UpgradeDependencyMissing, group.Key, expected, project.FullName, tfm));
                    pending.Enqueue(group.Key);
                }
            }

            // Follow only edges reachable from Product. Unrelated packages cannot impose new pins.
            var seen = new HashSet<string>(PackageIds);
            while (pending.TryDequeue(out var id))
            {
                if (!seen.Add(id) || !packages.TryGetValue(id, out var package) ||
                    package.Value["dependencies"] is not JObject dependencies)
                    continue;

                foreach (var edge in dependencies.Properties())
                {
                    pending.Enqueue(edge.Name);
                    foreach (var item in direct[edge.Name].Where(item => Applies(item, tfm, project)))
                    {
                        if (!VersionRange.TryParse((string)edge.Value, out var range))
                            throw Unsupported(project, edge.Name);
                        var version = Raise(project, item, range.IsMinInclusive && !IsIndependent(edge.Name) ? range.MinVersion : null, tfm);
                        if (!range.Satisfies(version))
                            throw new CliException(string.Format(CliMessages.UpgradeDependencyMissing, edge.Name, range, project.FullName, tfm));
                        if (changed.Count == 0 && (!packages.TryGetValue(edge.Name, out var resolved)
                            || !range.Satisfies(NuGetVersion.Parse(resolved.Name.Split('/')[1]))))
                            throw new CliException(string.Format(CliMessages.UpgradeDependencyMissing, edge.Name, range, project.FullName, tfm));
                    }
                }
            }
        }
    }

    private NuGetVersion Raise(IFileInfo project, XmlElement item, NuGetVersion floor, string tfm)
    {
        var pin = VersionNode(project, item, tfm);
        if (!NuGetVersion.TryParse(pin.InnerText, out var current))
            throw Unsupported(project, item.GetAttribute("Include"));
        if (floor == null || current >= floor)
            return current;

        pin.InnerText = VersionUtilities.GetVersionText(floor);
        changed.Add(pin.OwnerDocument);
        changedProjects.Add(project.FullName);
        if (pin.OwnerDocument != item.OwnerDocument)
            changedCentralVersions.Add(pin is XmlAttribute attribute ? attribute.OwnerElement : (XmlElement)pin.ParentNode);
        return floor;
    }

    private string[] Frameworks(IFileInfo project, out string frameworkFile)
    {
        const string query = "PropertyGroup/TargetFrameworks | PropertyGroup/TargetFramework";
        frameworkFile = project.FullName;
        var frameworks = Load(frameworkFile).DocumentElement.SelectSingleNode(query);
        if (frameworks == null && Nearest(project, "Directory.Build.props") is string props)
        {
            frameworkFile = props;
            frameworks = Load(props).DocumentElement.SelectSingleNode(query);
        }
        return frameworks?.InnerText.Split(';', StringSplitOptions.TrimEntries) ?? [null];
    }

    // Restore cannot report a missing dependency when a TFM condition has stopped including it.
    private void CheckFrameworkChange(IFileInfo project, string previous, string[] frameworks)
    {
        static bool DependsOnFramework(XmlElement item)
        {
            for (var node = item; node != null; node = node.ParentNode as XmlElement)
                if (node.GetAttribute("Condition").Contains("$(TargetFramework)", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        foreach (var group in References(project).GroupBy(item => item.GetAttribute("Include"), PackageIds))
        {
            if (group.Any(item => DependsOnFramework(item) && Applies(item, previous, project)) &&
                !group.Any(item => frameworks.Any(tfm => Applies(item, tfm, project))))
                throw new CliException(string.Format(CliMessages.UpgradeConflict, group.Key,
                    fs.Path.GetRelativePath(root.FullName, project.FullName)));
        }
    }

    private bool UsesChangedCentralVersion(IFileInfo project)
    {
        if (changedCentralVersions.Count == 0 || Nearest(project, "Directory.Packages.props") is not string path ||
            !documents.TryGetValue(path, out var central))
            return false;

        var tfms = Frameworks(project, out _);
        var versions = changedCentralVersions.Where(x => x.OwnerDocument == central)
            .ToLookup(x => x.GetAttribute("Include"), PackageIds);
        return References(project).Where(item => LocalVersion(item) == null)
            .Any(item => versions[item.GetAttribute("Include")].Any(pin =>
                tfms.Any(tfm => Applies(item, tfm, project) && Applies(pin, tfm, project))));
    }

    private string Nearest(IFileInfo project, string name)
    {
        for (var dir = project.Directory; dir != null; dir = dir.Parent)
        {
            var path = fs.Path.Combine(dir.FullName, name);
            if (fs.File.Exists(path))
                return path;
            if (Paths.Equals(dir.FullName, root.FullName))
                break;
        }
        return null;
    }

    private static XmlNode LocalVersion(XmlElement item) =>
        item.GetAttributeNode("VersionOverride") ?? (XmlNode)item["VersionOverride"]
        ?? item.GetAttributeNode("Version") ?? (XmlNode)item["Version"];

    private XmlNode VersionNode(IFileInfo project, XmlElement item, string tfm)
    {
        var id = item.GetAttribute("Include");
        var pin = LocalVersion(item);
        if (pin == null && Nearest(project, "Directory.Packages.props") is string path)
        {
            var definitions = Load(path).GetElementsByTagName("PackageVersion").OfType<XmlElement>()
                .Where(x => PackageIds.Equals(x.GetAttribute("Include"), id) && Applies(x, tfm, project)).ToArray();
            if (definitions.Length == 1)
                pin = definitions[0].GetAttributeNode("Version") ?? (XmlNode)definitions[0]["Version"];
        }
        if (pin == null || pin is XmlElement element && element.HasAttribute("Condition"))
            throw Unsupported(project, id);
        return pin;
    }

    // Only map conditions whose scope can be determined from the restored target unambiguously.
    private static bool Applies(XmlElement item, string tfm, IFileInfo project)
    {
        for (var node = item; node != null; node = node.ParentNode as XmlElement)
        {
            if (!node.HasAttribute("Condition"))
                continue;
            var parts = node.GetAttribute("Condition").Split("==", StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Trim('\'', '"') != "$(TargetFramework)" ||
                parts[1].Any(char.IsWhiteSpace) || parts[1].Contains('$') || tfm == null || tfm.Contains('$'))
                throw Unsupported(project, item.GetAttribute("Include"));
            if (!string.Equals(parts[1].Trim('\'', '"'), tfm, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private IEnumerable<XmlElement> References(IFileInfo project) =>
        Load(project.FullName).GetElementsByTagName("PackageReference").OfType<XmlElement>().Where(x => x.HasAttribute("Include"));

    private IEnumerable<(string Include, string Path)> ProjectReferences(IFileInfo project)
    {
        foreach (XmlElement reference in Load(project.FullName).GetElementsByTagName("ProjectReference"))
        {
            var include = reference.GetAttribute("Include");
            yield return (include, fs.Path.GetFullPath(include.Replace('\\', '/'), project.DirectoryName));
        }
    }

    private void CheckReferences(IFileInfo project, HashSet<string> visited)
    {
        if (!visited.Add(project.FullName))
            return;
        foreach (var (include, path) in ProjectReferences(project))
        {
            var relative = fs.Path.GetRelativePath(root.FullName, path);
            if (fs.Path.IsPathRooted(relative) || relative.Split(fs.Path.DirectorySeparatorChar)[0] == ".." || !fs.File.Exists(path))
                throw new CliException(string.Format(CliMessages.UpgradeDependencyOutsideProject, project.FullName, include));
            CheckReferences(fs.FileInfo.New(path), visited);
        }
    }

    private XmlDocument Load(string path, string text = null)
    {
        if (!documents.TryGetValue(path, out var document))
        {
            document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            document.LoadXml(text ?? fs.File.ReadAllText(path));
            documents.Add(path, document);
        }
        return document;
    }

    private void SaveChanges()
    {
        foreach (var (path, document) in documents.Where(entry => changed.Contains(entry.Value)))
        {
            var bom = fs.File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble);
            fs.File.WriteAllText(path, document.OuterXml, new UTF8Encoding(bom));
        }
        changed.Clear();
    }

    private static int Restore(IFileInfo project, bool locked)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = project.DirectoryName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "restore", project.FullName, "--no-dependencies", "--verbosity", "quiet",
                locked ? "--locked-mode" : "--force-evaluate" }
        };
        if (!locked)
            start.ArgumentList.Add("-p:RestoreLockedMode=false");
        try
        {
            using var process = Process.Start(start);
            // Avoid logging feed URLs or an expected downgrade during the first restore.
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            process.WaitForExit();
            System.Threading.Tasks.Task.WaitAll(output, error);
            return process.ExitCode;
        }
        catch (Win32Exception error)
        {
            throw RestoreError(project, error.Message);
        }
    }

    private static CliException Unsupported(IFileInfo project, string id) =>
        new(string.Format(CliMessages.UpgradeDependencyUnsupported, id, project.FullName));

    private static CliException RestoreError(IFileInfo project, object error) =>
        new(string.Format(CliMessages.UpgradeDependencyRestore, project.FullName, error));
}
