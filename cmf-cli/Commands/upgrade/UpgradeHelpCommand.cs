using System;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.IO.Abstractions;
using System.Threading.Tasks;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Attributes;
using Cmf.CLI.Core.Commands;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Utilities;

namespace Cmf.CLI.Commands;

/// <summary>Creates a separate MES 12 MkDocs package from an Angular Help package.</summary>
[CmfCommand("help", Id = "upgrade_help", ParentId = "upgrade", Description = "Convert Angular Help to a new MES 12 MkDocs package.")]
public class UpgradeHelpCommand : TemplateCommand
{
    /// <summary>Uses the physical file system.</summary>
    public UpgradeHelpCommand() : this(new FileSystem()) { }

    /// <summary>Initializes the Help converter.</summary>
    /// <param name="fileSystem">File system containing the source and destination.</param>
    public UpgradeHelpCommand(IFileSystem fileSystem) : base("help12", fileSystem) { }

    /// <inheritdoc />
    public override void Configure(Command cmd)
    {
        // The default help also lists the positional arguments of the separate legacy upgrade action.
        cmd.Add(new HelpOption { Action = new Usage() });
        var source = new Argument<string>("packagePath") { Description = CliMessages.HelpSource };
        var output = new Option<string>("--output", "-o") { Description = CliMessages.HelpOutput };
        var project = new Option<string>("--project-name") { Description = CliMessages.HelpProject };
        var preview = new Option<bool>("--dry-run") { Description = CliMessages.HelpPreview };
        cmd.Add(source);
        cmd.Add(output);
        cmd.Add(project);
        cmd.Add(preview);
        cmd.SetAction(result =>
        {
            var config = ExecutionContext.Instance.ProjectConfig;
            Execute(result.GetValue(source), result.GetValue(output),
                result.GetValue(project) ?? config?.ProjectName, result.GetValue(preview), config?.Tenant);
            return Task.FromResult(0);
        });
    }

    private sealed class Usage : SynchronousCommandLineAction
    {
        public override int Invoke(ParseResult parseResult)
        {
            var command = parseResult.CommandResult.Command;
            var writer = parseResult.InvocationConfiguration.Output;
            writer.WriteLine(command.Description);
            writer.WriteLine("cmf upgrade help <packagePath> [--output <newPackagePath>] [--project-name <name>] [--dry-run]");
            writer.WriteLine($"  <packagePath>    {CliMessages.HelpSource}");
            foreach (var option in command.Options)
            {
                writer.WriteLine($"  {option.Name,-16} {option.Description}");
            }
            return 0;
        }
    }

    internal void Execute(string source, string output, string project, bool dryRun, string tenant = null)
    {
        var conversion = new HelpConversion(fileSystem, source, output, project);
        if (conversion.IsMkDocs)
        {
            Log.Information(CliMessages.HelpAlreadyMkDocs);
            return;
        }
        conversion.Plan(tenant);
        if (dryRun)
        {
            return;
        }

        // Generate in a private sibling directory so a failed conversion never publishes a partial package.
        var parent = fileSystem.Path.GetDirectoryName(conversion.Output);
        var stage = fileSystem.Path.Combine(parent, $".cmf-help-{Guid.NewGuid():N}");
        fileSystem.Directory.CreateDirectory(stage);
        try
        {
            RunCommand(["--output", stage, "--name", conversion.PackageId,
                "--packageVersion", conversion.Version, "--ProjectName", project]);
            var package = fileSystem.Path.Combine(stage, conversion.PackageId);
            conversion.Write(package);
            fileSystem.Directory.Move(package, conversion.Output);
            Log.Information(string.Format(CliMessages.HelpWritten, conversion.Output));
        }
        finally
        {
            fileSystem.Directory.Delete(stage, true);
        }
    }
}
