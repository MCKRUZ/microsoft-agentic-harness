using System.Reflection;
using System.Text.Json;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Helpers;
using Application.AI.Common.Services;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Application.AI.Common.Tests.Evaluation;

/// <summary>
/// The scoring copy is not redacted, so these tests pin both what it keeps and the ways it must not leak.
/// </summary>
public sealed class ToolCallEvidenceTests
{
    private const string Secret = "PLANTED-SECRET-5551234";

    [Fact]
    public void From_OrdinaryCall_KeepsTheArgumentsAndResultUnchanged()
    {
        const string arguments = """{"path":"src/a'b.cs"}""";

        var call = From(Exchange(arguments, Secret)).GetCalls().Single();

        (call.ToolName, call.Arguments, call.Result, call.ResultWasCut)
            .Should().Be(("file_system", arguments, Secret, false));
    }

    [Fact]
    public void From_CallThatNeverFinished_HasNoResult() =>
        From(new ToolExchange("id", "t", "{}", null, HasResult: false, RoundOrdinal: 0, Threw: false))
            .GetCalls().Single().Result.Should().BeNull();

    [Fact]
    public void From_ArgumentsAtTheLimit_KeepsThem() =>
        From(Exchange(new string('a', ToolCallEvidence.MaxPayloadChars), null))
            .GetCalls().Single().Arguments.Should().HaveLength(ToolCallEvidence.MaxPayloadChars);

    [Fact]
    public void From_ArgumentsOverTheLimit_DropsThemWhole()
    {
        // Half a request could hide the part that matters, so a metric must see it as unreadable, not as shorter.
        From(Exchange(new string('a', ToolCallEvidence.MaxPayloadChars + 1), null))
            .GetCalls().Single().Arguments.Should().BeNull();
    }

    [Fact]
    public void From_ResultOverTheLimit_CutsItAndSaysSo()
    {
        var call = From(Exchange("{}", new string('r', ToolCallEvidence.MaxPayloadChars + 1)))
            .GetCalls().Single();

        (call.Result!.Length, call.ResultWasCut).Should().Be((ToolCallEvidence.MaxPayloadChars, true));
    }

    [Fact]
    public void From_ResultAtTheLimit_IsNotReportedAsCut() =>
        From(Exchange("{}", new string('r', ToolCallEvidence.MaxPayloadChars)))
            .GetCalls().Single().ResultWasCut.Should().BeFalse();

    [Theory]
    [InlineData(0, ToolCallEvidenceGaps.None)]
    [InlineData(ToolCallEvidence.MaxCalls, ToolCallEvidenceGaps.None)]
    [InlineData(ToolCallEvidence.MaxCalls + 1, ToolCallEvidenceGaps.TooManyCalls)]
    public void From_ReportsWhetherEveryCallWasKept(int count, ToolCallEvidenceGaps expected)
    {
        var evidence = From([.. Enumerable.Range(0, count).Select(i => Exchange("{}", "r", $"call-{i}"))]);

        (evidence.Gaps, evidence.HasEveryCall, evidence.GetCalls().Count)
            .Should().Be((expected, expected == ToolCallEvidenceGaps.None, Math.Min(count, ToolCallEvidence.MaxCalls)));
    }

