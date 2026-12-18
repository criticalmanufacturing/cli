using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Cmf.CLI.Core;

namespace Cmf.CLI.Utilities;

/// <summary>Resolves portal IDs and old asset paths against the planned, case-correct MkDocs tree.</summary>
internal sealed class HelpLinks
{
    private const string AreaPrefix = "cmf-docs-area-";
    internal static readonly string[] TemplateSections = ["faq", "userguide", "techspec", "releasenotes"];
    private readonly string packageId;
    private readonly Dictionary<string, string> files;
    private readonly HashSet<string> areas;
    private readonly Dictionary<string, string> targets;
    private readonly Dictionary<string, string> stems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> routes = new(StringComparer.OrdinalIgnoreCase);

    // Match code first so examples containing Markdown or HTML remain literal.
    private static readonly Regex Content = new(
        """(?m)^[ \t]*(?<fence>```+|~~~+)[^\n]*\n[\s\S]*?(?:^[ \t]*\k<fence>[ \t]*\r?$|\z)|`+[^`\n]*`+""" +
        """|(?<prefix>!?\[(?:[^\[\]\n]|\[[^\]\n]*\])*\]\(\s*)(?<url>[^\s)]+)(?<suffix>(?:\s+"[^"]*")?\s*\))""" +
        """|(?<prefix><(?:img|a|source|video)\b[^>]*?\b(?:src|href)\s*=\s*["'])(?<url>[^"']+)(?<suffix>["'])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3));

    internal int Unresolved { get; private set; }

    internal HelpLinks(Dictionary<string, string> files, string packageId = null)
    {
        this.files = files;
        this.packageId = packageId;
        areas = files.Keys.Select(key => key[..key.IndexOf('/')]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        targets = files.Values.Distinct().ToDictionary(path => path, StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets.Keys.Where(path => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
        {
            string route = target.EndsWith("/index.md", StringComparison.OrdinalIgnoreCase) ? target[..^9] : target[..^3];
            if (!routes.TryAdd(route, target))
            {
                throw new CliException(string.Format(CliMessages.HelpCollision, route));
            }
            var stem = route[(route.LastIndexOf('/') + 1)..];
            if (!stems.TryAdd(stem, target))
            {
                stems[stem] = null; // A short ID is safe only when unique.
            }
        }
        // The MES 12 scaffold supplies these pages even before the Angular menu is generated.
        foreach (var section in TemplateSections)
        {
            routes.TryAdd(section, section + "/index.md");
        }
    }

    internal static string StripPrefix(string segment, string area, string packageId)
    {
        var prefix = area.StartsWith(AreaPrefix, StringComparison.OrdinalIgnoreCase) ? area[AreaPrefix.Length..] : area;
        if (segment.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith(prefix.Replace('-', '.') + ".", StringComparison.OrdinalIgnoreCase))
        {
            return segment[(prefix.Length + 1)..];
        }
        if (packageId != null && (segment.StartsWith(packageId + ".", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith(packageId.Replace('.', '-') + ".", StringComparison.OrdinalIgnoreCase)))
        {
            return segment[(packageId.Length + 1)..];
        }
        return segment;
    }

    internal string Convert(string text, string original, string target)
    {
        var result = Content.Replace(text, match =>
        {
            var url = match.Groups["url"].Value;
            if (url.Length == 0 || url.StartsWith("//", StringComparison.Ordinal) || url[0] is '#' or '?'
                || url.StartsWith("/Administration/", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("/LandingPage/", StringComparison.OrdinalIgnoreCase)
                || !url.StartsWith('/') && Uri.TryCreate(url, UriKind.Absolute, out _))
            {
                return match.Value;
            }

            var split = url.IndexOfAny(['#', '?']);
            var path = Uri.UnescapeDataString(split < 0 ? url : url[..split]).Replace('\\', '/');
            var destination = Resolve(original, path);
            if (destination == null)
            {
                Unresolved++;
                Log.Warning(string.Format(CliMessages.HelpUnresolved, target, url));
                return match.Value;
            }
            // MkDocs rewrites Markdown links, but raw HTML is relative to the published page.
            var relative = match.Groups["prefix"].Value.StartsWith('<')
                ? Relative(PublishedPath(target), PublishedPath(destination))
                : Relative(target, destination);
            return match.Groups["prefix"].Value + relative + (split < 0 ? "" : url[split..]) + match.Groups["suffix"].Value;
        });
        // mkdocs-alias runs before Markdown parsing, including in fenced Mermaid and image labels.
        // Its escape is removed by the plugin before the Markdown renderer sees the original text.
        result = Regex.Replace(result, @"(?<!\\)\[\[(?=[^\]]+\]\])", @"\[[", RegexOptions.None, TimeSpan.FromSeconds(2));
        return ProtectMacros(result, original);
    }

    private string Resolve(string original, string path)
    {
        if (path == "/")
        {
            return "index.md";
        }
        string area = original[..original.IndexOf('/')];
        if (!path.StartsWith('/') && !path.Contains('>'))
        {
            var segments = original.Split('/').SkipLast(1).ToList();
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "..")
                {
                    if (segments.Count <= 1)
                    {
                        return null;
                    }
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (part != ".")
                {
                    segments.Add(part);
                }
            }
            var local = Lookup(string.Join('/', segments));
            if (local != null || path.Split('/').Contains(".."))
            {
                return local;
            }
            return Lookup(area + "/" + path);
        }

        var nodes = path.Split(['/', '>'], StringSplitOptions.RemoveEmptyEntries);
        if (nodes.Length == 0)
        {
            return null;
        }
        if (nodes.Length > 1 && (area.Equals(AreaPrefix + nodes[0].Replace('.', '-'), StringComparison.OrdinalIgnoreCase)
            || areas.Contains(AreaPrefix + nodes[0])))
        {
            area = AreaPrefix + nodes[0].Replace('.', '-');
            nodes = nodes[1..];
        }
        nodes = nodes.Select(part => StripPrefix(part, area, packageId)).ToArray();
        var keyPath = string.Join('/', nodes);
        if (targets.TryGetValue(keyPath, out var exact))
        {
            return exact;
        }
        if (nodes[^1].EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            nodes[^1] = nodes[^1][..^3];
        }
        if (routes.TryGetValue(string.Join('/', nodes), out var route))
        {
            return route;
        }
        if (!path.Contains('>') && nodes[^1].Contains('.'))
        {
            return Unique(targets.Keys.Where(t => t.EndsWith("/" + keyPath, StringComparison.OrdinalIgnoreCase)));
        }

        var last = nodes[^1];
        if (stems.TryGetValue(last, out var unique) && unique != null)
        {
            return unique;
        }

        // Portal IDs can omit intermediate levels, sorting prefixes or the suffix of a feature folder.
        var candidates = routes.Where(entry =>
        {
            var parts = entry.Key.Split('/');
            if (parts.Length == nodes.Length && parts.Zip(nodes).All(pair =>
                pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)
                || pair.First.StartsWith(pair.Second + "-", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
            return parts[^1].EndsWith("_" + last, StringComparison.OrdinalIgnoreCase)
                || nodes.Length > 1 && parts[0].Equals(nodes[0], StringComparison.OrdinalIgnoreCase)
                    && parts[^1].Equals(last, StringComparison.OrdinalIgnoreCase);
        });
        return Unique(candidates.Select(candidate => candidate.Value));
    }

    private string Lookup(string key) => files.GetValueOrDefault(key) ?? files.GetValueOrDefault(key + ".md")
        ?? files.GetValueOrDefault(key + "/index.md");

    private static string PublishedPath(string path)
    {
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }
        return path == "index.md" || path.EndsWith("/index.md", StringComparison.OrdinalIgnoreCase)
            ? path[..^3] + ".html" : path[..^3] + "/index.html";
    }

    private static string Unique(IEnumerable<string> candidates)
    {
        var matches = candidates.Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string Relative(string source, string destination)
    {
        var from = source.Split('/');
        var to = destination.Split('/');
        int common = 0;
        while (common < Math.Min(from.Length, to.Length) - 1 && from[common] == to[common])
        {
            common++;
        }
        return string.Concat(Enumerable.Repeat("../", from.Length - 1 - common))
            + string.Join('/', to.Skip(common).Select(Uri.EscapeDataString));
    }

    private static string ProtectMacros(string text, string original)
    {
        if (!text.Contains("{{") && !text.Contains("{%") && !text.Contains("{#"))
        {
            return text;
        }

        const string setting = "render_macros: false";
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        if (!text.StartsWith("---" + newline, StringComparison.Ordinal))
        {
            return $"---{newline}{setting}{newline}---{newline}{newline}{text}";
        }

        var end = Regex.Match(text, @"(?m)(?<=\n)(?:---|\.\.\.)[ \t]*\r?$");
        if (!end.Success)
        {
            throw new CliException(string.Format(CliMessages.HelpFrontMatter, original));
        }
        var header = text[..end.Index];
        var existing = Regex.Match(header, @"(?m)^render_macros:[^\r\n]*");
        return existing.Success
            ? text.Remove(existing.Index, existing.Length).Insert(existing.Index, setting)
            : text.Insert(end.Index, setting + newline);
    }
}
