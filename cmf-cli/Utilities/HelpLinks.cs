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
    private readonly string tenant;
    private readonly Dictionary<string, string> files;
    private readonly HashSet<string> areas;
    private readonly Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> targets;
    private readonly Dictionary<string, string> routes = new(StringComparer.OrdinalIgnoreCase);

    // Match code first so examples containing Markdown or HTML remain literal.
    private static readonly Regex Content = new(
        """(?m)^[ \t]*(?<fence>```+|~~~+)[^\n]*\n[\s\S]*?(?:^[ \t]*\k<fence>[ \t]*\r?$|\z)|`+[^`\n]*`+""" +
        // Balance parentheses inside a URL so the final ')' closes the Markdown link.
        """|!?\[(?:[^\[\]\n]|\[[^\]\n]*\])*\]\(\s*""" +
        """(?:<(?<url>[^>\r\n]+)>|(?<url>(?:[^\s()]|(?<open>\()|(?<-open>\)))+(?(open)(?!))))""" +
        """(?:\s+(?:"[^"\n]*"|'[^'\n]*'|\([^\n)]*\)))?\s*\)""" +
        // Reference definitions share the destination between links and images. Skip footnotes.
        """|^ {0,3}\[(?!\^)[^\]\r\n]+\]:[ \t]*(?:<(?<url>[^>\r\n]+)>|(?<url>\S+))""" +
        """(?:[ \t]+(?:"[^"\n]*"|'[^'\n]*'|\([^\n)]*\)))?[ \t]*\r?$""" +
        """|<(?:img|a|source|video)\b[^>]*?\s(?:src|href)\s*=\s*["'](?<url>[^"']+)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3));

    internal int Unresolved { get; private set; }

    internal HelpLinks(Dictionary<string, string> files, string packageId = null, string tenant = null)
    {
        this.files = files;
        this.packageId = packageId;
        this.tenant = tenant;
        areas = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (original, target) in files)
        {
            var area = original[..original.IndexOf('/')];
            areas.Add(area);
            owners[target] = area;
        }

        // Include scaffold pages in the URL plan even when the source provides no replacement.
        targets = files.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var page in TemplateSections.Select(section => section + "/index.md").Append("index.md"))
        {
            if (targets.TryGetValue(page, out var existing) && existing != page)
            {
                throw new CliException(string.Format(CliMessages.HelpCollision, page));
            }
            targets.Add(page);
        }

        CheckFolders(targets);
        var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var url = PublishedPath(target);
            if (!published.Add(url))
            {
                throw new CliException(string.Format(CliMessages.HelpCollision, url));
            }
            if (url != target)
            {
                var route = url == "index.html" ? "" : url[..^"/index.html".Length];
                routes.Add(route, target);
            }
        }
        CheckFolders(published);
    }

    private static void CheckFolders(HashSet<string> paths)
    {
        foreach (var url in paths)
        {
            for (int i = url.IndexOf('/'); i >= 0; i = url.IndexOf('/', i + 1))
            {
                if (paths.Contains(url[..i]))
                {
                    throw new CliException(string.Format(CliMessages.HelpCollision, url[..i]));
                }
            }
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
        // Markdown rewrites can invalidate quoted YAML values or change metadata links.
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var end = text.StartsWith("---" + newline, StringComparison.Ordinal)
            ? Regex.Match(text, @"(?m)(?<=\n)(?:---|\.\.\.)[ \t]*\r?$")
            : null;
        var body = end?.Success == true ? end.Index + end.Length : 0;
        var result = Content.Replace(text[body..], match =>
        {
            var capture = match.Groups["url"];
            var url = capture.Value;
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
            var relative = match.Value.StartsWith('<')
                ? Relative(PublishedPath(target), PublishedPath(destination))
                : Relative(target, destination);
            var offset = capture.Index - match.Index;
            return match.Value[..offset] + relative + (split < 0 ? "" : url[split..]) + match.Value[(offset + url.Length)..];
        });
        // mkdocs-alias runs before Markdown parsing, including in fenced Mermaid and image labels.
        // Its escape is removed by the plugin before the Markdown renderer sees the original text.
        result = Regex.Replace(result, @"(?<!\\)\[\[(?=[^\]]+\]\])", @"\[[", RegexOptions.None, TimeSpan.FromSeconds(2));
        result = text[..body] + result;
        return ProtectMacros(result, original, newline, end);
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

        return ResolvePortal(area, path);
    }

    private string ResolvePortal(string area, string path)
    {
        var nodes = path.Split(['/', '>'], StringSplitOptions.RemoveEmptyEntries);
        if (nodes.Length == 0)
        {
            return null;
        }
        // The generator uses /area/section>topic. A '>' never separates the area from the section.
        bool qualified = false;
        if (nodes.Length > 1 && path.TrimStart('/').IndexOf('/') == nodes[0].Length)
        {
            // GenerateBasedOnTemplates can prefix every area with the same package or tenant.
            var generated = nodes[0].Equals(packageId?.Replace('.', '-'), StringComparison.OrdinalIgnoreCase)
                || nodes[0].Equals(packageId, StringComparison.OrdinalIgnoreCase)
                || nodes[0].Equals(tenant, StringComparison.OrdinalIgnoreCase);
            areas.TryGetValue(AreaPrefix + nodes[0].Replace('.', '-'), out var requestedArea);
            qualified = generated || requestedArea != null;
            if (qualified)
            {
                nodes = nodes[1..];
                if (generated && requestedArea != null && !area.Equals(requestedArea, StringComparison.OrdinalIgnoreCase))
                {
                    // A shared prefix is ambiguous. Only an unambiguous original path is safe.
                    var key = "/" + string.Join('/', nodes);
                    var local = Lookup(area + key);
                    var other = Lookup(requestedArea + key);
                    return local != null && other != null ? null : local ?? other;
                }
                area = requestedArea ?? area;
            }
        }

        // Resolve source paths before stripping prefixes. Distinct landing pages can share a route.
        var source = Lookup(area + "/" + string.Join('/', nodes));
        if (source != null)
        {
            return source;
        }

        bool InArea(string target) => !owners.TryGetValue(target, out var owner)
            || area.Equals(owner, StringComparison.OrdinalIgnoreCase);

        nodes = nodes.Select(part => StripPrefix(part, area, packageId)).ToArray();
        var keyPath = string.Join('/', nodes);
        if (targets.TryGetValue(keyPath, out var exact) && InArea(exact))
        {
            return exact;
        }
        if (nodes[^1].EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            nodes[^1] = nodes[^1][..^3];
        }
        else if (!path.Contains('>') && nodes[^1].Contains('.'))
        {
            return qualified ? null : Unique(targets.Where(t => InArea(t)
                && t.EndsWith("/" + keyPath, StringComparison.OrdinalIgnoreCase)));
        }
        if (routes.TryGetValue(string.Join('/', nodes), out var route) && InArea(route))
        {
            return route;
        }
        if (nodes.Length == 1 && nodes[0].Equals("index", StringComparison.OrdinalIgnoreCase) && InArea("index.md"))
        {
            return "index.md";
        }

        // Never reduce a qualified route to its leaf. An unrelated page may have the same ID.
        if (!qualified && nodes.Length > 1 && !path.Contains('>'))
        {
            return null;
        }
        bool shortId = !qualified && nodes.Length == 1;
        var candidates = routes.Where(entry =>
        {
            if (!InArea(entry.Value))
            {
                return false;
            }
            var parts = entry.Key.Split('/');
            if (shortId)
            {
                return MatchesId(parts[^1], nodes[0]);
            }
            return parts.Length == nodes.Length && parts.Zip(nodes).All(pair => MatchesId(pair.First, pair.Second));
        });
        return Unique(candidates.Select(candidate => candidate.Value));
    }

    private static bool MatchesId(string part, string id)
    {
        if (part.Equals(id, StringComparison.OrdinalIgnoreCase)
            || part.Equals(id + "-feat", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        int separator = part.IndexOf('_');
        return separator > 0 && part[..separator].All(char.IsAsciiDigit)
            && part[(separator + 1)..].Equals(id, StringComparison.OrdinalIgnoreCase);
    }

    private string Lookup(string key) => files.GetValueOrDefault(key) ?? files.GetValueOrDefault(key + ".md")
        ?? files.GetValueOrDefault(key + "/index.md");

    private static string PublishedPath(string path)
    {
        // With directory URLs MkDocs treats only these two exact stems as directory indexes.
        if (!HelpConversion.IsPage(path))
        {
            return path;
        }
        int extension = path.LastIndexOf('.');
        int start = path.LastIndexOf('/') + 1;
        return path[start..extension] is "index" or "README"
            ? path[..start] + "index.html" : path[..extension] + "/index.html";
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

    private static string ProtectMacros(string text, string original, string newline, Match end)
    {
        if (!text.Contains("{{") && !text.Contains("{%") && !text.Contains("{#"))
        {
            return text;
        }

        const string setting = "render_macros: false";
        if (end == null)
        {
            return $"---{newline}{setting}{newline}---{newline}{newline}{text}";
        }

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
