using System.Text.Json;
using System.Text.Json.Nodes;
using Application.AI.Common.Services.Tools;
using FluentAssertions;

namespace Application.AI.Common.Tests.Services.Tools;

/// <summary>
/// Tests for <see cref="ToolCallOperationReader"/>: governance must read the operation and parameters a tool
/// will act on, and must report "unreadable" rather than guess when it cannot.
/// </summary>
public sealed class ToolCallOperationReaderTests
{
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    [Fact]
    public void Read_ModelCallShape_ReadsOperationAndParametersJson()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = Json("read"),
            ["parametersJson"] = Json(new { path = "src/app.cs" })
        });

        call.Name.Should().Be("read");
        call.Parameters.Should().ContainKey("path").WhoseValue.Should().Be("src/app.cs");
    }

    [Fact]
    public void Read_FlatPlanStepShape_ReadsEveryArgumentButTheOperationAsAParameter()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = "write", ["path"] = Json("src/app.cs"), ["content"] = "x"
        });

        call.Name.Should().Be("write");
        call.Parameters.Should().BeEquivalentTo(new Dictionary<string, object?> { ["path"] = "src/app.cs", ["content"] = "x" });
    }

    [Fact]
    public void Read_ParametersAreCaseInsensitive_AsTheToolsReadThem()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?> { ["PATH"] = ".git/config" });

        call.Parameters!["path"].Should().Be(".git/config");
    }

    [Fact]
    public void Read_NoOperation_IsNoneNotUnreadable()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?> { ["query"] = "x" });

        call.Name.Should().BeNull();
        call.IsNameUnreadable.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(NullOperations))]
    public void Read_NullOperation_IsNone(object? operation)
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?> { ["operation"] = operation });

        call.IsNameUnreadable.Should().BeFalse();
        call.Name.Should().BeNull();
    }

    public static TheoryData<object?> NullOperations => new() { null, JsonSerializer.SerializeToElement<object?>(null) };

    [Theory]
    [MemberData(nameof(UnreadableOperations))]
    public void Read_OperationThatIsNotAString_IsUnreadable(object operation)
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?> { ["operation"] = operation });

        call.IsNameUnreadable.Should().BeTrue();
    }

    public static TheoryData<object> UnreadableOperations => new()
    {
        JsonValue.Create("write")!, JsonSerializer.SerializeToElement(42), new[] { "write" }
    };

    [Fact]
    public void Read_ParametersJsonAndATopLevelArgumentNameTheSameParameter_AreUnreadable()
    {
        // The tool might read either; checking one while it reads the other is no check.
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = "read",
            ["parametersJson"] = Json(new { path = "src/app.cs" }),
            ["Path"] = ".ssh/id_rsa"
        });

        call.AreParametersUnreadable.Should().BeTrue();
        call.Name.Should().Be("read");
    }

    [Fact]
    public void Read_TopLevelArgumentsDifferingOnlyInCase_AreUnreadable()
    {
        var call = ToolCallOperationReader.Read(
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["path"] = "src/app.cs", ["PATH"] = ".env" });

        call.AreParametersUnreadable.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(UnreadableParametersJson))]
    public void Read_ParametersJsonInAShapeItCannotParse_IsUnreadable(object parametersJson)
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = "read", ["parametersJson"] = parametersJson
        });

        call.AreParametersUnreadable.Should().BeTrue();
    }

    public static TheoryData<object> UnreadableParametersJson => new()
    {
        new JsonObject { ["path"] = ".env" },
        new Dictionary<string, object?> { ["path"] = ".env" },
        "\"{\\\"path\\\":\\\".env\\\"}\"",
        "not json"
    };

    [Fact]
    public void Read_ParametersJsonAsAJsonObjectString_IsRead()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = "read", ["parametersJson"] = "{\"path\":\"config/.env\"}"
        });

        call.Parameters!["path"].Should().Be("config/.env");
    }

    [Fact]
    public void Read_OperationOnlyUnderAnotherCase_InACaseSensitiveDictionary_IsUnreadableNotAbsent()
    {
        // An MCP call's arguments compare keys with case. "Operation" alone may still be the operation the
        // receiving tool runs, so reading it as "no operation" would skip every operation-scoped Deny.
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["Operation"] = "write", ["path"] = "src/app.cs"
        });

        call.IsNameUnreadable.Should().BeTrue();
    }

    [Fact]
    public void Read_OperationUnderTwoSpellings_InACaseSensitiveDictionary_IsUnreadable()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["operation"] = "read", ["OPERATION"] = "write"
        });

        call.IsNameUnreadable.Should().BeTrue();
    }

    [Fact]
    public void Read_ParametersJsonOnlyUnderAnotherCase_InACaseSensitiveDictionary_IsUnreadable()
    {
        // The tool may bind "ParametersJson" as its parameters; dropping it would hide the path inside it.
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["operation"] = "read", ["ParametersJson"] = "{\"path\":\".ssh/id_rsa\"}"
        });

        call.AreParametersUnreadable.Should().BeTrue();
    }

    [Fact]
    public void Read_OperationUnderAnotherCase_InACaseInsensitiveDictionary_IsReadAsTheOperation()
    {
        // The other direction: a plan step's dictionary ignores case, so "Operation" is the operation.
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Operation"] = "write", ["ParametersJson"] = "{\"path\":\"src/app.cs\"}"
        });

        call.Name.Should().Be("write");
        call.Parameters!["path"].Should().Be("src/app.cs");
    }

    [Fact]
    public void Read_BlankOrNullParametersJson_IsNoParameters()
    {
        var call = ToolCallOperationReader.Read(new Dictionary<string, object?>
        {
            ["operation"] = "list", ["parametersJson"] = " "
        });

        call.Parameters.Should().BeEmpty();
    }
}
