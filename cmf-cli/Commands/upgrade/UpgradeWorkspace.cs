using Cmf.CLI.Core;
using Cmf.CLI.Core.Constants;
using Cmf.CLI.Utilities;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;

namespace Cmf.CLI.Commands;

/// <summary>Run generators and restores on a private copy. Publish only verified source changes, configuration last.</summary>
internal sealed class UpgradeWorkspace : IDisposable
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".localenv", ".angular", ".vs", "node_modules", "bin", "obj", "dist", "LocalEnvironment", "TestResults", ".nuget", ".npm", ".cache"
    };

    private static readonly HashSet<string> ProtectedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".npmrc", ".yarnrc", ".yarnrc.yml", ".netrc", ".git-credentials", "NuGet.Config",
        "compose.local.yaml", "compose.local.yml", "repositories.json"
    };
    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pfx", ".pem", ".key", ".p12"
    };

    private readonly IDirectoryInfo source;
    private readonly IFileSystem fs;
    private readonly string temporary;
    private readonly Dictionary<string, byte[]> original = new(StringComparer.Ordinal);
    private bool keepBackup;

    internal IDirectoryInfo Root { get; }

    internal UpgradeWorkspace(IDirectoryInfo project)
    {
        source = project;
        fs = project.FileSystem;
        if (Contains(source.FullName, fs.Path.GetTempPath()))
            throw new CliException(string.Format(CliMessages.UpgradeUnsafePath, fs.Path.GetTempPath()));
        temporary = fs.Directory.CreateTempSubdirectory("cmf-upgrade-").FullName;
        Root = fs.DirectoryInfo.New(fs.Path.Combine(temporary, "project"));
    }

    private bool Contains(string root, string path)
    {
        var relative = fs.Path.GetRelativePath(root, path);
        return !fs.Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + fs.Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal string Resolve(string directory, string relative)
    {
        var path = fs.Path.GetFullPath(fs.Path.Combine(directory, relative));
        if (fs.Path.IsPathRooted(relative) || !Contains(Root.FullName, path))
            throw new CliException(string.Format(CliMessages.UpgradeUnsafePath, relative));
        return path;
    }

    private IEnumerable<IFileInfo> Files(IDirectoryInfo directory, bool staged = false)
    {
        foreach (var item in directory.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (Excluded.Contains(item.Name) || item.Name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                item.Name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                continue;
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                if (staged)
                    throw new CliException(string.Format(CliMessages.UpgradeInvalidStaging, item.Name));
                continue;
            }
            if (item is IDirectoryInfo child)
            {
                if (fs.File.Exists(fs.Path.Join(child.FullName, CoreConstants.ProjectConfigFileName)) ||
                    fs.Directory.Exists(fs.Path.Join(child.FullName, ".git")) || fs.File.Exists(fs.Path.Join(child.FullName, ".git")))
                {
                    if (staged)
                        throw new CliException(string.Format(CliMessages.UpgradeInvalidStaging, child.Name));
                    continue;
                }
                if (fs.File.Exists(fs.Path.Join(child.FullName, ".nupkg.metadata")))
                    continue;
                foreach (var file in Files(child, staged))
                    yield return file;
            }
            else if (item is IFileInfo file)
                yield return file;
        }
    }

    private byte[] Hash(string path)
    {
        using var stream = fs.File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    internal IFileInfo[] Stage()
    {
        Root.Create();
        foreach (var file in Files(source))
        {
            var relative = fs.Path.GetRelativePath(source.FullName, file.FullName);
            var copy = fs.Path.Join(Root.FullName, relative);
            fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(copy));
            fs.File.Copy(file.FullName, copy);
            original.Add(relative, Hash(copy));
        }
        return original.Keys.Select(path => fs.FileInfo.New(fs.Path.Join(Root.FullName, path))).ToArray();
    }

    internal int Publish(UpgradeReport report = null)
    {
        var staged = Files(Root, staged: true).ToDictionary(file => fs.Path.GetRelativePath(Root.FullName, file.FullName),
            file => file.FullName, StringComparer.Ordinal);
        var removed = original.Keys.FirstOrDefault(name => !staged.ContainsKey(name));
        if (removed != null)
            throw new CliException(string.Format(CliMessages.UpgradeInvalidStaging, removed));

        var changes = staged.Keys
            .Where(name => !original.TryGetValue(name, out var hash) || !hash.SequenceEqual(Hash(staged[name])))
            .OrderBy(name => name == CoreConstants.ProjectConfigFileName)
            .ThenBy(name => name, StringComparer.Ordinal).ToArray();

        // Preflight the entire change set, including files created by schematics.
        var backups = fs.Path.Join(temporary, "original");
        foreach (var name in changes)
        {
            var path = fs.Path.Join(source.FullName, name);
            var file = fs.FileInfo.New(path);
            if (ProtectedFiles.Contains(file.Name) || ProtectedExtensions.Contains(file.Extension))
                throw new CliException(string.Format(CliMessages.UpgradeProtectedFile, name));
            for (var dir = file.Directory; dir != null && dir.FullName != source.FullName; dir = dir.Parent)
            {
                if (dir.LinkTarget != null || (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) ||
                    fs.File.Exists(fs.Path.Join(dir.FullName, CoreConstants.ProjectConfigFileName)) ||
                    fs.Directory.Exists(fs.Path.Join(dir.FullName, ".git")) || fs.File.Exists(fs.Path.Join(dir.FullName, ".git")))
                    throw new CliException(string.Format(CliMessages.UpgradeUnsafePath, name));
            }
            if (file.LinkTarget != null || file.Exists != original.ContainsKey(name) ||
                file.Exists && !original[name].SequenceEqual(Hash(path)))
                throw new CliException(string.Format(CliMessages.UpgradeChanged, name));
            if (file.Exists)
            {
                var backup = fs.Path.Join(backups, name);
                fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(backup));
                fs.File.Copy(path, backup);
            }
        }

        var attempted = new Stack<string>();
        try
        {
            foreach (var name in changes)
            {
                var path = fs.Path.Join(source.FullName, name);
                fs.Directory.CreateDirectory(fs.Path.GetDirectoryName(path));
                if (original.ContainsKey(name))
                {
                    attempted.Push(name);
                    fs.File.Copy(staged[name], path, true);
                }
                else
                {
                    using var output = fs.File.Open(path, FileMode.CreateNew, FileAccess.Write);
                    attempted.Push(name);
                    using var input = fs.File.OpenRead(staged[name]);
                    input.CopyTo(output);
                }
            }
            // Keep the result inside the rollback boundary. A failed report must not advance the baseline.
            report?.Write(changes);
        }
        catch
        {
            foreach (var name in attempted)
            {
                var path = fs.Path.Join(source.FullName, name);
                try
                {
                    if (original.ContainsKey(name))
                        fs.File.Copy(fs.Path.Join(backups, name), path, true);
                    else
                        fs.File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    keepBackup = true;
                }
            }
            if (keepBackup)
            {
                report?.Enter("recovery_required");
                throw new CliException(string.Format(CliMessages.UpgradeRollback, backups));
            }
            throw;
        }
        foreach (var name in changes)
            Log.Information(string.Format(CliMessages.UpgradeFile, name));
        return changes.Length;
    }

    public void Dispose()
    {
        if (keepBackup || !fs.Directory.Exists(temporary))
            return;
        try
        {
            fs.Directory.Delete(temporary, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(string.Format(CliMessages.UpgradeCleanup, temporary));
        }
    }
}
