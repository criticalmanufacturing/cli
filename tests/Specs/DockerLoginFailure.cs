using Cmf.CLI.Core;
using Cmf.CLI.Core.Repository.Credentials;
using Cmf.CLI.Utilities;
using FluentAssertions;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Xunit;

namespace tests.Specs;

public class DockerLoginFailure
{
    private static readonly BasicCredential Credential = new() { Repository = "example.invalid", Username = "user", Password = "test-password" };

    [Fact]
    public async Task SyncCredentials_DockerLoginSucceeds_ReturnsSuccessfully()
    {
        var docker = new TestDockerCredentials(() => 0);

        await docker.SyncCredentials([Credential]);
    }

    [Fact]
    public async Task SyncCredentials_DockerLoginFails_ThrowsWithoutExposingPassword()
    {
        var docker = new TestDockerCredentials(() => 1);

        var error = await Assert.ThrowsAsync<CliException>(() => docker.SyncCredentials([Credential]));

        error.Message.Should().Be(string.Format(CoreMessages.DockerLoginFailed, 1));
        error.Message.Should().NotContain(Credential.Password);
    }

    [Fact]
    public async Task SyncCredentials_DockerMissing_RemainsOptional()
    {
        var docker = new TestDockerCredentials(() => throw new Win32Exception(2));

        await docker.SyncCredentials([Credential]);
    }

    private sealed class TestDockerCredentials(Func<int> run) : DockerRepositoryCredentials
    {
        protected override int RunDockerLogin(BasicCredential credential) => run();
    }
}
