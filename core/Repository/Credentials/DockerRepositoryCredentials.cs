using Cmf.CLI.Core.Constants;
using Cmf.CLI.Core;
using Cmf.CLI.Core.Enums;
using Cmf.CLI.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Cmf.CLI.Core.Repository.Credentials
{
    public class DockerRepositoryCredentials : IRepositoryCredentials
    {
        public DockerRepositoryCredentials()
        { }

        public AuthType[] SupportedAuthTypes => [AuthType.Basic];

        public RepositoryCredentialsType RepositoryType => RepositoryCredentialsType.Docker;

        public PropertyRequirement KeyPropertyRequirement => PropertyRequirement.Ignored;

        public PropertyRequirement DomainPropertyRequirement => PropertyRequirement.Ignored;

        public void ValidateCredentials(IList<ICredential> credentials)
        { }

        public Task SyncCredentials(IList<ICredential> credentials)
        {
            foreach (var cred in credentials)
            {
                if (cred is BasicCredential basicCred)
                {
                    bool dockerWasFound = false;

                    try
                    {
                        var exitCode = RunDockerLogin(basicCred);
                        dockerWasFound = true;
                        if (exitCode != 0)
                        {
                            throw new CliException(string.Format(CoreMessages.DockerLoginFailed, exitCode));
                        }
                    }
                    catch (Win32Exception ex)
                    {
                        if (ex.NativeErrorCode != 2 /* ERROR_FILE_NOT_FOUND */)
                        {
                            throw;
                        }
                    }

                    if (!dockerWasFound)
                    {
                        Log.Warning("Docker was not found installed on the system, so login credentials synchronization with docker was skipped.");
                    }
                }
                else
                {
                    throw new InvalidAuthTypeException(cred);
                }
            }

            return Task.CompletedTask;
        }

        protected virtual int RunDockerLogin(BasicCredential credential)
        {
            using var process = Process.Start(new ProcessStartInfo("docker", ["login", credential.Repository, "-u", credential.Username, "--password-stdin"])
            {
                RedirectStandardInput = true,
            }) ?? throw new CliException(CoreMessages.DockerLoginStartFailed);

            process.StandardInput.WriteLine(credential.Password);
            process.StandardInput.Close();
            process.WaitForExit();
            return process.ExitCode;
        }

        public string GetEnvironmentVariablePrefix(string repository)
        {
            var uri = new Uri(repository);
            return GenericUtilities.BuildEnvVarPrefix(RepositoryType, $"{uri.Host}");
        }
    }
}
