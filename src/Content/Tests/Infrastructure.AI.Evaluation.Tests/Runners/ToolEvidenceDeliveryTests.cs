using System.Text.Json;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Helpers;
using Application.AI.Common.Services;
using Domain.AI.Evaluation;
using Domain.AI.SkillTraining;
using Domain.Common.Config.AI.SkillTraining;
using FluentAssertions;
using Infrastructure.AI.Evaluation.Runners;
using Infrastructure.AI.Evaluation.SkillTraining;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Evaluation.Tests.Runners;

/// <summary>
/// Two runners score metrics: the eval runner and the skill-training rollout runner. Every rule about the unredacted
/// scoring copy is checked on both, so a change to one cannot leave the other leaking or unable to score.
/// </summary>
public sealed class ToolEvidenceDeliveryTests
{
    private const string Secret = "PLANTED-SECRET";
    private const string Opted = "opted_in";
    private const string Plain = "plain";

    private readonly List<string> _logs = [];
    private readonly CancellationTokenSource _run = new();

    public static TheoryData<string> Runners => new() { "eval", "training" };

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_MetricOptedIn_ReceivesTheCopy(string runner)
    {
        var metric = new EvidenceMetric();

        await RunAsync(runner, new Invoker(), [metric], Opted);

        metric.Seen.Single()!.GetCalls().Single().Result.Should().Be(Secret);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_NoMetricOptedIn_NeverMakesTheCopy(string runner)
    {
        var invoker = new Invoker();

        await RunAsync(runner, invoker, [new PlainMetric(), new EvidenceMetric()], Plain);

        invoker.WasAsked.Should().Equal(false);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_AnotherMetricOptedIn_OrdinaryMetricStillSeesNothingRaw(string runner)
    {
        // An ordinary metric can be an AI judge, which sends what it is given to a model.
        var plain = new PlainMetric();

        await RunAsync(runner, new Invoker(), [plain, new EvidenceMetric()], Opted, Plain);

        plain.Seen.Should().ContainSingle().Which.Should().NotContain(Secret);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_NothingRecorded_TellsTheMetricThereIsNoCopy(string runner)
    {
        var metric = new EvidenceMetric();

        await RunAsync(runner, new Invoker { Records = false }, [metric], Opted);

        metric.Seen.Should().Equal([null]);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_MetricOptedIn_OutputHoldsNothingRaw(string runner)
    {
        var output = await RunAsync(runner, new Invoker(), [new EvidenceMetric()], Opted);

        output.Should().NotContain(Secret);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_OptedInMetricThrowsTheCopysText_LeaksItToNeitherOutputNorLogs(string runner)
    {
        // Both runners log a metric's exception, and the eval runner also puts its message in the report.
        var metric = new EvidenceMetric { Throw = true };

        var output = await RunAsync(runner, new Invoker(), [metric], Opted);

        metric.Seen.Should().ContainSingle("the metric must really have thrown");
        output.Should().NotContain(Secret);
        _logs.Should().NotBeEmpty().And.NotContain(line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_CancelledWhileAnOptedInMetricThrows_LeaksNothing(string runner)
    {
        // The training runner passes a cancellation on. The eval runner logs it and puts its message in the report.
        var metric = new EvidenceMetric { CancelWith = _run };
        string outcome;

        try
        {
            outcome = await RunAsync(runner, new Invoker(), [metric], Opted);
        }
        catch (OperationCanceledException ex)
        {
            outcome = ex.ToString();
        }

        metric.Seen.Should().ContainSingle("the metric must really have thrown");
        outcome.Should().NotContain(Secret);
        _logs.Should().NotContain(line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_TurnRecordsThenFaults_LeaksNothing(string runner)
    {
        var output = await RunAsync(runner, new Invoker { Fault = true }, [new EvidenceMetric()], Opted);

        output.Should().NotContain(Secret);
        _logs.Should().NotBeEmpty().And.NotContain(line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_MetricKeyDiffersOnlyInCase_StillReceivesTheCopy(string runner)
    {
        // Both runners look metrics up without regard to case, so the opt-in check must as well.
        var metric = new EvidenceMetric();

        await RunAsync(runner, new Invoker(), [metric], Opted.ToUpperInvariant());

        metric.Seen.Single().Should().NotBeNull();
    }

    [Fact]
    public async Task EvalRun_WithRepeats_GivesEachRepeatItsOwnCopy()
    {
        var metric = new EvidenceMetric();
        var sut = new EvalRunner(new Invoker(), [metric], new ListLogger<EvalRunner>(_logs));

        await sut.RunAsync([Dataset(Opted)], new EvalRunOptions { Repeats = 3 }, CancellationToken.None);

        metric.Seen.Should().HaveCount(3).And.OnlyHaveUniqueItems().And.NotContainNulls();
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public async Task Run_TurnRecordsThenReturnsAFailure_NeverGivesACompletedTurnsCopy(string runner)
    {
        // Something after the turn failed it, so what the turn recorded is a failed turn's.
        var metric = new EvidenceMetric();

        await RunAsync(runner, new Invoker { Fails = true }, [metric], Opted);

        metric.Seen.Should().NotContain(evidence => evidence != null);
    }

    [Fact]
    public async Task EvalRun_TurnRecordsThenReturnsAFailure_ScoresItAsAFailedTurn()
    {
        var metric = new EvidenceMetric();

        await RunAsync("eval", new Invoker { Fails = true }, [metric], Opted);

        metric.FailedSeen.Should().ContainSingle().Which.GetCalls().Single().Result.Should().Be(Secret);
    }

    [Theory]
    [InlineData(Verdict.Fail, 1.0, 1.0, Verdict.Fail)]
    [InlineData(Verdict.Pass, 1.0, 1.0, Verdict.Warn)]
    [InlineData(Verdict.Fail, 0.0, 0.0, Verdict.Warn)]
    [InlineData(Verdict.Fail, -1.0, 0.0, Verdict.Warn)]
    [InlineData(Verdict.Fail, 1.0, -1.0, Verdict.Warn)]
    public async Task EvalRun_TurnReturnsAFailure_NeverPassesWhateverTheReportOrThreshold(
        Verdict verdict, double score, double threshold, Verdict expected)
    {
        // The runner works a case's verdict out again from its scores, so a failed turn's score must not clear the bar.
        var metric = new EvidenceMetric { FailedTurnVerdict = verdict, FailedTurnScore = score };

        var result = (await new EvalRunner(new Invoker { Fails = true }, [metric], new ListLogger<EvalRunner>(_logs))
            .RunAsync([Dataset(threshold, Opted)], new EvalRunOptions(), _run.Token)).Results.Single();

        (result.Verdict, result.AggregatedScores[Opted].Score).Should().Be((expected, 0.0));
    }

    [Fact]
    public async Task EvalRun_TurnRecordsThenFaults_ReportsItsCallsApartFromTheScores()
    {
        var metric = new EvidenceMetric();

        var result = await EvalRunAsync(new Invoker { Fault = true }, metric);

        metric.FailedSeen.Should().ContainSingle().Which.GetCalls().Single().Result.Should().Be(Secret);
        result.Error.Should().NotBeNull();
        result.FailedTurnReports.Should().ContainSingle().Which.MetricKey.Should().Be(Opted);
        result.ScoresPerRepeat.SelectMany(scores => scores).Should().BeEmpty("a failed turn is not a scored repeat");
        result.AggregatedScores.Should().NotContainKey(Opted);
    }

    [Fact]
    public async Task EvalRun_MetricReportsAPassOnAFailedTurn_IsRecordedAsAWarning()
    {
        var metric = new EvidenceMetric { FailedTurnVerdict = Verdict.Pass };

        var result = await EvalRunAsync(new Invoker { Fault = true }, metric);

        var report = result.FailedTurnReports.Should().ContainSingle().Subject;
        (report.Score, report.Verdict).Should().Be((0.0, Verdict.Warn));
    }

    [Fact]
    public async Task EvalRun_FailedTurnMetricThrowsTheCopysText_LeaksItToNeitherOutputNorLogs()
    {
        var metric = new EvidenceMetric { Throw = true };

        var output = await RunAsync("eval", new Invoker { Fault = true }, [metric], Opted);

        metric.FailedSeen.Should().ContainSingle("the metric must really have thrown");
        output.Should().NotContain(Secret);
        _logs.Should().NotBeEmpty().And.NotContain(line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task EvalRun_TurnFaultsWithNoMetricThatReadsCalls_ReportsNothingForTheFailedTurn()
    {
        var result = (await new EvalRunner(new Invoker { Fault = true }, [new PlainMetric()], new ListLogger<EvalRunner>(_logs))
            .RunAsync([Dataset(Plain)], new EvalRunOptions(), _run.Token)).Results.Single();

        (result.Error is not null, result.FailedTurnReports.Count).Should().Be((true, 0));
    }

    private async Task<EvalResult> EvalRunAsync(IAgentInvoker invoker, IEvalMetric metric) =>
        (await new EvalRunner(invoker, [metric], new ListLogger<EvalRunner>(_logs))
            .RunAsync([Dataset(Opted)], new EvalRunOptions(), _run.Token)).Results.Single();

    private async Task<string> RunAsync(
        string runner, IAgentInvoker invoker, IReadOnlyList<IEvalMetric> metrics, params string[] keys)
    {
        if (runner == "eval")
        {
            var report = await new EvalRunner(invoker, metrics, new ListLogger<EvalRunner>(_logs))
                .RunAsync([Dataset(keys)], new EvalRunOptions(), _run.Token);
            return JsonSerializer.Serialize(report);
        }

        var config = new SkillTrainingConfig { DatasetPath = "d.yaml", RolloutAgentName = "worker" };
        var loader = new Mock<IEvalDatasetLoader>();
        loader.SetupGet(l => l.Extensions).Returns(["yaml"]);
        loader.Setup(l => l.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Dataset(keys));

        var results = await new GovernedRolloutRunner(
                invoker, metrics, [loader.Object],
                Mock.Of<IOptionsMonitor<SkillTrainingConfig>>(m => m.CurrentValue == config),
                new ListLogger<GovernedRolloutRunner>(_logs))
            .RunAsync("# skill", new RolloutBatch { Split = "val", BatchSize = 1, Seed = 1 }, _run.Token);
        return JsonSerializer.Serialize(results);
    }

    private static EvalDataset Dataset(params string[] keys) => Dataset(1.0, keys);

    private static EvalDataset Dataset(double threshold, params string[] keys) => new()
    {
        Name = "d",
        Cases =
        [
            new EvalCase
            {
                Id = "a",
                Input = "task",
                ExpectedOutput = "x",
                Tags = ["split:val"],
                MetricSpecs = [.. keys.Select(key => new MetricSpec { MetricKey = key, Threshold = threshold })]
            }
        ]
    };

    private static MetricScore Score(string key) =>
        new() { MetricKey = key, Score = 1.0, Verdict = Verdict.Pass };

    /// <summary>Stands in for the turn handler: claims the request for a copy, if there is one, and fills it.</summary>
    private sealed class Invoker : IAgentInvoker
    {
        public bool Records { get; init; } = true;

        public bool Fault { get; init; }

        /// <summary>Returns an unsuccessful result after recording, as a later step that fails the turn would.</summary>
        public bool Fails { get; init; }

        public List<bool> WasAsked { get; } = [];

        public async Task<AgentInvocationResult> InvokeAsync(
            EvalCase @case, IReadOnlyDictionary<string, string>? runLevelOverrides, bool forceDeterministic,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            var capture = ToolCallEvidenceCapture.ClaimCurrent();
            WasAsked.Add(capture is not null);
            if (Records)
            {
                capture?.Record(
                    [new ToolExchange("id", "file_system", $"\"{Secret}\"", Secret, HasResult: true, RoundOrdinal: 0, Threw: false)], []);
            }

            var result = new AgentInvocationResult { Success = !Fails, Output = "x" };
            return Fault
                ? throw new AgentInvocationFaultException("the turn failed") { PartialResult = result }
                : result;
        }
    }

    private sealed class EvidenceMetric : IToolEvidenceMetric
    {
        public string Key => Opted;

        public bool Throw { get; init; }

        /// <summary>When set, the metric cancels this and throws a cancellation that quotes the copy.</summary>
        public CancellationTokenSource? CancelWith { get; init; }

        public List<ToolCallEvidence?> Seen { get; } = [];

        public List<FailedTurnToolCallEvidence> FailedSeen { get; } = [];

        public Verdict FailedTurnVerdict { get; init; } = Verdict.Fail;

        public double FailedTurnScore { get; init; }

        public Task<MetricScore> ScoreAsync(
            EvalCase @case, AgentInvocationResult output, MetricSpec spec, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The runner must use the overload that takes the copy.");

        public Task<MetricScore> ScoreAsync(
            EvalCase @case, AgentInvocationResult output, ToolCallEvidence? evidence, MetricSpec spec,
            CancellationToken cancellationToken)
        {
            Seen.Add(evidence);
            CancelWith?.Cancel();
            if (CancelWith is not null)
                throw new OperationCanceledException($"stopped at '{evidence!.GetCalls()[0].Result}'");

            return Throw
                ? throw new FormatException(
                    $"bad value '{evidence!.GetCalls()[0].Result}'", new InvalidOperationException(Secret))
                : Task.FromResult(Score(Key));
        }

        public Task<MetricScore> ScoreFailedTurnAsync(
            EvalCase @case, AgentInvocationResult output, FailedTurnToolCallEvidence evidence, MetricSpec spec,
            CancellationToken cancellationToken)
        {
            FailedSeen.Add(evidence);
            return Throw
                ? throw new FormatException($"bad value '{evidence.GetCalls()[0].Result}'")
                : Task.FromResult(new MetricScore { MetricKey = Key, Score = FailedTurnScore, Verdict = FailedTurnVerdict });
        }
    }

    private sealed class PlainMetric : IEvalMetric
    {
        public string Key => Plain;

        public List<string> Seen { get; } = [];

        public Task<MetricScore> ScoreAsync(
            EvalCase @case, AgentInvocationResult output, MetricSpec spec, CancellationToken cancellationToken)
        {
            Seen.Add($"{output} {JsonSerializer.Serialize(output)} {ToolCallEvidenceCapture.ClaimCurrent()}");
            return Task.FromResult(Score(Key));
        }
    }

    private sealed class ListLogger<T>(List<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Add($"{formatter(state, exception)} {exception}");
    }
}
