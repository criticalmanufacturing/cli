using Cmf.CLI.Core;
using Cmf.CLI.Core.Enums;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Cmf.CLI.Commands;

/// <summary>Merge only values owned by the CLI templates. Leave customer files and independent pins alone.</summary>
internal sealed class UpgradeTemplates(IFileSystem fs, NuGetVersion source, NuGetVersion target, IDependencyVersionService versions, Uri registry)
{
    private readonly string from = VersionUtilities.GetVersionText(source);
    private readonly string to = VersionUtilities.GetVersionText(target);
    private readonly string fromTag = GenericUtilities.GetNpmDistTag(source);
    private readonly string toTag = GenericUtilities.GetNpmDistTag(target);

    internal static JObject Read(IFileInfo file)
    {
        try
        {
            using var input = file.OpenText();
            using var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None };
            var data = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.Comment)
                    throw new JsonReaderException();
            }
            return data;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new CliException(string.Format(CliMessages.UpgradePackageInvalid, file.FullName));
        }
    }

    private void Merge(IFileInfo file, JObject data, Action<JObject> update)
    {
        var before = data.DeepClone();
        update(data);
        if (!JToken.DeepEquals(before, data))
            UpgradeBaseUtilities.SerializeWithOriginalIndentation(file.FullName, fs.File.ReadAllText(file.FullName), data, fs);
    }

    // Three-way comparison of the source template, the working file and the target template.
    private static void MergeValue(IFileInfo file, JToken current, string baseline, string next)
    {
        if (current == null || baseline == next || (string)current == next)
            return;
        if ((string)current != baseline)
            throw new CliException(string.Format(CliMessages.UpgradeConflict, current.Path, file.FullName));
        current.Replace(next);
    }

    private string schematicVersion;
    private string TargetSchematics()
    {
        if (target.IsPrerelease)
            UpgradeNpm.ValidateRegistry(registry);
        return schematicVersion ??= GenericUtilities.GetNgxSchematicsVersion(target, registry?.AbsoluteUri);
    }

    private void CheckSchematics(IFileInfo file, JToken spec)
    {
        var value = (string)spec;
        if (value != fromTag && value != toTag && !NuGetVersion.TryParseStrict(value?.TrimStart('~', '^'), out _))
            throw new CliException(string.Format(CliMessages.UpgradeConflict, spec.Path, file.FullName));
    }

    internal void UpdateConfig(IFileInfo file, bool hasUi)
    {
        Merge(file, Read(file), config =>
        {
            // A second spelling would keep a stale value for consumers that bind keys case-insensitively.
            foreach (var name in new[] { nameof(ProjectConfig.MESVersion), nameof(ProjectConfig.NugetVersion),
                nameof(ProjectConfig.TestScenariosNugetVersion), nameof(ProjectConfig.NGXSchematicsVersion), "ISOLocation" })
            {
                if (config.Properties().Count(p => name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) > 1)
                    throw new CliException(string.Format(CliMessages.UpgradeConflict, name, file.FullName));
            }
            config.Property(nameof(ProjectConfig.MESVersion), StringComparison.OrdinalIgnoreCase).Value = to;
            foreach (var name in new[] { nameof(ProjectConfig.NugetVersion), nameof(ProjectConfig.TestScenariosNugetVersion) })
            {
                var pin = config.Property(name, StringComparison.OrdinalIgnoreCase);
                if (pin == null || string.IsNullOrWhiteSpace((string)pin.Value))
                    continue;
                if (!NuGetVersion.TryParse((string)pin.Value, out var value))
                    throw new CliException(string.Format(CliMessages.UpgradeConflict, name, file.FullName));
                if (source == target && value < target)
                    throw new CliException(string.Format(CliMessages.UpgradeIncomplete, to, name));
                if (value < target)
                    pin.Value = to;
            }
            var schematics = config.Property(nameof(ProjectConfig.NGXSchematicsVersion), StringComparison.OrdinalIgnoreCase);
            // cmf new html will also use this setting when the first UI package is created later.
            if (schematics != null && source != target && (hasUi || (!target.IsPrerelease && (string)schematics.Value == fromTag)))
            {
                if (!string.IsNullOrEmpty((string)schematics.Value))
                    CheckSchematics(file, schematics.Value);
                schematics.Value = TargetSchematics();
            }
            if (source.Major < 11 && target.Major >= 11)
                config.Property("ISOLocation", StringComparison.OrdinalIgnoreCase)?.Remove();
        });
    }

    internal PackageType UpdateManifest(IFileInfo file, JObject package)
    {
        CliException Invalid() => new(string.Format(CliMessages.UpgradePackageInvalid, file.FullName));

        // CmfPackage binds property names case-insensitively. Keep the original tokens for edits.
        JToken Field(JObject owner, string name)
        {
            JToken value = null;
            foreach (var property in owner.Properties())
            {
                if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (value != null)
                    throw Invalid();
                value = property.Value;
            }
            return value;
        }

        JToken RequiredString(JObject owner, string name)
        {
            var value = Field(owner, name);
            return value?.Type == JTokenType.String && !string.IsNullOrWhiteSpace((string)value) ? value : throw Invalid();
        }

        T EnumValue<T>(JToken value) where T : struct, Enum
        {
            if (value?.Type is not (JTokenType.String or JTokenType.Integer) || ((string)value).Contains(',') ||
                !Enum.TryParse<T>((string)value, true, out var result) || !Enum.IsDefined(result))
                throw Invalid();
            return result;
        }

        IEnumerable<JObject> Entries(string name)
        {
            var value = Field(package, name);
            if (value == null)
                yield break;
            if (value is not JArray entries)
                throw Invalid();
            foreach (var entry in entries)
                yield return entry as JObject ?? throw Invalid();
        }

        RequiredString(package, "packageId");
        RequiredString(package, "version");
        var packageType = EnumValue<PackageType>(Field(package, "packageType"));
        foreach (var item in Entries("contentToPack"))
        {
            RequiredString(item, "source");
            var content = Field(item, "contentType");
            if (content != null && content.Type != JTokenType.Null)
                EnumValue<ContentType>(content);
        }

        Merge(file, package, _ =>
        {
            foreach (var dependency in Entries("dependencies"))
            {
                var name = (string)RequiredString(dependency, "id");
                var pin = RequiredString(dependency, "version");
                if (!string.Equals(name, "Cmf.Environment", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, "CriticalManufacturing.DeploymentMetadata", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (NuGetVersion.TryParse((string)pin, out var version) && version == target)
                    continue;
                if (source == target)
                    throw new CliException(string.Format(CliMessages.UpgradeIncomplete, to, file.FullName));
                if (version != source)
                    throw new CliException(string.Format(CliMessages.UpgradeConflict, dependency.Path, file.FullName));
                pin.Replace(to);
            }
        });
        return packageType;
    }

    // Only the dependencies supplied by the IoT templates also accept exact MES pins.
    // Other packages in the same scope (including custom drivers) have independent releases.
    private static bool IsIoTDependency(string name) => name is
        "@criticalmanufacturing/connect-iot-common" or "@criticalmanufacturing/connect-iot-driver" or
        "@criticalmanufacturing/connect-iot-base-file-driver" or "@criticalmanufacturing/connect-iot-controller-engine" or
        "cmf-lbos";

    internal IReadOnlyList<UpgradeNpmLocks.Pin> UpdateNpm(IFileInfo file, PackageType? type, Action<string> review)
    {
        var pins = new List<UpgradeNpmLocks.Pin>();
        Merge(file, Read(file), data =>
        {
            foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies", "optionalDependencies" })
            {
                if (data[section] is not JObject dependencies)
                    continue;
                foreach (var dependency in dependencies.Properties().ToArray())
                {
                    if (!dependency.Name.StartsWith("@criticalmanufacturing/", StringComparison.Ordinal) &&
                        !dependency.Name.StartsWith("cmf-", StringComparison.Ordinal))
                        continue;
                    if (dependency.Value.Type != JTokenType.String)
                        continue;
                    var value = (string)dependency.Value;
                    var managed = type == PackageType.IoT && IsIoTDependency(dependency.Name);
                    var next = value;
                    if (source != target && dependency.Name == "@criticalmanufacturing/ngx-schematics")
                    {
                        CheckSchematics(file, dependency.Value);
                        next = TargetSchematics();
                    }
                    else if (value == fromTag)
                        next = toTag;
                    else if (managed && value == from)
                        next = to;
                    else if (value != toTag && Regex.IsMatch(value, @"^(release|alpha|beta|rc|next|canary|preview)-\d+$"))
                        throw new CliException(string.Format(CliMessages.UpgradeConflict, dependency.Path, file.FullName));
                    else if (managed && value != to && value != toTag &&
                        NuGetVersion.TryParseStrict(value, out var version) && !version.IsPrerelease)
                    {
                        review(dependency.Name);
                        continue;
                    }
                    if (value != next)
                        dependency.Value = next;
                    if (value != next || (managed && (next == to || next == toTag)))
                        pins.Add(new(section, dependency.Name, next, value != next, managed));
                }
            }
        });
        return pins;
    }

    internal void UpdateSdk(IFileInfo file)
    {
        Merge(file, Read(file), value =>
        {
            var sdk = value["sdk"]?["version"];
            var fromSdk = versions.DotNetSdk(source);
            var toSdk = versions.DotNetSdk(target);
            if (sdk == null || !Version.TryParse((string)sdk, out var current))
                return;
            if (current.Major == Version.Parse(toSdk).Major)
                return;
            if (source == target || fromSdk == toSdk)
                throw new CliException(string.Format(CliMessages.UpgradeIncomplete, to, file.FullName));
            MergeValue(file, sdk, fromSdk, toSdk);
        });
    }

    // Patch just the generated string tokens. Re-serializing JSONC would discard comments and user formatting.
    internal void UpdateContainer(IFileInfo file)
    {
        const string image = "criticalmanufacturing.io/criticalmanufacturing/devcontainer:";
        var bytes = fs.File.ReadAllBytes(file.FullName);
        var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(offset), new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
        });
        var edits = new System.Collections.Generic.List<(int Start, int Length, string Text)>();
        while (reader.Read())
        {
            if (reader.TokenType != System.Text.Json.JsonTokenType.PropertyName || reader.CurrentDepth != 1)
                continue;
            var key = reader.GetString();
            if (key is not ("image" or "initializeCommand") || !reader.Read() || reader.TokenType != System.Text.Json.JsonTokenType.String)
                continue;
            var prefix = key == "image" ? image : "docker pull " + image;
            var text = reader.GetString();
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var suffix = text.EndsWith("-next", StringComparison.Ordinal) ? "-next" : "";
            var expected = prefix + target.Major + suffix;
            if (text == expected)
                continue;
            if (text != prefix + source.Major + suffix)
                throw new CliException(string.Format(CliMessages.UpgradeConflict, key, file.FullName));
            edits.Add((offset + (int)reader.TokenStartIndex, reader.ValueSpan.Length + 2, "\"" + expected + "\""));
        }
        if (edits.Count == 0)
            return;
        using var output = fs.File.Create(file.FullName);
        int start = 0;
        foreach (var edit in edits)
        {
            output.Write(bytes, start, edit.Start - start);
            output.Write(Encoding.UTF8.GetBytes(edit.Text));
            start = edit.Start + edit.Length;
        }
        output.Write(bytes, start, bytes.Length - start);
    }

    internal void UpdateAbout(IFileInfo file)
    {
        Merge(file, Read(file), data =>
        {
            if (data["version"] is JValue { Value: string text } &&
                text.EndsWith("$(Build.BuildNumber) - " + from, StringComparison.Ordinal))
                data["version"] = text[..^from.Length] + to;
        });
    }

    internal bool UpdateFramework(IFileInfo file)
    {
        var before = versions.DotNetTargetFramework(source);
        var after = versions.DotNetTargetFramework(target);
        if (before == after)
            return false;
        var text = fs.File.ReadAllText(file.FullName);
        if (!text.Contains(before, StringComparison.Ordinal))
            return false;
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        doc.LoadXml(text);
        var changed = false;
        foreach (XmlElement tfm in doc.SelectNodes("/Project/PropertyGroup/TargetFramework"))
        {
            if (tfm.InnerText != before)
                continue;
            if (tfm.HasAttribute("Condition") || tfm.ParentNode.Attributes["Condition"] != null)
                throw new CliException(string.Format(CliMessages.UpgradeConflict, tfm.Name, file.FullName));
            tfm.InnerText = after;
            changed = true;
        }
        if (changed)
            fs.File.WriteAllText(file.FullName, doc.OuterXml);
        return changed;
    }
}
