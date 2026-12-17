using Cmf.CLI.Core.Enums;
using Cmf.CLI.Core.Objects;
using FluentAssertions;
using Xunit;

namespace tests.Specs;

public class DeploymentSteps
{
    [Fact]
    public void Equality_IgnoresFileNameCasingButDistinguishesConfigurationValues()
    {
        static Step Transform(string file) => new(StepType.TransformFile)
        {
            Title = "Configure host", File = file, ContentPath = "assets",
            OnInitialize = "Initialize", OnPrepare = "Prepare", OnExecute = "Execute",
            ScriptHandler = "PowerShell", ConfigPath = "host.name", Value = "Plant"
        };

        var original = Transform("Config.json");
        var equivalent = Transform("config.json");

        original.Equals(equivalent).Should().BeTrue();
        equivalent.Value = "Other";
        original.Equals(equivalent).Should().BeFalse();
    }
}
