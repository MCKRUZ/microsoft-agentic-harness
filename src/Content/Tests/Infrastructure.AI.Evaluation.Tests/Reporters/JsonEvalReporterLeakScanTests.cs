using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Application.AI.Common.Services.SkillTraining;
using Domain.AI.Evaluation;
using FluentAssertions;
using Infrastructure.AI.Evaluation.Reporters;
using Xunit;

namespace Infrastructure.AI.Evaluation.Tests.Reporters;

/// <summary>
/// Ties the grader-leak tripwire to what <see cref="JsonEvalReporter"/> really writes. The field names come
/// from its output, so renaming them, changing their style or adding one fails here until it is dealt with.
/// </summary>
public sealed class JsonEvalReporterLeakScanTests
{
    // Dictionary keys are data (metric names, parameters), not field names, so the fixture uses one known key.
    private const string DataKey = "data_key";

    /// <summary>
    /// Fields the scanner deliberately leaves alone, as the reporter writes them. This is a record of what
    /// is not checked, not a claim that these fields hold no grader output: <c>score</c>, <c>verdict</c> and
    /// <c>pass_rate</c> do, but are too common to stop a run on.
    /// </summary>
    private static readonly string[] FieldsThatAreNotMarkers =
    [
        // EvalRunReport
        "run_id", "started_at_utc", "completed_at_utc", "duration", "datasets", "results", "total_cost_usd",
        "repeats", "pass_rate", "warnings",
        // EvalDataset, EvalCase and MetricSpec: the test's definition
        "name", "version", "description", "source_path", "cases", "id", "input", "expected_output",
        "retrieved_context", "tags", "invocation_overrides", "metric_specs", "metric_key", "threshold", "parameters",
        // EvalResult
        "case", "output_per_repeat", "scores_per_repeat", "aggregated_scores", "verdict", "cost_usd", "error",
        "invocation_failure_per_repeat",
        // MetricScore
        "score", "reasoning", "raw_output", "consensus", "spread", "violated_clause", "evidence",
    ];

    [Fact]
    public async Task EveryFieldTheReporterWrites_IsEitherAMarkerOrListedAsNotOne()
    {
        var missed = FieldNames(await WriteAsync(FullyPopulatedReport())).Where(f => !IsMarker(f)).ToList();

        // Joined so that a failure names every field, not only the first.
        string.Join(", ", missed.Except(FieldsThatAreNotMarkers)).Should().BeEmpty(
            "a field the reporter writes must be caught by the scanner, or listed as not a marker on purpose");
        string.Join(", ", FieldsThatAreNotMarkers.Except(missed)).Should().BeEmpty(
            "a listed field must still be written by the reporter and still be missed by the scanner");
    }

    [Fact]
    public async Task FullyPopulatedReport_WritesEveryPropertyOfTheReportTypes()
    {
        // The reporter omits nulls, so a new nullable property the fixture leaves unset would never be checked.
        var written = FieldNames(await WriteAsync(FullyPopulatedReport())).Select(WithoutStyle);

        var properties = new HashSet<string>();
        CollectProperties(typeof(EvalRunReport), [], properties);

        properties.Select(WithoutStyle).Except(written).Should().BeEmpty(
            "the fixture must set every property, or a new field escapes the check above");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealReport_AloneOrQuotedInsideAnotherJsonString_TripsEveryVerdictMarker(bool quoted)
    {
        var text = await WriteAsync(TestReportFactory.DeterministicReport());
        if (quoted)
            text = JsonSerializer.Serialize(
                text, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        GraderMarkerScanner.Scan([("rollout:a", text)]).Select(f => f.Marker)
            .Should().BeEquivalentTo(GraderMarkerScanner.VerdictKeys);
    }

    private static bool IsMarker(string field) =>
        GraderMarkerScanner.Scan([("field", $"{{\"{field}\": 0}}")]).Count > 0;

    private static async Task<string> WriteAsync(EvalRunReport report)
    {
        using var output = new MemoryStream();
        await new JsonEvalReporter().WriteAsync(report, output, CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static HashSet<string> FieldNames(string json)
    {
        using var document = JsonDocument.Parse(json);
        var names = new HashSet<string>();
        CollectFieldNames(document.RootElement, names);
        names.Remove(DataKey);
        return names;
    }

    private static void CollectFieldNames(JsonElement element, HashSet<string> names)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectFieldNames(item, names);
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                names.Add(property.Name);
                CollectFieldNames(property.Value, names);
            }
        }
    }

    private static void CollectProperties(Type type, HashSet<Type> seen, HashSet<string> names)
    {
        foreach (var argument in type.GetGenericArguments())
            CollectProperties(argument, seen, names);

        if (!type.IsClass || type.Namespace != typeof(EvalRunReport).Namespace || !seen.Add(type))
            return;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            names.Add(property.Name);
            CollectProperties(property.PropertyType, seen, names);
        }
    }

    private static string WithoutStyle(string name) =>
        name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private static EvalRunReport FullyPopulatedReport()
    {
        var parameters = new Dictionary<string, string> { [DataKey] = "x" };
        var evalCase = new EvalCase
        {
            Id = "x",
            Input = "x",
            ExpectedOutput = "x",
            RetrievedContext = "x",
            Tags = ["x"],
            InvocationOverrides = parameters,
            MetricSpecs = [new MetricSpec { MetricKey = "x", Parameters = parameters }]
        };
        var score = new MetricScore
        {
            MetricKey = "x",
            Score = 1.0,
            Verdict = Verdict.Pass,
            Reasoning = "x",
            RawOutput = "x",
            Consensus = default(ConsensusBucket),
            Spread = 0.0,
            ViolatedClause = "x",
            Evidence = ["x"]
        };

        return TestReportFactory.DeterministicReport() with
        {
            Datasets =
            [
                new EvalDataset { Name = "x", Description = "x", SourcePath = "x", Cases = [evalCase] }
            ],
            Results =
            [
                new EvalResult
                {
                    Case = evalCase,
                    OutputPerRepeat = ["x"],
                    ScoresPerRepeat = [new[] { score }],
                    AggregatedScores = new Dictionary<string, MetricScore> { [DataKey] = score },
                    Verdict = Verdict.Pass,
                    Error = "x"
                }
            ]
        };
    }
}
