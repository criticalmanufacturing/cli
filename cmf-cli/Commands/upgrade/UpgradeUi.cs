using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.RegularExpressions;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Services;
using Cmf.CLI.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using NuGet.Versioning;

namespace Cmf.CLI.Commands;

/// <summary>Runs a single Angular workspace in the project's disposable upgrade staging area.</summary>
internal sealed class UpgradeUi(IFileSystem fileSystem, IDependencyVersionService versions = null,
    Action<IDirectoryInfo, string, string[]> execute = null)
{
    private const string Core = "@angular/core";
    private const string Cli = "@angular/cli";
    private const string Schematics = "@criticalmanufacturing/ngx-schematics";
    private const string Lock = "package-lock.json";
    private const string Package = "package.json";

    internal IReadOnlyList<string> Execute(IDirectoryInfo source, IDirectoryInfo staged, NuGetVersion from, NuGetVersion to,
        Action reviewLegacyBuilders = null)
    {
        var completed = new List<string>();
        var step = "angular.json";
        CliException Invalid(string detail) => new(string.Format(CliMessages.UpgradeUiError, source.Name, step, detail));

        JObject Read(string path) => fileSystem.File.Exists(path)
            ? UpgradeTemplates.Read(fileSystem.FileInfo.New(path))
            : throw Invalid(fileSystem.Path.GetFileName(path));

        void Write(string path, JObject package) =>
            UpgradeBaseUtilities.SerializeWithOriginalIndentation(path, fileSystem.File.ReadAllText(path), package, fileSystem);

        string PathInStage(params string[] parts) => fileSystem.Path.Combine(staged.FullName, fileSystem.Path.Combine(parts));

        void Run(string name, string command, params string[] args)
        {
            step = name;
            Log.Information(string.Format(CliMessages.UpgradeUiStep, name, source.Name));
            try
            {
                (execute ?? UpgradeNpm.Run)(staged, command, args);
            }
            catch (CliException error)
            {
                var message = string.Format(CliMessages.UpgradeUiFailed, source.Name, name);
                throw new CliException(error is UpgradeNpm.Failure ? $"{message} {error.Message}" : message);
            }
            completed.Add(name);
        }

        void Install(string name, params string[] options) =>
            Run(name, "npm", ["install", "--ignore-scripts", "--include=dev", "--no-audit", "--no-fund", .. options]);

        NuGetVersion Resolve(string name, JObject package, string resolved)
        {
            var spec = (string)Dependency(package, name);
            if (!NuGetVersion.TryParseStrict(spec?.TrimStart('~', '^', '='), out var requested))
                throw Invalid(name);
            if (resolved == null)
                return requested;
            if (!NuGetVersion.TryParseStrict(resolved, out var actual) || actual < requested
                || actual.Major != requested.Major || (spec.StartsWith('~') && actual.Minor != requested.Minor)
                || (!spec.StartsWith('~') && !spec.StartsWith('^') && actual != requested))
                throw Invalid(name);
            return actual;
        }

        var workspace = Read(PathInStage("angular.json"));
        step = Package;
        var sourcePackage = Read(fileSystem.Path.Combine(source.FullName, Package));
        var targetPackage = Read(PathInStage(Package));
        var profiles = versions ?? ExecutionContext.ServiceProvider.GetRequiredService<IDependencyVersionService>();
        var toolchain = profiles.Angular(to);
        var sourceLock = fileSystem.Path.Combine(source.FullName, Lock);
        var lockFile = fileSystem.File.Exists(sourceLock) ? Read(sourceLock) : null;
        string Locked(JObject data, string name)
        {
            var entry = data["packages"] is JObject packages
                ? packages["node_modules/" + name]
                : (int?)data["lockfileVersion"] == 1 ? data["dependencies"]?[name] : null;
            return entry?["version"]?.Value<string>() ?? throw Invalid(name);
        }
        NuGetVersion Original(string name) => Resolve(name, sourcePackage, lockFile == null ? null : Locked(lockFile, name));
        var original = Original(Core);
        var originalCli = Original(Cli);
        if (to < from || original.Major > toolchain.CLI.Major || originalCli.Major != original.Major)
            throw Invalid(Core);
        if (string.Equals(source.FullName, staged.FullName, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw Invalid(staged.Name);

        var schematicVersion = (string)Dependency(targetPackage, Schematics);
        if (schematicVersion == null && (Dependency(sourcePackage, Schematics) != null || HasCmDependencies(targetPackage)))
            throw Invalid(Schematics);
        if (schematicVersion != null && schematicVersion != GenericUtilities.GetNpmDistTag(to)
            && !NuGetVersion.TryParseStrict(schematicVersion, out _))
            throw Invalid(Schematics);

        if (from == to)
        {
            if (original.Major != toolchain.CLI.Major)
                throw Invalid(Core);
            CheckBuilders(workspace);
            return completed;
        }

        var baseline = profiles.Angular(from);
        var changed = AlignPlatform(sourcePackage, targetPackage, baseline, toolchain, original.Major);
        if (Resolve(Core, targetPackage, null).Major != toolchain.CLI.Major ||
            Resolve(Cli, targetPackage, null).Major != toolchain.CLI.Major)
            throw Invalid($"{Core}, {Cli}");
        if (changed)
            Write(PathInStage(Package), targetPackage);

        // ng update operates on the workspace, but does not align its library manifests.
        var roots = workspace["projects"]?.Children<JProperty>().Select(p => p.Value).OfType<JObject>()
            .Where(p => (string)p["projectType"] == "library").Select(p => (string)p["root"])
            .Where(root => !string.IsNullOrWhiteSpace(root) && root != ".").Distinct() ?? [];
        foreach (var root in roots)
        {
            if (fileSystem.Path.IsPathRooted(root) || root.Replace('\\', '/').Split('/').Contains(".."))
                throw Invalid("angular.json");
            var before = fileSystem.Path.Combine(source.FullName, root, Package);
            var after = PathInStage(root, Package);
            if (!fileSystem.File.Exists(before) || !fileSystem.File.Exists(after))
                continue;
            var library = Read(after);
            if (AlignPlatform(Read(before), library, baseline, toolchain, original.Major))
                Write(after, library);
        }
        var lockPath = PathInStage(Lock);
        try
        {
            Install("npm install", "--package-lock");
            NuGetVersion Installed(string name) => Resolve(name, targetPackage,
                (string)Read(PathInStage("node_modules", name, Package))["version"] ?? throw Invalid(name));
            var core = Installed(Core);
            var cli = Installed(Cli);
            if (core.Major != toolchain.CLI.Major || cli.Major != core.Major || core < original || cli < originalCli)
                throw Invalid($"{Core}, {Cli}");
            step = Schematics;
            IReadOnlyList<string> migrations = schematicVersion != null
                ? SelectMigrations(ReadCollection("node_modules/" + Schematics).Entries, version => from < version && version <= to)
                : [];
            if (schematicVersion != null && from.Major != to.Major && migrations.Count == 0)
                throw Invalid("ng-update.migrations");

            // The installed core only ships its own migrations. Run each earlier major's non-optional
            // schematics with that major's compiler and devkit, without changing the project's dependencies.
            for (int major = original.Major + 1; major < core.Major; major++)
            {
                var prefix = $"node_modules/.cmf-angular-{major}";
                var modules = $"{prefix}/node_modules";
                Install($"@angular/core@{major}", "--prefix", prefix, "--no-package-lock", "--no-save",
                    $"{Core}@{major}", $"@angular/compiler@{major}", $"@angular/compiler-cli@{major}",
                    $"@angular-devkit/schematics-cli@{major}", $"@schematics/angular@{major}");
                var (corePath, coreEntries) = ReadCollection($"{modules}/{Core}");
                RunCollection(corePath, coreEntries);
                // The CLI's migrations are distributed separately, without an ng-update property.
                var cliPath = $"{modules}/@schematics/angular/migrations/migration-collection.json";
                RunCollection(cliPath, Read(PathInStage(cliPath))["schematics"] as JObject ?? throw Invalid(Cli));

                void RunCollection(string path, JObject entries)
                {
                    foreach (var name in SelectMigrations(entries, version => version.Major == major))
                        Run($"angular-{major}/{name}", "node", $"{modules}/@angular-devkit/schematics-cli/bin/schematics.js",
                            $"./{path}:{name}", "--no-dry-run", "--allow-private");
                }
            }

            void Update(string name, string package, params string[] options) =>
                Run(name, "node", ["node_modules/@angular/cli/bin/ng.js", "update", package, "--migrate-only",
                    "--allow-dirty", .. options]);
            void UpdateAngular(string package, NuGetVersion previous, NuGetVersion next)
            {
                if (previous >= next)
                    return;
                var start = previous.Major == next.Major ? previous.ToNormalizedString() : $"{next.Major}.0.0-0";
                Update(package, package, $"--from={start}", $"--to={next.ToNormalizedString()}");
            }
            UpdateAngular(Core, original, core);
            UpdateAngular(Cli, originalCli, cli);
            foreach (var name in migrations)
                Update(name, Schematics, $"--name={name}");

            CheckBuilders(Read(PathInStage("angular.json")));
            if (lockFile != null)
            {
                Install("npm install --package-lock-only", "--package-lock-only", "--package-lock");
                var updated = Read(lockPath);
                if (Resolve(Core, targetPackage, Locked(updated, Core)) != core ||
                    Resolve(Cli, targetPackage, Locked(updated, Cli)) != cli)
                    throw Invalid(Lock);
            }
            return completed;
        }
        finally
        {
            if (lockFile == null && fileSystem.File.Exists(lockPath))
                fileSystem.File.Delete(lockPath);
        }

        void CheckBuilders(JObject migrated)
        {
            if (migrated["projects"] is not JObject projects)
                return;
            const string browser = "@angular-devkit/build-angular:browser";
            var legacy = false;
            var edited = false;
            foreach (var project in projects.Properties())
            {
                var build = project.Value["architect"]?["build"];
                var builder = (string)build?["builder"];
                if (builder is not (browser or "@angular-devkit/build-angular:ng-packagr"))
                    continue;
                legacy = true;
                // The CM schematic adds the application builder's CSS loader to Webpack too.
                // Only discard that exact generated default, never a setting supplied by the user.
                if (builder == browser && build["options"] is JObject options &&
                    options["loader"] is JObject loader && loader.Count == 1 && (string)loader[".css"] == "empty" &&
                    workspace["projects"]?[project.Name]?["architect"]?["build"]?["options"]?["loader"] == null)
                {
                    options.Remove("loader");
                    edited = true;
                }
            }
            if (edited)
                Write(PathInStage("angular.json"), migrated);
            if (legacy && toolchain.CLI.Major >= 22)
                reviewLegacyBuilders?.Invoke();
        }

        IReadOnlyList<string> SelectMigrations(JObject entries, Func<NuGetVersion, bool> applies)
        {
            // Product can publish several named schematics for the same MES release.
            // Their identifiers are not necessarily MES version numbers.
            var selected = new List<(string Name, NuGetVersion Version)>();
            foreach (var entry in entries.Properties())
            {
                if (entry.Value is not JObject migration || !Regex.IsMatch(entry.Name, @"\A[\w.-]+\z") ||
                    !NuGetVersion.TryParseStrict((string)migration["version"], out var version))
                    throw Invalid("ng-update.migrations");
                if (applies(version) && (bool?)migration["optional"] != true)
                    selected.Add((entry.Name, version));
            }
            return selected.OrderBy(item => item.Version).Select(item => item.Name).ToArray();
        }

        (string Path, JObject Entries) ReadCollection(string folder)
        {
            var path = (string)Read(PathInStage(folder, Package))["ng-update"]?["migrations"];
            if (string.IsNullOrEmpty(path) || !Regex.IsMatch(path, @"\A[\w./-]+\.json\z") ||
                path.StartsWith('/') || path.Split('/').Contains(".."))
                throw Invalid("ng-update.migrations");
            return ($"{folder}/{path}", Read(PathInStage(folder, path))["schematics"] as JObject ?? throw Invalid("schematics"));
        }
    }

    private static JToken Dependency(JObject package, string name) =>
        package["dependencies"]?[name] ?? package["devDependencies"]?[name] ?? package["peerDependencies"]?[name];

    private static bool HasCmDependencies(JObject package) =>
        package.Properties().Where(p => p.Name is "dependencies" or "devDependencies" or "peerDependencies")
            .SelectMany(p => p.Value.Children<JProperty>()).Any(p =>
                p.Name.StartsWith("@criticalmanufacturing/", StringComparison.Ordinal) || p.Name.StartsWith("cmf-", StringComparison.Ordinal));

    private static bool AlignPlatform(JObject source, JObject staged, AngularDeps baseline, AngularDeps target, int sourceMajor)
    {
        if (sourceMajor == target.CLI.Major)
            return false;
        bool changed = false;
        foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
        {
            if (staged[section] is not JObject dependencies)
                continue;
            foreach (var property in dependencies.Properties())
            {
                var spec = (string)property.Value;
                if (spec != (string)source[section]?[property.Name] ||
                    !NuGetVersion.TryParseStrict(spec?.TrimStart('~', '^', '='), out var pin))
                    continue;

                bool Matches(string version)
                {
                    var expected = NuGetVersion.Parse(version);
                    return pin.Major == expected.Major && (pin.Major != 0 || pin.Minor == expected.Minor);
                }

                var replacement = property.Name switch
                {
                    "typescript" when Matches(baseline.Typescript) && (pin.ToNormalizedString() == baseline.Typescript ||
                        spec.StartsWith('~') || spec.StartsWith('^')) => target.Typescript,
                    "zone.js" when Matches(baseline.Zone) => target.Zone,
                    "eslint" when Matches(baseline.ESLint) => "^" + target.ESLint,
                    _ when property.Name.StartsWith("@typescript-eslint/", StringComparison.Ordinal) &&
                        Matches(baseline.TSESLint) => "^" + target.TSESLint,
                    _ when pin.Major != sourceMajor => null,
                    "ng-packagr" or "@schematics/angular" => $"^{target.CLI.Major}.0.0",
                    _ when property.Name.StartsWith("@angular/", StringComparison.Ordinal)
                        || property.Name.StartsWith("@angular-devkit/", StringComparison.Ordinal)
                        || property.Name.StartsWith("@angular-eslint/", StringComparison.Ordinal)
                        || property.Name.StartsWith("@ngtools/", StringComparison.Ordinal) => $"^{target.CLI.Major}.0.0",
                    _ => null
                };
                if (replacement != null && replacement != spec)
                {
                    property.Value = replacement;
                    changed = true;
                }
            }
        }
        return changed;
    }
}
