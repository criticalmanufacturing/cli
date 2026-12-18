using Cmf.CLI.Core;
using Cmf.CLI.Utilities;
using NuGet.Versioning;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;

namespace Cmf.CLI.Commands;

/// <summary>Per-invocation result for automation. No external process output or exception text is serialized.</summary>
internal sealed class UpgradeReport
{
    internal sealed record ReviewItem(string Code, string Path, string Subject);

    private IDirectoryInfo Root { get; init; }
    private IFileInfo Destination { get; init; }
    private string Target { get; init; }
    private string stage = "validation";
    internal string Source { get; set; }
    internal bool Blocked { get; private set; }
    internal List<ReviewItem> ReviewItems { get; } = [];

    internal static UpgradeReport Create(IDirectoryInfo root, NuGetVersion target, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new CliException(CliMessages.UpgradeReportPath);
        var report = new UpgradeReport
        {
            Root = root,
            Destination = root.FileSystem.FileInfo.New(root.FileSystem.Path.GetFullPath(path)),
            Target = VersionUtilities.GetVersionText(target)
        };
        report.ValidateDestination();
        return report;
    }

    private void ValidateDestination()
    {
        var fs = Root.FileSystem;
        var relative = fs.Path.GetRelativePath(Root.FullName, Destination.FullName);
        if ((!fs.Path.IsPathRooted(relative) && !relative.StartsWith(".." + fs.Path.DirectorySeparatorChar, StringComparison.Ordinal)) ||
            fs.File.Exists(Destination.FullName) || fs.Directory.Exists(Destination.FullName) ||
            Destination.LinkTarget != null || !fs.Directory.Exists(Destination.DirectoryName))
            throw new CliException(CliMessages.UpgradeReportPath);

        CheckDirectories(Root);
        CheckDirectories(Destination.Directory);

        static void CheckDirectories(IDirectoryInfo directory)
        {
            for (var dir = directory; dir != null; dir = dir.Parent)
                if (dir.LinkTarget != null || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new CliException(CliMessages.UpgradeReportPath);
        }
    }

    internal void Enter(string name) => stage = name;

    private static string RelativePath(string path)
    {
        if (OperatingSystem.IsWindows())
            path = path.Replace('\\', '/');
        if (path.Contains('\\') || path.Contains(':') || path.Split('/').Any(part => part is "" or ".."))
            throw new CliException(string.Format(CliMessages.UpgradeUnsafePath, path));
        return path;
    }

    internal void Review(string code, string path, string subject = null) =>
        ReviewItems.Add(new ReviewItem(code, RelativePath(path), subject));

    internal void Block(string code, string path, string subject = null)
    {
        Review(code, path, subject);
        Blocked = true;
    }

    internal void RecordFailure()
    {
        try
        {
            Write(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CliException)
        {
            // Preserve the original migration error, including rollback instructions.
            Log.Warning(CliMessages.UpgradeReportWrite);
        }
    }

    internal void Write(string[] changes)
    {
        ValidateDestination();
        var published = changes != null;
        var status = ReviewItems.Count > 0 ? "needs_review" : "completed";
        if (!published && !Blocked)
            status = "failed";
        var data = new
        {
            schemaVersion = 1,
            source = Source,
            target = Target,
            status,
            published,
            stage = published ? "complete" : stage,
            changedFiles = (changes ?? []).Select(RelativePath).Order(StringComparer.Ordinal),
            reviewItems = ReviewItems.Distinct().OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Code, StringComparer.Ordinal).ThenBy(item => item.Subject, StringComparer.Ordinal)
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonSerializerOptions.Web);
        var fs = Root.FileSystem;
        var temporary = fs.Path.Combine(Destination.DirectoryName, fs.Path.GetRandomFileName());
        var created = false;
        try
        {
            using (var stream = fs.File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                created = true;
                stream.Write(bytes);
            }
            ValidateDestination();
            fs.File.Move(temporary, Destination.FullName);
            created = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new CliException(CliMessages.UpgradeReportWrite);
        }
        finally
        {
            if (created && fs.File.Exists(temporary))
                fs.File.Delete(temporary);
        }
    }
}
