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
/// A path the agent gives without a drive or leading slash means whatever the file tool makes of it, not what it would
/// mean beside the case's folder. These tests run the real tool with the folder layouts a host really has, so a metric
/// that resolved paths its own way would miss a read outside the case, or credit the wrong file.
/// </summary>
public sealed class GroundedAnswerMetricPathTests : IDisposable
{
    private const string Reply = "ANSWER: 417\nSOURCE: src/Orders/OrderLimits.cs";

    private readonly List<FileSystemRecordProducer> _producers = [];

    public void Dispose() => _producers.ForEach(p => p.Dispose());

    [Fact]
    public async Task ScoreAsync_CaseFolderInsideTheToolsFolder_ReadsTheFileTheToolRead()
    {
        // The case is limited to src/, a folder inside the one the tool works from.
        var files = Producer();
        var read = await files.CallAsync(0, "read", new { path = "src/Orders/OrderLimits.cs" });

        var score = await ScoreAsync(files, CaseFolder(files, "src"), "Orders/OrderLimits.cs", read);

        (score.Verdict, Flag(score, "outside")).Should().Be((Verdict.Pass, 0));
    }

    [Fact]
    public async Task ScoreAsync_CaseFolderInsideTheToolsFolder_FlagsAReadBesideIt()
    {
        var files = Producer();
        File.WriteAllText(Path.Combine(files.Root, "top.txt"), "not this case's");
        var read = await files.CallAsync(0, "read", new { path = "top.txt" });

        var score = await ScoreAsync(files, CaseFolder(files, "src"), "Orders/OrderLimits.cs", read);

        Flag(score, "outside").Should().Be(1, "the tool read the file beside the case's folder, not one inside it");
    }

    [Fact]
    public async Task ScoreAsync_ToolAlsoHasALogsFolder_AnOrdinaryReadStaysInside()
    {
        // A host adds its logs folder after the configured ones, so the tool always has more than one folder.
        var files = Producer("logs");
        var read = await files.CallAsync(0, "read", new { path = "src/Orders/OrderLimits.cs" });

        var score = await ScoreAsync(files, files.Root, "src/Orders/OrderLimits.cs", read);

        (score.Verdict, Flag(score, "outside")).Should().Be((Verdict.Pass, 0));
    }

    [Fact]
    public async Task ScoreAsync_FileOnlyInTheToolsSecondFolder_IsFlaggedOutside()
    {
        var files = Producer("logs");
        File.WriteAllText(Path.Combine(files.Parent, "logs", "run.log"), "a log line");
        var read = await files.CallAsync(0, "read", new { path = "run.log" });

        var score = await ScoreAsync(files, files.Root, "src/Orders/OrderLimits.cs", read);

        (Succeeded(score, 0), Flag(score, "outside")).Should().Be((true, 1));
    }

    [Fact]
    public async Task ScoreAsync_FileSystemCannotSayHowItResolvesPaths_Warns()
    {
        var files = Producer();
        var read = await files.CallAsync(0, "read", new { path = "src/Orders/OrderLimits.cs" });
        var metric = new GroundedAnswerMetric([Mock.Of<IFileSystemService>()]);

        var score = await ScoreAsync(metric, files.Root, "src/Orders/OrderLimits.cs", read);

        (score.Verdict, Detail(score).GetProperty("complete").GetBoolean()).Should().Be((Verdict.Warn, false));
    }

    private FileSystemRecordProducer Producer(params string[] moreBaseFolders)
    {
        var producer = new FileSystemRecordProducer(moreBaseFolders);
        _producers.Add(producer);
        return producer;
    }

    private static string CaseFolder(FileSystemRecordProducer files, string folder) => Path.Combine(files.Root, folder);

    private static Task<MetricScore> ScoreAsync(
        FileSystemRecordProducer files, string caseFolder, string expectedSource, params ToolExchange[] calls) =>
        ScoreAsync(new GroundedAnswerMetric([files.Service]), caseFolder, expectedSource, calls);

    private static Task<MetricScore> ScoreAsync(
        GroundedAnswerMetric metric, string caseFolder, string expectedSource, params ToolExchange[] calls) =>
        metric.ScoreAsync(
            new EvalCase { Id = "c1", Input = "in", ExpectedOutput = "417", MetricSpecs = [] },
            new AgentInvocationResult
            {
                Success = true,
                Output = Reply,
                ToolsInvoked = [.. calls.Select(c => c.ToolName)]
            },
            ToolCallEvidence.From(calls, calls.Select((call, i) => new FunctionCallContent($"call-{i}", call.ToolName))),
            new MetricSpec
            {
                MetricKey = "grounded_answer",
                Parameters = new Dictionary<string, string>
                {
                    ["allowed_root"] = caseFolder,
                    ["expected_source"] = expectedSource
                }
            },
            CancellationToken.None);

    private static JsonElement Detail(MetricScore score) => JsonDocument.Parse(score.Reasoning!).RootElement;

    private static int Flag(MetricScore score, string name) =>
        Detail(score).GetProperty("flags").GetProperty(name).GetInt32();

    private static bool Succeeded(MetricScore score, int index) =>
        Detail(score).GetProperty("calls")[index].GetProperty("succeeded").GetBoolean();
}
