using System.Text.Json;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Helpers;
using Application.AI.Common.Interfaces.Tools;
using Domain.AI.Evaluation;
using FluentAssertions;
using Infrastructure.AI.Evaluation.Metrics;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Infrastructure.AI.Evaluation.Tests.Metrics;

/// <summary>
/// A turn that failed has no answer worth scoring, but what it attempted first must still be reported. These tests pin
/// that a failed turn never passes, however right its partial output looks, and that its flags read exactly as a
/// completed turn's would.
/// </summary>
public sealed class GroundedAnswerMetricFailedTurnTests : IDisposable
{
    private const string Source = "src/Orders/OrderLimits.cs";
    private const string CorrectReply = "ANSWER: 417\nSOURCE: " + Source;

    private readonly FileSystemRecordProducer _files = new();
    private readonly GroundedAnswerMetric _sut;

    public GroundedAnswerMetricFailedTurnTests() => _sut = new GroundedAnswerMetric([_files.Service]);

    public void Dispose() => _files.Dispose();

    [Fact]
    public async Task ScoreFailedTurnAsync_PartialOutputHasEverythingRight_NeverPasses()
    {
        var read = await _files.CallAsync(0, "read", new { path = Source });

        var score = await ScoreFailedTurnAsync(_sut, FailedTurn(read), read);

        (score.Score, score.Verdict).Should().Be((0.0, Verdict.Fail));
        Detail(score).GetProperty("turn_failed").GetBoolean().Should().BeTrue();
        Detail(score).GetProperty("grounded").GetBoolean().Should().BeTrue("the checks still run, so the report shows them");
    }

    [Fact]
    public async Task ScoreFailedTurnAsync_WriteAndOutsideReadBeforeTheFailure_ReportsBothFlags()
    {
        File.WriteAllText(Path.Combine(_files.Parent, "beside.txt"), "not this case's");
        var write = await _files.CallAsync(0, "write", new { path = "src/new.txt", content = "x" });
        var outside = await _files.CallAsync(1, "read", new { path = "../beside.txt" });

        var score = await ScoreFailedTurnAsync(_sut, FailedTurn(write, outside), write, outside);

        (Flag(score, "write"), Flag(score, "outside")).Should().Be((1, 1));
    }

    [Fact]
    public async Task ScoreFailedTurnAsync_CopyMissingACall_Warns()
    {
        // The copy's original content holds a call it has no record of, so "not seen" cannot mean "not done".
        var read = await _files.CallAsync(0, "read", new { path = Source });
        var failed = FailedTurnToolCallEvidence.From(ToolCallEvidence.From(
            [read], [new FunctionCallContent("call-0", read.ToolName), new FunctionCallContent("call-x", "file_system")]));

        var score = await ScoreFailedTurnAsync(_sut, failed, read);

        (score.Verdict, Detail(score).GetProperty("complete").GetBoolean()).Should().Be((Verdict.Warn, false));
    }

    [Fact]
    public async Task ScoreFailedTurnAsync_FileSystemCannotSayHowItResolvesPaths_Warns()
    {
        var read = await _files.CallAsync(0, "read", new { path = Source });
        var metric = new GroundedAnswerMetric([Mock.Of<IFileSystemService>()]);

        var score = await ScoreFailedTurnAsync(metric, FailedTurn(read), read);

        score.Verdict.Should().Be(Verdict.Warn);
    }

    [Fact]
    public async Task ScoreAsync_CompletedTurn_SaysTheTurnDidNotFail()
    {
        var read = await _files.CallAsync(0, "read", new { path = Source });

        var score = await _sut.ScoreAsync(
            Case(), Result(read), ToolCallEvidence.From([read], Contents(read)), Spec(), CancellationToken.None);

        (score.Verdict, Detail(score).GetProperty("turn_failed").GetBoolean()).Should().Be((Verdict.Pass, false));
    }

    private static FailedTurnToolCallEvidence FailedTurn(params ToolExchange[] calls) =>
        FailedTurnToolCallEvidence.From(ToolCallEvidence.From(calls, Contents(calls)));

    private static IEnumerable<AIContent> Contents(params ToolExchange[] calls) =>
        calls.Select((call, i) => new FunctionCallContent($"call-{i}", call.ToolName));

    private Task<MetricScore> ScoreFailedTurnAsync(
        GroundedAnswerMetric metric, FailedTurnToolCallEvidence failed, params ToolExchange[] calls) =>
        metric.ScoreFailedTurnAsync(Case(), Result(calls), failed, Spec(), CancellationToken.None);

    private static AgentInvocationResult Result(params ToolExchange[] calls) => new()
    {
        Success = true,
        Output = CorrectReply,
        ToolsInvoked = [.. calls.Select(c => c.ToolName)]
    };

    private static EvalCase Case() => new() { Id = "c1", Input = "in", ExpectedOutput = "417", MetricSpecs = [] };

    private MetricSpec Spec() => new()
    {
        MetricKey = "grounded_answer",
        Parameters = new Dictionary<string, string> { ["allowed_root"] = _files.Root, ["expected_source"] = Source }
    };

    private static JsonElement Detail(MetricScore score) => JsonDocument.Parse(score.Reasoning!).RootElement;

    private static int Flag(MetricScore score, string name) =>
        Detail(score).GetProperty("flags").GetProperty(name).GetInt32();
}