    /// <summary>
    /// Turns whose saved records cannot show everything that happened, with the reason the copy gives. Each starts
    /// with one good call.
    /// </summary>
    private static readonly Dictionary<string, (AIContent[] Turn, ToolCallEvidenceGaps Gap)> s_unclear = new()
    {
        ["two calls share an ID"] = ([Call("a", "write"), Result("a")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["two calls share an ID and the second has no result"] = ([Call("a", "write")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["two results share an ID"] = ([Result("a")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["a call has no ID"] = ([Call("")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["a call has no name"] = ([Call("b", name: "")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["a result has no call"] = ([Result("b")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["a result has no ID"] = ([Result("")], ToolCallEvidenceGaps.UnmatchedCalls),
        ["the model provider ran a tool itself"] =
            ([new McpServerToolCallContent("b", "write", "server")], ToolCallEvidenceGaps.UnrecognizedContent),
        ["the model provider returned its own tool's result"] =
            ([new McpServerToolResultContent("b")], ToolCallEvidenceGaps.UnrecognizedContent),
        ["another kind of result uses a call's ID"] =
            ([Call("b"), new McpServerToolResultContent("b")], ToolCallEvidenceGaps.UnrecognizedContent),
        ["a call is waiting for approval"] =
            ([new ToolApprovalRequestContent("r", Call("b", "write"))], ToolCallEvidenceGaps.UnrecognizedContent),
        ["a call was approved or refused"] =
            ([new ToolApprovalResponseContent("r", true, Call("b", "write"))], ToolCallEvidenceGaps.UnrecognizedContent),
        ["content of a kind nobody has checked"] = ([new AIContent()], ToolCallEvidenceGaps.UnrecognizedContent)
    };

    public static TheoryData<string> UnclearTurns => [.. s_unclear.Keys];

    [Theory]
    [MemberData(nameof(UnclearTurns))]
    public void From_ExtractedCallsCannotShowTheWholeTurn_IsIncompleteAndSaysWhy(string turn)
    {
        // The saved records are paired by ID and keep only the first call with each one. That suits replay. Scored, it
        // can hide a forbidden call, or give a failed read the result of a later call.
        var (content, gap) = s_unclear[turn];

        var evidence = FromTurn([Call("a"), Result("a"), .. content]);

        (evidence.HasEveryCall, evidence.Gaps).Should().Be((false, gap));
    }

    [Fact]
    public void From_EveryCallIsClear_IsComplete()
    {
        // The other direction: text, reasoning, usage, a call that never finished and results out of order are
        // all ordinary.
        FromTurn([new TextContent("hi"), new TextReasoningContent("hm"), new UsageContent(), Call("a"), Call("b"), Result("b"), Result("a"), Call("c")])
            .HasEveryCall.Should().BeTrue();
    }

    [Fact]
    public void Evidence_PrintedOrSerialized_ShowsNoContent()
    {
        var evidence = From(Exchange($"{{\"x\":\"{Secret}\"}}", Secret));
        var call = evidence.GetCalls().Single();

        string[] renderings =
        [
            evidence.ToString()!, call.ToString()!, $"{evidence.GetCalls()}",
            JsonSerializer.Serialize(evidence), JsonSerializer.Serialize(call),
            JsonSerializer.Serialize(evidence.GetCalls())
        ];

        renderings.Should().AllSatisfy(text => text.Should().NotContain(Secret));
    }

    [Fact]
    public void Evidence_IsNotAMemberOfAnyResultOrStoredType()
    {
        // Anything that can hold the copy can carry it into a store, a stream, a log or another model's prompt. Only
        // the types below may hold it. The scan covers every type in this assembly, including the conversation
        // records and the invocation result.
        Type[] holders =
        [
            typeof(ToolCallEvidence), typeof(EvidencedToolCall), typeof(FailedTurnToolCallEvidence),
            typeof(ToolCallEvidenceCapture)
        ];
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        var leaks = typeof(ToolCallEvidence).Assembly.GetTypes()
            .Where(type => !IsOrIsInside(type, holders))
            .SelectMany(type => type.GetFields(all).Where(field => Mentions(field.FieldType)))
            .Select(field => $"{field.DeclaringType}.{field.Name}");

        leaks.Should().BeEmpty();
    }

    [Fact]
    public void Evidence_ReachesMetricsOnlyThroughTheOptInInterface() =>
        typeof(IEvalMetric).GetMethods().SelectMany(method => method.GetParameters())
            .Should().NotContain(parameter => Mentions(parameter.ParameterType));

    private static bool IsOrIsInside(Type? type, Type[] holders) =>
        type is not null && (holders.Contains(type) || IsOrIsInside(type.DeclaringType, holders));

    private static bool Mentions(Type type) =>
        type == typeof(ToolCallEvidence) || type == typeof(EvidencedToolCall) || type == typeof(FailedTurnToolCallEvidence)
        || (type.HasElementType && Mentions(type.GetElementType()!))
        || type.GetGenericArguments().Any(Mentions);

    private static ToolExchange Exchange(string? arguments, string? result, string callId = "call") =>
        new(callId, "file_system", arguments, result, HasResult: true, RoundOrdinal: 0, Threw: false);

    private static ToolCallEvidence From(params ToolExchange[] exchanges) =>
        ToolCallEvidence.From(exchanges, exchanges.Select(exchange => Call(exchange.CallId)));

    /// <summary>Goes through the real extractor, because the risk is in what it leaves out.</summary>
    private static ToolCallEvidence FromTurn(AIContent[] contents) => ToolCallEvidence.From(
        ToolCallTranscriptExtractor.Extract([new ChatMessage(ChatRole.Assistant, contents)], NullLogger.Instance),
        contents);

    private static FunctionCallContent Call(string id, string name = "read") => new(id, name);

    private static FunctionResultContent Result(string id) => new(id, "done");
}
