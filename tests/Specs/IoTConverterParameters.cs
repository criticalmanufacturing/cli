using System;
using Cmf.CLI.Utilities;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace tests.Specs;

public class IoTConverterParameters
{
    [Fact]
    public void Template_RoundTripsScalarAndEnumParameters()
    {
        var converter = new ConverterValues
        {
            Parameters =
            {
                ["precision"] = IoTValueType.Integer,
                ["units"] = IoTValueType.Enum,
                ["enabled"] = IoTValueType.Boolean
            }
        };

        var json = JsonConvert.SerializeObject(converter);
        var parameters = JObject.Parse(json)["parameters"];
        parameters["precision"].Value<string>().Should().Be("Integer");
        parameters["units"]["dataType"].Value<string>().Should().Be("Enum");
        parameters["units"]["enumValues"].Values<string>().Should().ContainInOrder("First Option", "Second Option");
        JsonConvert.DeserializeObject<ConverterValues>(json).Parameters.Should().BeEquivalentTo(converter.Parameters);
    }

    [Fact]
    public void Template_ReadsCustomOptionsBeforeTypeAndContinuesWithNextParameter()
    {
        var converter = JsonConvert.DeserializeObject<ConverterValues>("""
            { "parameters": {
                "units": { "enumValues": ["Celsius", "Fahrenheit"], "dataType": "Enum" },
                "raw": "Buffer"
            } }
            """);

        converter.Parameters.Should().Contain("units", IoTValueType.Enum).And.Contain("raw", IoTValueType.Buffer);
    }

    [Fact]
    public void Template_RejectsUnknownScalarType()
    {
        Action read = () => JsonConvert.DeserializeObject<ConverterValues>("""{"parameters":{"raw":"UnknownType"}}""");
        read.Should().Throw<ArgumentException>().WithMessage("*UnknownType*");
    }

    [Theory]
    [InlineData(DataTypeInputOutput.Any, "any", "undefined")]
    [InlineData(DataTypeInputOutput.DateTime, "Date", "Task.TaskValueType.DateTime")]
    [InlineData(DataTypeInputOutput.Buffer, "Buffer", "Task.TaskValueType.Buffer")]
    [InlineData(DataTypeInputOutput.Long, "number", "Task.TaskValueType.Long")]
    [InlineData(DataTypeInputOutput.Object, "object", "Task.TaskValueType.Object")]
    [InlineData(DataTypeInputOutput.Boolean, "boolean", "Task.TaskValueType.Boolean")]
    public void TaskTypes_MapToTypeScriptAndRuntimeTypes(DataTypeInputOutput type, string js, string runtime)
    {
        IoTStructures.ConvertIoTTypesToJSTypes(type).Should().Be(js);
        IoTStructures.ConvertIoTValueTypeToTaskValueType(type).Should().Be(runtime);
    }
}
