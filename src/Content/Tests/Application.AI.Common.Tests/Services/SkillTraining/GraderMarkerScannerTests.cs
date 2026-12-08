using System.Reflection;
using System.Text.Json;
using Application.AI.Common.Services.SkillTraining;
using Domain.AI.Evaluation;
using Domain.AI.SkillTraining;
using FluentAssertions;

namespace Application.AI.Common.Tests.Services.SkillTraining;

/// <summary>
/// Pins the grader-leak tripwire (#841). The markers are JSON keys of our own result types, so ordinary
/// words and ordinary JSON must not trip it (a refusal on a common string is a lever for tool output to
/// abort training runs); a serialized <c>EvalRunReport</c> or <c>RolloutResult</c> must, including the
/// JSON-escaped and spaced forms a report serialized into a trajectory takes.
/// </summary>
public sealed class GraderMarkerScannerTests
{
    [Theory]
    [InlineData("The hard part was the score calculation; I scored it by hand.")]
    [InlineData("pass rate improved after the retry. Soft failures were ignored.")]
    [InlineData("{\"isSuccess\": true, \"data\": {}}")]
    [InlineData("{\"Hard\": 4}")]
    [InlineData("{\"soft\": \"fork\"}")]
    [InlineData("Report the failed_count and the overall-verdict, then stop.")]
    [InlineData("Set \"failed_count\" to zero before you retry.")]
    [InlineData("overall_verdict: pass")]
    [InlineData("{\"failed count\": 1, \"failed__count\": 1}")]
    [InlineData("{\"failed_counter\": 1, \"total_failed_count\": 1}")]
    [InlineData("{\"passed\": true, \"failed\": 2, \"count\": 3}")]
    [InlineData("{\"verdict\": \"fail\", \"score\": 0.2, \"pass_rate\": 0.5}")]
    [InlineData("Write each quote as \\u0022 and keep the failed_count: 3 line.")]
    [InlineData("The \\u0022failed_count\\u0022 field is optional.")]
    [InlineData("{\\u0022failed\\u0022: 1, \\u0022count\\u0022: 2, \\u0022Hard\\u0022: 4}")]
    [InlineData("{\\u0022verdict\\u0022: \\u0022fail\\u0022, \\u0022total_failed_count\\u0022: 1}")]
    [InlineData("{\\u0027failed_count\\u0027: 1}")]
    [InlineData("{u0022failed_countu0022: 1}")]
    [InlineData("{\\u0022failed_countu0022: 1, u0022passed_count\\u0022: 1}")]
    [InlineData("")]
    public void Scan_OrdinaryTextAndOrdinaryJson_FindsNothing(string text)
    {
        GraderMarkerScanner.Scan([("rollout:a", text)]).Should().BeEmpty();
    }

    /// <summary>Every marker in every name style .NET can write, so a style added later is covered too.</summary>
    public static TheoryData<string, string, string> MarkersInEveryNameStyle()
    {
        var styles = typeof(JsonNamingPolicy)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(JsonNamingPolicy))
            .Select(p => (p.Name, Convert: (Func<string, string>)((JsonNamingPolicy)p.GetValue(null)!).ConvertName))
            .Append(("AsWritten", name => name));

        var data = new TheoryData<string, string, string>();
        foreach (var (style, convert) in styles)
        {
            foreach (var key in GraderMarkerScanner.VerdictKeys)
                data.Add(style, $"{{\"{convert(key)}\": 1}}", key);

            var scores = GraderMarkerScanner.ScoreKeys.Select(key => $"\"{convert(key)}\": 0.2");
            data.Add(style, $"{{{string.Join(", ", scores)}}}", string.Join("+", GraderMarkerScanner.ScoreKeys));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MarkersInEveryNameStyle))]
    public void Scan_MarkerInAnyNameStyle_IsFoundUnderItsPropertyName(string style, string text, string expectedMarker)
    {
        GraderMarkerScanner.Scan([("rollout:a", text)]).Select(f => f.Marker)
            .Should().Equal([expectedMarker], $"the {style} name style must not hide a marker");
    }

    [Theory]
    [InlineData("{\"OverallVerdict\":\"Pass\"}", "OverallVerdict")]
    [InlineData("{\"PassedCount\": 3}", "PassedCount")]
    [InlineData("{\"FailedCount\" : 3}", "FailedCount")]
    [InlineData("{\\\"WarnedCount\\\":1}", "WarnedCount")]
    [InlineData("{\"overallverdict\":\"Fail\"}", "OverallVerdict")]
    [InlineData("{\"Hard\": 0.0, \"Soft\": 0.2}", "Hard+Soft")]
    [InlineData("{\\\"Soft\\\":0.2,\\\"Hard\\\":0.0}", "Hard+Soft")]
    public void Scan_SerializedVerdictShapes_AreFound(string text, string expectedMarker)
    {
        var findings = GraderMarkerScanner.Scan([("rollout:a", text)]);

        findings.Should().Contain(f => f.Marker == expectedMarker && f.Source == "rollout:a");
    }

    [Fact]
    public void Markers_NameRealProperties_SoARenameFailsHereAndNotSilently()
    {
        foreach (var key in GraderMarkerScanner.VerdictKeys)
            typeof(EvalRunReport).GetProperty(key).Should().NotBeNull($"'{key}' must be a property of EvalRunReport");

        foreach (var key in GraderMarkerScanner.ScoreKeys)
            typeof(RolloutResult).GetProperty(key).Should().NotBeNull($"'{key}' must be a property of RolloutResult");
    }

    [Fact]
    public void Screen_LeavesOutOnlyTheLeakingRollouts()
    {
        var rollouts = new[]
        {
            new ProposerRolloutView("clean-1", true, "all good", string.Empty),
            new ProposerRolloutView("leaky", false, "{\"OverallVerdict\":\"Fail\"}", string.Empty),
            new ProposerRolloutView("clean-2", false, "tool timed out", string.Empty),
        };

        var screened = GraderMarkerScanner.Screen(rollouts);

        screened.Clean.Select(r => r.ItemId).Should().Equal("clean-1", "clean-2");
        screened.Findings.Should().ContainSingle(f => f.Source == "rollout:leaky");
        screened.AnyExcluded.Should().BeTrue();
    }

    [Fact]
    public void Describe_NamesTheSourceAndMarkerButNeverTheScannedText()
    {
        const string secret = "sk-this-must-not-reach-a-log";
        var findings = GraderMarkerScanner.Scan([("rollout:a", $"{secret} {{\"OverallVerdict\":\"Fail\"}}")]);

        var described = GraderMarkerScanner.Describe(findings);

        described.Should().Contain("rollout:a").And.Contain("OverallVerdict");
        described.Should().NotContain(secret);
    }
}
