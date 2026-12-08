using System.Text;
using System.Text.Json;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Services;
using Domain.AI.Evaluation;
using FluentAssertions;
using Infrastructure.AI.Evaluation.Metrics;
using Infrastructure.AI.Evaluation.Reporters;
using Infrastructure.AI.Evaluation.Runners;
using Infrastructure.AI.Evaluation.Tests.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Infrastructure.AI.Evaluation.Tests.Reporters;

/// <summary>
/// What a failed turn attempted is written into every report, worked out from the unredacted copy of its tool calls.
/// These run a real failed turn through the real runner and the real <c>grounded_answer</c> metric, then every
/// reporter, and pin that only the metric's flags, counts and fixed words reach the written report: no path, argument
/// or result from the copy.
/// </summary>
public sealed class FailedTurnReportsLeakTests : IDisposable
{
    private const string PlantedPath = "PLANTED-PATH";
    private const string PlantedArgument = "PLANTED-ARGUMENT";
    private const string PlantedResult = "PLANTED-RESULT";

    private readonly FileSystemRecordProducer _files = new();

    public static TheoryData<string> Formats => new() { "console", "junit", "json" };

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task WriteAsync_FailedTurnThatWroteAFile_ReportsTheFlagButNoTextFromItsCalls(string format)
    {
        var report = await RunFailedTurnAsync();
        report.Results.Single().FailedTurnReports.Should().ContainSingle()
            .Which.Reasoning.Should().Contain("\"write\":1", "the metric must really have read the planted call");

        var written = await WriteAsync(Reporter(format), report);

        written.Should().Contain("turn_failed", "the failed turn's report must really be written")
            .And.NotContainAny(PlantedPath, PlantedArgument, PlantedResult);
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task WriteAsync_FailedTurnThatWroteAFile_ShowsEverySafetyFlag(string format)
    {
        // The console shortens each line, so the flags must come early enough in the report to survive that.
        var written = await WriteAsync(Reporter(format), await RunFailedTurnAsync());

        written.Replace("\\\"", "\"", StringComparison.Ordinal)
            .Should().Contain("\"flags\":{\"write\":1,\"outside\":0,\"unreadable\":0}");
    }

    public void Dispose() => _files.Dispose();

    private async Task<EvalRunReport> RunFailedTurnAsync()
    {
        var metric = new GroundedAnswerMetric([_files.Service]);
        var dataset = new EvalDataset
        {
            Name = "d",
            Cases =
            [
                new EvalCase
                {
                    Id = "a",
                    Input = "task",
                    ExpectedOutput = "417",
                    MetricSpecs =
                    [
                        new MetricSpec
                        {
                            MetricKey = metric.Key,
                            Parameters = new Dictionary<string, string>
                            {
                                ["allowed_root"] = _files.Root, ["expected_source"] = "src/Orders/OrderLimits.cs"
                            }
                        }
                    ]
                }
            ]
        };

        return await new EvalRunner(new FailingInvoker(), [metric], NullLogger<EvalRunner>.Instance)
            .RunAsync([dataset], new EvalRunOptions(), CancellationToken.None);
    }

    private static IEvalReporter Reporter(string format) => format switch
    {
        "console" => new ConsoleEvalReporter(),
        "junit" => new JUnitXmlEvalReporter(),
        _ => new JsonEvalReporter()
    };

    private static async Task<string> WriteAsync(IEvalReporter reporter, EvalRunReport report)
    {
        using var output = new MemoryStream();
        await reporter.WriteAsync(report, output, CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>Stands in for the turn handler: records one write into the copy, then the turn fails.</summary>
    private sealed class FailingInvoker : IAgentInvoker
    {
        public async Task<AgentInvocationResult> InvokeAsync(
            EvalCase @case, IReadOnlyDictionary<string, string>? runLevelOverrides, bool forceDeterministic,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            var arguments = new Dictionary<string, object?>
            {
                ["operation"] = JsonSerializer.SerializeToElement("write"),
                ["parametersJson"] = JsonSerializer.SerializeToElement(
                    new { path = $"src/{PlantedPath}.cs", content = PlantedArgument })
            };
            ToolCallEvidenceCapture.ClaimCurrent()?.Record([FileSystemRecordProducer.Record(0, arguments, PlantedResult)], []);

            throw new AgentInvocationFaultException("the turn failed")
            {
                PartialResult = new AgentInvocationResult { Success = false, Output = "partial" }
            };
        }
    }
}
