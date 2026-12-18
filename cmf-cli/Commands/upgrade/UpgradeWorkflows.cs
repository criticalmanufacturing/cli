using Cmf.CLI.Core;
using Cmf.CLI.Core.Enums;
using Cmf.CLI.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.RegularExpressions;

namespace Cmf.CLI.Commands;

/// <summary>Migrates exported controller groups in an isolated copy, using the Product migration tool.</summary>
internal sealed class UpgradeWorkflows(IFileSystem fs, Func<IDirectoryInfo, string, string[], string> capture = null,
    UpgradeReport report = null)
{
    private const string Controller = "<DM>AutomationController";
    private const string Workflows = "AutomationControllerWorkflow";
    private const string Scope = "@criticalmanufacturing/";
    private readonly Func<IDirectoryInfo, string, string[], string> run = capture ?? UpgradeNpm.Capture;

    internal void Plan(List<Action> migrations, UpgradeWorkspace workspace, IFileInfo file, JObject package,
        NuGetVersion target, Uri registry, string manifest, NuGetVersion source)
    {
        if (package.GetValue("contentToPack", StringComparison.OrdinalIgnoreCase) is not JArray content)
            return;

        var data = new HashSet<string>();
        var workflows = new HashSet<string>();
        foreach (var entry in content.OfType<JObject>())
        {
            if (!Enum.TryParse<ContentType>((string)entry.GetValue("contentType", StringComparison.OrdinalIgnoreCase), true, out var type) ||
                type is not (ContentType.MasterData or ContentType.AutomationWorkFlows))
                continue;
            var pattern = ((string)entry.GetValue("source", StringComparison.OrdinalIgnoreCase))?.Replace('\\', '/').TrimEnd('*', '/');
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Split('/').Contains(".."))
                throw Failed(fs.Path.GetRelativePath(workspace.Root.FullName, file.FullName));

            // Previous releases can still own deployed controllers in versioned MasterData folders.
            if (type == ContentType.MasterData && pattern.EndsWith("/$(version)", StringComparison.Ordinal))
            {
                var parent = workspace.Resolve(file.DirectoryName, pattern[..^"/$(version)".Length]);
                if (fs.Directory.Exists(parent))
                    data.UnionWith(fs.Directory.EnumerateDirectories(parent).Where(dir => NuGetVersion.TryParse(fs.Path.GetFileName(dir), out _)));
                continue;
            }
            var path = workspace.Resolve(file.DirectoryName, pattern.Replace("$(version)", (string)package.GetValue("version", StringComparison.OrdinalIgnoreCase)));
            if (fs.Directory.Exists(path))
                (type == ContentType.MasterData ? data : workflows).Add(path);
        }

        foreach (var folder in data.Order(StringComparer.Ordinal))
        {
            var files = new Dictionary<string, string>();
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in fs.Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.Ordinal))
            {
                var text = fs.File.ReadAllText(path);
                if (!text.Contains("AutomationController") && !text.Contains("AutomationWorkflow"))
                    continue;

                var location = fs.Path.GetRelativePath(workspace.Root.FullName, path);
                var document = Read(path, location);
                if (Rows(document["<DM>AutomationWorkflow"] ?? document["AutomationWorkflow"]).Any())
                {
                    report?.Review("IOT_STANDALONE", location);
                    Log.Warning(string.Format(CliMessages.UpgradeWorkflowReview, location));
                }
                if (report != null && source == target)
                    continue;
                var entries = Rows(document[Workflows]).ToArray();
                if (entries.Length == 0 && !Rows(document[Controller]).Any())
                    continue;

                files[path] = fs.Path.Combine("masterdata", fs.Path.GetFileName(path));
                if (entries.Length > 0)
                    expected.Add(fs.Path.GetFileName(path));
                foreach (var entry in entries)
                {
                    if (entry["IsFile"]?.ToString().ToLowerInvariant() is not ("yes" or "true"))
                        continue;
                    var relative = ((string)entry["Workflow"])?.Replace('\\', '/');
                    if (relative?.StartsWith("mdfile://", StringComparison.Ordinal) == true)
                        relative = relative["mdfile://".Length..];
                    if (string.IsNullOrWhiteSpace(relative) || fs.Path.IsPathRooted(relative) || relative.Split('/').Contains("..") || relative.Contains(':') ||
                        !relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        throw Failed(location);
                    var matches = workflows.Select(home => workspace.Resolve(home, relative)).Where(fs.File.Exists).ToArray();
                    if (matches.Length != 1)
                        throw Failed(location);
                    files[matches[0]] = fs.Path.Combine("workflows", relative);
                }
            }

            if (files.Count == 0)
                continue;
            UpgradeNpm.ValidateRegistry(registry);
            var locationOfGroup = fs.Path.GetRelativePath(workspace.Root.FullName, folder);
            migrations.Add(() => Migrate(workspace, locationOfGroup, files, expected, target, registry.AbsoluteUri,
                manifest, source.Major < 12 && target.Major >= 12));
        }
    }

    private void Migrate(UpgradeWorkspace workspace, string folder, Dictionary<string, string> files,
        HashSet<string> expected, NuGetVersion target, string registry, string manifest, bool checkBundledTasks)
    {
        var work = fs.Directory.CreateDirectory(fs.Path.Join(workspace.Root.Parent.FullName, Guid.NewGuid().ToString("N")));
        fs.Directory.CreateDirectory(fs.Path.Join(work.FullName, "workflows"));
        foreach (var (original, relative) in files)
        {
            var copy = fs.Path.Join(work.FullName, relative);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(copy));
            fs.File.Copy(original, copy);
        }

        var version = VersionUtilities.GetVersionText(target);
        var args = new List<string>
        {
            "--yes", "--registry", registry, $"{Scope}connect-iot-workflow-migration-tool@{version}",
            "./masterdata", "--workflowsFolder", "./workflows", "--version", version, "--registry", registry
        };
        var versions = run(work, "npm", ["view", Scope + "connect-iot-controller", "versions", "--json", "--registry", registry]);
        if (JArray.Parse(versions).Values<string>().Contains(version))
            args.AddRange(["--controllerVersion", version]);
        if (manifest != null)
            args.AddRange(["--manifest", manifest]);

        var output = run(work, "npx", args.ToArray());
        VerifyOutput(output, folder, expected);

        // Only merge the original input files. The tool can rewrite JSON even when nothing changed.
        var changes = new List<(string Original, JObject Migrated)>();
        foreach (var (original, relative) in files)
        {
            var location = fs.Path.GetRelativePath(workspace.Root.FullName, original);
            var migrated = Read(fs.Path.Join(work.FullName, relative), location);
            if (checkBundledTasks && Rows(migrated[Controller]).Any(HasBundledTasks))
            {
                report?.Block("IOT_BUNDLED_TASKS", location, null);
                throw Incomplete(location);
            }
            if (!JToken.DeepEquals(Read(original, location), migrated))
                changes.Add((original, migrated));
        }
        foreach (var (original, migrated) in changes)
            UpgradeBaseUtilities.SerializeWithOriginalIndentation(original, fs.File.ReadAllText(original), migrated, fs);
    }

    // Product can return zero for a partially migrated folder. Pair each success with its own file.
    private void VerifyOutput(string output, string folder, HashSet<string> expected)
    {
        const string start = "Migrating masterdata file:";
        const string success = "Migration completed successfully";
        string current = null;
        CliException incomplete = null;
        foreach (var line in Regex.Replace(output, @"\x1B\[[0-9;]*m", "").Split('\n'))
        {
            var marker = line.IndexOf(start, StringComparison.OrdinalIgnoreCase);
            if (marker >= 0)
            {
                var name = fs.Path.GetFileName(line[(marker + start.Length)..].Trim().Replace('\\', '/'));
                current = expected.Contains(name) ? name : null;
            }
            if (line.Contains("Error during migration") || line.Contains("Migration script execution failed") ||
                line.Contains("Failed to resolve/download package"))
                throw incomplete ?? Failed(current == null ? folder : fs.Path.Combine(folder, current));

            var missing = line.Contains("No metadata found");
            if (missing || line.Contains("contains v1 migration scripts"))
            {
                var location = current == null ? folder : fs.Path.Combine(folder, current);
                report?.Block(missing ? "IOT_MISSING_TASK_METADATA" : "IOT_UNSUPPORTED_SCRIPT", location,
                    TaskSubject(line, missing));
                incomplete ??= Incomplete(location);
            }
            if (current != null && line.Contains(success))
            {
                expected.Remove(current);
                // Diagnostics emitted on stderr can follow the last successful file in stdout.
                current = null;
            }
        }
        if (incomplete != null)
            throw incomplete;
        if (expected.Count != 0)
            throw Failed(fs.Path.Combine(folder, expected.Order(StringComparer.Ordinal).First()));
        if (!output.Contains(success))
            throw Failed(folder);
    }

    // Product output may contain registry data. Only retain an identifier from a known diagnostic.
    private static string TaskSubject(string line, bool missing)
    {
        const string identifier = @"'([A-Za-z_][A-Za-z0-9_-]{0,63})' in package '(?:@[A-Za-z0-9._-]{1,64}/)?[A-Za-z0-9._-]{1,214}'";
        var pattern = missing ? @"\bNo metadata found for (?:task|converter) " + identifier
            : @"\bTask " + identifier + @" contains v1 migration scripts\b";
        var match = Regex.Match(line, pattern);
        return match.Success ? match.Groups[1].Value : null;
    }

    // MES 12 removed these bundled Product packages. Independently installed task libraries remain valid.
    private static bool HasBundledTasks(JObject controller)
    {
        var packages = controller["TasksPackages"];
        if (packages?.Type == JTokenType.String)
        {
            var text = ((string)packages).Trim();
            try
            {
                packages = text.StartsWith('[') ? JArray.Parse(text) : new JArray(text.Split(',', StringSplitOptions.TrimEntries));
            }
            catch (JsonException)
            {
                return true;
            }
        }
        return packages is JArray items && items.Values<string>().Any(name => name != null && Regex.IsMatch(name,
            @"\A(?:@criticalmanufacturing/)?connect-iot-controller-engine-(?:core|mes|dataplatform|secsgem|opcua|oib|ipccfx|filedrivers|fujinexim|panacim|factoryautomation)-tasks\z"));
    }

    private JObject Read(string path, string location)
    {
        if (!fs.File.Exists(path))
            throw Failed(location);
        try { return UpgradeTemplates.Read(fs.FileInfo.New(path)); }
        catch (CliException) { throw Failed(location); }
    }

    private static IEnumerable<JObject> Rows(JToken token) => token switch
    {
        JObject map => map.Properties().Select(p => p.Value).OfType<JObject>(),
        JArray rows => rows.OfType<JObject>(),
        _ => []
    };

    private static CliException Failed(string path) => new(string.Format(CliMessages.UpgradeWorkflowFailed, path));
    private static CliException Incomplete(string path) => new(string.Format(CliMessages.UpgradeWorkflowIncomplete, path));
}
