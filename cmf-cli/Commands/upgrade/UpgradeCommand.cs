using Cmf.CLI.Constants;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Attributes;
using Cmf.CLI.Core.Interfaces;
using Cmf.CLI.Factories;
using Cmf.CLI.Utilities;
using NuGet.Versioning;
using System.CommandLine;
using System.IO.Abstractions;
using System.Threading.Tasks;

namespace Cmf.CLI.Commands
{
    /// <summary>
    /// Performs an upgrade of the current package
    /// </summary>
    /// <seealso cref="BaseCommand" />
    [CmfCommand("upgrade", Id = "upgrade", Description = "Project upgrade utilities")]
    public class UpgradeCommand : BaseCommand
    {

        /// <summary>
        /// constructor for System.IO filesystem
        /// </summary>
        public UpgradeCommand() : base()
        {
        }

        /// <summary>
        /// constructor
        /// </summary>
        /// <param name="fileSystem"></param>
        public UpgradeCommand(IFileSystem fileSystem) : base(fileSystem)
        {
        }

        /// <summary>
        /// Configure command
        /// </summary>
        /// <param name="cmd"></param>
        public override void Configure(Command cmd)
        {
            var packagePathArgument = new Argument<IDirectoryInfo>("packagePath")
            {
                Description = "Package path",
                Arity = ArgumentArity.ZeroOrOne,
                CustomParser = argResult => Parse<IDirectoryInfo>(argResult, ".")
            };
            cmd.Add(packagePathArgument);

            var baseVersionArgument = new Argument<string>("BaseVersion")
            {
                Description = "New framework/MES Version",
                Arity = ArgumentArity.ZeroOrOne
            };
            cmd.Add(baseVersionArgument);

            var targetVersionOption = new Option<NuGetVersion>("--to")
            {
                Description = CliMessages.UpgradeTargetDescription,
                Arity = ArgumentArity.ExactlyOne,
                CustomParser = result => VersionUtilities.ParseVersion(result, text => VersionUtilities.ParseMesVersion(text, "--to"))
            };
            cmd.Add(targetVersionOption);

            var reportOption = new Option<string>("--report")
            {
                Description = CliMessages.UpgradeReportDescription,
                Arity = ArgumentArity.ExactlyOne
            };
            cmd.Add(reportOption);

            var manifestOption = new Option<string>("--manifest", "-m")
            {
                Description = "The manifest file to use for the upgrade."
            };
            cmd.Add(manifestOption);

            cmd.SetAction((parseResult) =>
            {
                var manifest = parseResult.GetValue(manifestOption);
                var target = parseResult.GetValue(targetVersionOption);
                var report = parseResult.GetValue(reportOption);
                if (report != null && target == null)
                    throw new CliException(CliMessages.UpgradeReportRequiresTarget);

                if (target != null)
                {
                    if (parseResult.GetResult(packagePathArgument)?.Tokens.Count > 0 ||
                        parseResult.GetResult(baseVersionArgument)?.Tokens.Count > 0)
                    {
                        throw new CliException(CliMessages.UpgradeTargetWithArguments);
                    }

                    new UpgradeProject(fileSystem).Execute(target, manifest, report);
                    return Task.FromResult(0);
                }

                var packagePath = parseResult.GetValue(packagePathArgument);
                var baseVersion = parseResult.GetValue(baseVersionArgument);
                if (parseResult.GetResult(packagePathArgument)?.Tokens.Count is not > 0 || baseVersion == null)
                    throw new CliException(CliMessages.UpgradeVersionRequired);

                Execute(packagePath, baseVersion, manifest);
                return Task.FromResult(0);
            });
        }

        /// <summary>
        /// Executes the specified package path.
        /// </summary>
        /// <param name="packagePath">The package path.</param>
        /// <param name="version">The new framework/MES version.</param>
        /// <param name="manifest">The manifest file to use for the upgrade.</param>
        public void Execute(IDirectoryInfo packagePath, string version, string manifest = null)
        {
            IFileInfo cmfpackageFile = this.fileSystem.FileInfo.New(this.fileSystem.Path.Combine(packagePath.FullName, CliConstants.CmfPackageFileName));

            IPackageTypeHandler packageTypeHandler = PackageTypeFactory.GetPackageTypeHandler(cmfpackageFile);
            packageTypeHandler.Upgrade(version, manifest);
        }
    }
}
