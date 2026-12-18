using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using Cmf.CLI.Constants;
using Cmf.CLI.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Cmf.CLI.Utilities;

/// <summary>Plans the complete portal tree before resolving links or writing the new package.</summary>
internal sealed class HelpConversion
{
    private readonly IFileSystem fs;
    private readonly string source;
    private readonly string project;
    private readonly JObject manifest;
    private readonly Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> pages = new();
    private readonly Dictionary<string, string> targets = new(StringComparer.OrdinalIgnoreCase);
    private int excluded;

    internal bool IsMkDocs { get; }
    internal string Output { get; }
    internal string PackageId => (string)manifest["packageId"];
    internal string Version => (string)manifest["version"];

    internal HelpConversion(IFileSystem fileSystem, string source, string output, string project)
    {
        fs = fileSystem;
        this.source = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(source));
        this.project = project;
        if (!fs.Directory.Exists(this.source))
        {
            throw InvalidSource();
        }
        // A linked source can alias an output ancestor even when the absolute paths differ.
        for (var directory = fs.DirectoryInfo.New(this.source); directory != null; directory = directory.Parent)
        {
            CheckPath(directory);
        }
        var path = fs.Path.Combine(this.source, CliConstants.CmfPackageFileName);
        if (fs.File.Exists(path))
        {
            CheckPath(fs.FileInfo.New(path));
            manifest = ReadManifest(path);
            if (!string.Equals((string)manifest["packageType"], "Help", StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidSource();
            }
        }

        // Standalone MkDocs portals may have no package manifest or project configuration.
        IsMkDocs = HasMkDocsSite();
        if (IsMkDocs)
        {
            return;
        }
        if (manifest == null || !fs.Directory.Exists(fs.Path.Combine(this.source, "projects"))
            || string.IsNullOrWhiteSpace(Version) || Version.StartsWith("--", StringComparison.Ordinal))
        {
            throw InvalidSource();
        }
        ValidateName("packageId", PackageId);
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new CliException(CliMessages.HelpOutputRequired);
        }
        Output = fs.Path.TrimEndingDirectorySeparator(fs.Path.GetFullPath(output));
        var parent = fs.DirectoryInfo.New(Output).Parent;
        if (parent == null || !parent.Exists || fs.Directory.Exists(Output) || fs.File.Exists(Output))
        {
            throw InvalidOutput();
        }
        for (; parent != null; parent = parent.Parent)
        {
            if (parent.FullName.Equals(this.source, StringComparison.OrdinalIgnoreCase) || IsLink(parent))
            {
                throw InvalidOutput();
            }
        }

