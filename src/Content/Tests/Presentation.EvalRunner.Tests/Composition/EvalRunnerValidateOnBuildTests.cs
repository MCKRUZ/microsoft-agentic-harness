using System.Text.Json;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Domain.AI.Evaluation;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Presentation.EvalRunner.Tests.Composition;

/// <summary>
/// Guards the EvalRunner host's composition for audit item H2. The EvalRunner is the one host
/// that opts into the evaluation framework, so it exercises two things the shared-root sweep
/// test cannot: the eval-specific service graph under <c>ValidateOnBuild</c>, and the
/// last-registration-wins override that must replace the composition root's fail-fast
/// <c>NotConfiguredEvalRunner</c> default with the real
/// <see cref="Infrastructure.AI.Evaluation.Runners.EvalRunner"/>.
/// </summary>
public sealed class EvalRunnerValidateOnBuildTests
{
    [Fact]
    public void EvalRunnerComposition_BuildsWithValidateOnBuild()
    {
        var services = EvalRunnerTestComposition.BuildServices();

        var exception = Record.Exception(() =>
        {
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true,
            });
        });

        exception.Should().BeNull();
    }

    [Fact]
    public void EvalRunnerComposition_ResolvesRealEvalRunner_NotTheNotConfiguredDefault()
    {
        var services = EvalRunnerTestComposition.BuildServices();

        // No validation flags needed here — this asserts resolution only; the sibling
        // BuildsWithValidateOnBuild test pins the validation policy for this same graph.
        using var provider = services.BuildServiceProvider();

        // The composition root registers NotConfiguredEvalRunner so every host can construct
        // RunEvalSuiteCommandHandler; AddEvaluationDependencies (called after) must win here.
        provider.GetRequiredService<IEvalRunner>()
            .Should().BeOfType<Infrastructure.AI.Evaluation.Runners.EvalRunner>();
    }

    [Fact]
    public async Task EvalRunnerComposition_GroundedAnswer_FindsHowTheFileToolResolvesPaths()
    {
        // The metric takes the last registered file service. If this host's graph ended with one that cannot say which
        // base folder it uses, every grounded_answer case would warn as misconfigured.
        using var provider = EvalRunnerTestComposition.BuildServices().BuildServiceProvider();
        var metric = provider.GetServices<IEvalMetric>().OfType<IToolEvidenceMetric>().Single(m => m.Key == "grounded_answer");

        var score = await metric.ScoreAsync(
            new EvalCase { Id = "c", Input = "in", ExpectedOutput = "417", MetricSpecs = [] },
            new AgentInvocationResult { Success = true, Output = "ANSWER: 417" },
            evidence: null,
            new MetricSpec
            {
                MetricKey = "grounded_answer",
                Parameters = new Dictionary<string, string> { ["allowed_root"] = Path.GetTempPath(), ["expected_source"] = "a.cs" }
            },
            CancellationToken.None);

        JsonDocument.Parse(score.Reasoning!).RootElement.TryGetProperty("error", out _).Should().BeFalse(score.Reasoning);
    }
}
