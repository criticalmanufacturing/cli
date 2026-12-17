using Cmf.CLI.Builders;
using Cmf.CLI.Core.Objects;
using Cmf.CLI.Core.Utilities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO.Abstractions.TestingHelpers;
using tests.Mocks;
using Xunit;

namespace tests.Specs;

public class TestBuildCommand
{
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void ProcessCommand_WithCondition(bool? condition)
    {
        var mockProcessStartInfoCLI = new Mock<IProcessStartInfoCLI>();

        mockProcessStartInfoCLI.Setup(process => process.ExitCode).Returns(0);
        mockProcessStartInfoCLI.Setup(process => process.BeginOutputReadLine());
        mockProcessStartInfoCLI.Setup(process => process.BeginErrorReadLine());
        mockProcessStartInfoCLI.Setup(process => process.WaitForExit());
        mockProcessStartInfoCLI.Setup(process => process.Dispose());
        mockProcessStartInfoCLI.Setup(ps => ps.Start()).Returns(new Process());

        ExecutionContext.ServiceProvider = (new ServiceCollection())
            .AddSingleton(mockProcessStartInfoCLI.Object)
            .BuildServiceProvider();

        var command = new MockProcessCommand();

        if (condition != null)
        {
            command.ConditionForExecute = () => condition ?? true;
        }

        command.Steps = new List<ProcessBuildStep>()
        {
            {
                new ProcessBuildStep() {
                    Command = "TestCommand",
                    Args = new string[]{"string1", "string2"},
                    WorkingDirectory = new MockFileSystem().DirectoryInfo.New("Test")
                }
            }
        }.ToArray();

        var _ = (condition ?? true) ? command.Condition().Should().BeTrue() : command.Condition().Should().BeFalse();

        command.Exec();

        Times times = (condition ?? true) ? Times.Once() : Times.Never();

        mockProcessStartInfoCLI.Verify(ps => ps.Start(), times);
        mockProcessStartInfoCLI.Verify(process => process.BeginOutputReadLine(), times);
        mockProcessStartInfoCLI.Verify(process => process.BeginErrorReadLine(), times);
        mockProcessStartInfoCLI.Verify(process => process.BeginOutputReadLine(), times);
        mockProcessStartInfoCLI.Verify(process => process.WaitForExit(), times);
        mockProcessStartInfoCLI.Verify(process => process.ExitCode, times);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(19)]
    public void ProcessCommand_AppliesStepEnvironmentAndReportsFailedExit(int exitCode)
    {
        var variables = new StringDictionary
        {
            ["replace"] = "inherited",
            ["unset"] = "inherited",
            ["keep"] = "inherited"
        };
        var process = new Mock<IProcessStartInfoCLI>();
        process.SetupAllProperties();
        process.SetupGet(p => p.EnvironmentVariables).Returns(variables);
        process.SetupGet(p => p.ExitCode).Returns(exitCode);
        var fileSystem = new MockFileSystem();
        var workingDirectory = fileSystem.DirectoryInfo.New("package");
        var command = new MockProcessCommand
        {
            Steps = new[]
            {
                new ProcessBuildStep
                {
                    Command = "build-tool",
                    Args = new[] { "build", "--quiet" },
                    WorkingDirectory = workingDirectory,
                    EnvironmentVariables = new Dictionary<string, string>
                    {
                        ["replace"] = "step",
                        ["unset"] = null,
                        ["new"] = "step"
                    }
                }
            }
        };
        using var services = new ServiceCollection().AddSingleton(process.Object).BuildServiceProvider();
        var previousServices = ExecutionContext.ServiceProvider;
        try
        {
            ExecutionContext.ServiceProvider = services;
            if (exitCode == 0)
            {
                command.Exec();
            }
            else
            {
                Action execute = () => command.Exec();
                execute.Should().Throw<CliException>().WithMessage("*build-tool build --quiet*Exit code 19*");
            }

            variables["replace"].Should().Be("step");
            variables.ContainsKey("unset").Should().BeFalse();
            variables["new"].Should().Be("step");
            variables["keep"].Should().Be("inherited");
            process.Object.Arguments.Should().Be("build --quiet");
            process.Object.WorkingDirectory.Should().Be(workingDirectory.FullName);
            process.Verify(p => p.Start(), Times.Once);
        }
        finally
        {
            ExecutionContext.ServiceProvider = previousServices;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void ExecuteCommand_WithCondition(bool? condition)
    {
        bool commandWasCalled = false;
        var command = new ExecuteCommand<MockBaseCommand>()
        {
            Command = new MockBaseCommand(),
            DisplayName = "cmf iot lib command",
            Execute = command =>
            {
                commandWasCalled = true;
            }
        };

        if (condition != null)
        {
            command.ConditionForExecute = () => condition ?? true;
        }
        command.Exec();

        var _ = (condition ?? true) ? commandWasCalled.Should().BeTrue() : commandWasCalled.Should().BeFalse();
    }
}