        ValidateName("--project-name", project);
        if (project.Equals("assets", StringComparison.OrdinalIgnoreCase)
            || project.StartsWith('.')
            || project.Equals("index.html", StringComparison.OrdinalIgnoreCase)
            || project.Equals("404.html", StringComparison.OrdinalIgnoreCase)
            || project.Equals("sitemap.xml", StringComparison.OrdinalIgnoreCase)
            || project.Equals("sitemap.xml.gz", StringComparison.OrdinalIgnoreCase)
            || project.Equals("index.md", StringComparison.OrdinalIgnoreCase))
        {
            throw new CliException(string.Format(CliMessages.HelpCollision, "docs/" + project));
        }
    }

    private bool HasMkDocsSite()
    {
        var config = new[] { "mkdocs.yml", "mkdocs.yaml" }
            .Select(name => fs.Path.Combine(source, name)).FirstOrDefault(fs.File.Exists);
        if (config == null)
        {
            return false;
        }
        CheckPath(fs.FileInfo.New(config));
        if (AssetFolders().Any())
        {
            throw new CliException(CliMessages.HelpMixedSource);
        }

        // Read only the site markers, without executing any MkDocs plugins or YAML tags.
        var lines = fs.File.ReadAllLines(config);
        string Setting(string key) => lines.FirstOrDefault(line => line.StartsWith(key + ":", StringComparison.Ordinal))
            ?[(key.Length + 1)..].Split('#', 2)[0].Trim().Trim('"', '\'');
        var folder = Setting("docs_dir") ?? "docs";
        if (string.IsNullOrWhiteSpace(Setting("site_name")) || string.IsNullOrWhiteSpace(folder)
            || fs.Path.IsPathRooted(folder))
        {
            throw new CliException(CliMessages.HelpIncompleteMkDocs);
        }
        var docs = fs.DirectoryInfo.New(source);
        foreach (var part in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }
            ValidateName("docs_dir", part);
            docs = fs.DirectoryInfo.New(fs.Path.Combine(docs.FullName, part));
            if (!docs.Exists)
            {
                throw new CliException(CliMessages.HelpIncompleteMkDocs);
            }
            CheckPath(docs);
        }
        if (docs.FullName == source || !EnumerateAssets(docs).Any(IsPage))
        {
            throw new CliException(CliMessages.HelpIncompleteMkDocs);
        }
        return true;
    }

    private JObject ReadManifest(string path)
    {
        using var reader = new JsonTextReader(fs.File.OpenText(path)) { DateParseHandling = DateParseHandling.None, CloseInput = true };
        return JObject.Load(reader);
    }

    private CliException InvalidOutput() => new(string.Format(CliMessages.HelpInvalidOutput, Output));
    private CliException InvalidSource() => new(string.Format(CliMessages.HelpInvalidSource, source));

    private void ValidateName(string field, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.StartsWith("--", StringComparison.Ordinal)
            || name.IndexOfAny(fs.Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['/', '\\', ':']) >= 0
            || name.Any(char.IsControl) || name.TrimEnd(' ', '.') != name)
        {
            throw new CliException(string.Format(CliMessages.HelpInvalidName, field, name));
        }
    }

    private IEnumerable<(string Area, IDirectoryInfo Assets)> AssetFolders()
    {
        var projects = fs.DirectoryInfo.New(fs.Path.Combine(source, "projects"));
        if (!projects.Exists)
        {
            yield break;
        }
        CheckPath(projects);
        foreach (var area in projects.GetDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            CheckPath(area);
            var assets = fs.DirectoryInfo.New(fs.Path.Combine(area.FullName, "assets"));
            if (assets.Exists)
            {
                yield return (area.Name, assets);
            }
        }
    }

    internal void Plan(string tenant)
    {
        foreach (var (area, assets) in AssetFolders())
        {
            MapArea(area, assets);
        }
        if (!targets.Keys.Any(IsPage))
        {
            throw InvalidSource();
        }

        if (targets.ContainsKey("assets"))
        {
            throw new CliException(string.Format(CliMessages.HelpCollision, "assets"));
        }
        var links = new HelpLinks(files, PackageId, tenant);
        if (!targets.ContainsKey("index.md"))
        {
            Log.Warning(CliMessages.HelpMissingHome);
        }
        foreach (var (target, original) in targets.Where(entry => IsPage(entry.Key)))
        {
            var text = fs.File.ReadAllText(SourcePath(original), new UTF8Encoding(false, true));
            pages[target] = links.Convert(text, original, target);
        }
        Log.Information(string.Format(CliMessages.HelpSummary, PackageId, pages.Count, targets.Count - pages.Count,
            excluded, links.Unresolved));
    }

    internal static bool IsPage(string path) => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".markdown", StringComparison.Ordinal) || path.EndsWith(".mdown", StringComparison.Ordinal)
        || path.EndsWith(".mkdn", StringComparison.Ordinal) || path.EndsWith(".mkd", StringComparison.Ordinal);
    private static bool IsLink(IFileSystemInfo item) => item.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static void CheckPath(IFileSystemInfo item)
    {
        if (IsLink(item) || item.Name.Contains('\\'))
        {
            throw new CliException(string.Format(CliMessages.HelpUnsafe, item.FullName));
        }
    }

    private static IEnumerable<string> EnumerateAssets(IDirectoryInfo folder, string prefix = "")
    {
        CheckPath(folder);
        foreach (var item in folder.GetFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (item is IDirectoryInfo child)
            {
                foreach (var path in EnumerateAssets(child, prefix + item.Name + "/"))
                {
                    yield return path;
                }
            }
            else
            {
                CheckPath(item);
                yield return prefix + item.Name;
            }
        }
    }

    private void MapArea(string area, IDirectoryInfo assets)
    {
        var paths = EnumerateAssets(assets).ToList();
        var sourcePages = paths.Where(IsPage).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                folders.Add(path[..i]);
            }
        }
        // Map generated landing pages first so a separate index can keep its own links.
        foreach (var path in paths.OrderBy(path => fs.Path.GetFileName(path) == "index.md"))
        {
            var name = fs.Path.GetFileName(path);
            if (name.EndsWith("_template", StringComparison.Ordinal))
            {
                var generated = path[..^"_template".Length] + ".md";
                if (name != "_template" && !sourcePages.Contains(generated))
                {
                    Log.Warning(string.Format(CliMessages.HelpMissingPage, area + "/" + path, generated));
                }
                excluded++;
                continue;
            }
            if (name == ".gitkeep" || name.Equals("__generatedMenuItems.json", StringComparison.OrdinalIgnoreCase))
            {
                excluded++;
                continue;
            }

            var parts = path.Split('/').Select(segment => HelpLinks.StripPrefix(segment, area, PackageId)).ToArray();
            foreach (var part in parts)
            {
                ValidateName("asset", part);
            }
            // Preserve complete filenames such as guide.md in an area named guide.
            if (parts[^1] != name && !parts[^1].Contains('.'))
            {
                parts[^1] = name;
            }
            var target = string.Join('/', parts);
            if (target.Equals("releasenotes/packagetemplate", StringComparison.OrdinalIgnoreCase))
            {
                excluded++;
                continue;
            }
            if (IsPage(path))
            {
                // MkDocs only recognizes the lowercase Markdown extension.
                var stem = target[..target.LastIndexOf('.')];
                target = folders.Contains(path[..path.LastIndexOf('.')]) || HelpLinks.TemplateSections.Contains(stem)
                    ? stem + "/index.md" : stem + fs.Path.GetExtension(target).ToLowerInvariant();
            }
            var original = area + "/" + path;
            if (name == "index.md" && targets.TryGetValue(target, out var previous)
                && IsLandingPage(area, path, previous))
            {
                // Only home pages have the same base directory for relative links.
                if (path == "index.md" && fs.File.ReadAllBytes(SourcePath(previous)).SequenceEqual(fs.File.ReadAllBytes(SourcePath(original))))
                {
                    files.Add(original, target);
                    excluded++;
                    continue;
                }
                target = target[..^name.Length] + "legacy-index.md";
                Log.Warning(string.Format(CliMessages.HelpSeparateIndex, original, target));
            }
            if (parts.Contains(".pages", StringComparer.OrdinalIgnoreCase) || !targets.TryAdd(target, original) || !files.TryAdd(original, target))
            {
                throw new CliException(string.Format(CliMessages.HelpCollision, target));
            }
        }
    }

    private static bool IsLandingPage(string area, string path, string previous)
    {
        if (path == "index.md")
        {
            return previous.StartsWith(area + "/", StringComparison.Ordinal)
                && previous.EndsWith(".index.md", StringComparison.Ordinal);
        }
        return previous == area + "/" + path[..^"/index.md".Length] + ".md";
    }

    private string SourcePath(string original)
    {
        int slash = original.IndexOf('/');
        return fs.Path.Combine(source, "projects", original[..slash], "assets", original[(slash + 1)..]);
    }

    internal void Write(string package)
    {
        var path = fs.Path.Combine(package, CliConstants.CmfPackageFileName);
        var template = ReadManifest(path);
        manifest["contentToPack"] = template["contentToPack"];
        manifest["targetLayer"] = template["targetLayer"];
        fs.File.WriteAllText(path, manifest.ToString(Formatting.Indented) + "\n");

        var docs = fs.Path.Combine(package, "docs", project);
        foreach (var (target, original) in targets)
        {
            var destination = fs.Path.Combine(docs, target);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(destination));
            if (pages.TryGetValue(target, out var text))
            {
                fs.File.WriteAllText(destination, text);
            }
            else
            {
                fs.File.Copy(SourcePath(original), destination);
            }
        }

        // Retain the scaffold's explicit ordering and let awesome-pages include custom sections.
        var navigation = fs.Path.Combine(docs, ".pages");
        var lines = fs.File.ReadAllLines(navigation).ToList();
        var last = lines.FindLastIndex(line => line.TrimStart().StartsWith("- ", StringComparison.Ordinal));
        lines.Insert(last + 1, "    - ...");
        fs.File.WriteAllLines(navigation, lines);
    }
}
