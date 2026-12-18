using Cmf.CLI.Core;
using Cmf.CLI.Utilities;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.RegularExpressions;

namespace Cmf.CLI.Commands;

/// <summary>Refresh existing npm locks once per install root, including hoisted IoT dependencies.</summary>
internal sealed class UpgradeNpmLocks(IDirectoryInfo root, NuGetVersion target, UpgradeReport report,
    Action<IDirectoryInfo, string, string[]> execute = null)
{
    internal sealed record Pin(string Section, string Name, string Spec, bool Changed, bool Managed);
    private sealed record Entry(string Member, Pin Pin);
    private readonly Dictionary<string, List<Entry>> groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> members = new(StringComparer.Ordinal);
    private readonly IFileSystem fs = root.FileSystem;
    private readonly string tag = GenericUtilities.GetNpmDistTag(target);

    internal void Add(IDirectoryInfo folder, IReadOnlyList<Pin> pins)
    {
        for (var dir = folder; dir != null; dir = dir.Parent)
        {
            var path = fs.Path.Join(dir.FullName, "package-lock.json");
            if (fs.File.Exists(path))
            {
                var member = fs.Path.GetRelativePath(dir.FullName, folder.FullName).Replace('\\', '/');
                if (member == ".")
                    member = "";
                // A parent lock does not own every package.json below it. Use npm's recorded
                // workspace membership rather than matching directories with a custom glob.
                if (member.Length > 0 && !Members(path).Contains(member))
                    return;
                if (!groups.TryGetValue(path, out var entries))
                    groups.Add(path, entries = []);
                entries.AddRange(pins.Select(pin => new Entry(member, pin)));
                return;
            }
            if (dir.FullName == root.FullName)
                break;
        }
    }

    private HashSet<string> Members(string path)
    {
        if (!members.TryGetValue(path, out var paths))
        {
            var packages = UpgradeTemplates.Read(fs.FileInfo.New(path))["packages"] as JObject;
            paths = packages?[""]?["workspaces"] == null ? [] : packages.Properties()
                .Select(p => p.Name).Where(name => !name.StartsWith("node_modules/", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            members.Add(path, paths);
        }
        return paths;
    }

    internal void Refresh()
    {
        foreach (var (path, entries) in groups)
        {
            report?.Enter("npm");
            var file = fs.FileInfo.New(path);
            var changed = entries.Where(e => e.Pin.Changed).ToArray();
            if (changed.Length > 0)
                Update(file, changed);
            if (!entries.Any(e => e.Pin.Managed))
                continue;
            var data = UpgradeTemplates.Read(file);
            foreach (var entry in entries.Where(e => e.Pin.Managed))
                Validate(file, data, entry);
        }
    }

    private void Update(IFileInfo file, Entry[] changed)
    {
        // npm install can keep the previous resolution even after a dist-tag changes.
        var tags = changed.Where(e => e.Pin.Spec == tag).Select(e => e.Pin.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (tags.Any(name => !Regex.IsMatch(name, @"\A(?:@criticalmanufacturing/|cmf-)[a-zA-Z0-9._-]+\z")))
            throw new CliException(string.Format(CliMessages.UpgradePackageInvalid, file.FullName));
        var arguments = new List<string> { tags.Length > 0 ? "update" : "install", "--package-lock-only",
            "--package-lock", "--ignore-scripts", "--no-audit", "--no-fund" };
        var workspaces = changed.Select(e => e.Member).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (workspaces.Any(m => m.Length > 0))
        {
            if (workspaces.Contains(""))
                arguments.Add("--include-workspace-root");
            arguments.AddRange(workspaces.Where(m => m.Length > 0).Select(m => "--workspace=./" + m));
        }
        arguments.AddRange(tags);
        (execute ?? UpgradeNpm.Run)(file.Directory, "npm", arguments.ToArray());
    }

    private void Validate(IFileInfo file, JObject data, Entry entry)
    {
        var (member, pin) = entry;
        var packages = data["packages"] as JObject;
        var key = "node_modules/" + pin.Name;
        var resolved = member.Length > 0 ? packages?[member + "/" + key] : null;
        resolved ??= packages?[key] ?? data["dependencies"]?[pin.Name];
        var version = (string)resolved?["version"];
        var spec = (string)packages?[member]?[pin.Section]?[pin.Name];
        if ((packages == null || spec == pin.Spec) && version != null &&
            (version == VersionUtilities.GetVersionText(target) || (pin.Spec == tag &&
                UpgradeNpm.Capture(file.Directory, "npm", "view", pin.Name + "@" + tag, "version").Trim() == version)))
            return;

        var relative = fs.Path.GetRelativePath(root.FullName, file.FullName);
        report?.Block("NPM_LOCK_MISMATCH", relative, pin.Name);
        throw new CliException(string.Format(CliMessages.UpgradeConflict, pin.Name, relative));
    }
}
