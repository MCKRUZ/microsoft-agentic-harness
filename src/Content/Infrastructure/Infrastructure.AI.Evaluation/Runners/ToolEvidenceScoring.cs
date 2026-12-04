using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Services;
using Domain.AI.Evaluation;

namespace Infrastructure.AI.Evaluation.Runners;

/// <summary>
/// The only code that asks for a turn's unredacted tool calls and hands them to a metric. Both runners that score
/// metrics use it, so the rules on <see cref="IToolEvidenceMetric"/> are the same for both.
/// </summary>
internal static class ToolEvidenceScoring
{
    /// <summary>
    /// Invokes the agent for a case, keeping a copy of its tool calls only when one of the case's metrics needs it.
    /// </summary>
    public static async Task<(AgentInvocationResult Invocation, ToolCallEvidence? Evidence)> InvokeAsync(
        EvalCase @case,
        IReadOnlyDictionary<string, IEvalMetric> metricsByKey,
        Func<Task<AgentInvocationResult>> invoke)
    {
        var needed = @case.MetricSpecs.Any(spec =>
            metricsByKey.TryGetValue(spec.MetricKey, out var metric) && metric is IToolEvidenceMetric);

        return needed
            ? await ToolCallEvidenceCapture.RunAsync(invoke).ConfigureAwait(false)
            : (await invoke().ConfigureAwait(false), null);
    }

    /// <summary>Scores with one metric, giving it the copy only if it opted in.</summary>
    /// <exception cref="InvalidOperationException">
    /// A metric that opted in threw. The original exception is left out, even as the inner exception, because callers
    /// log exceptions and put their messages in reports, and this one could quote the copy.
    /// </exception>
    public static async Task<MetricScore> ScoreAsync(
        IEvalMetric metric,
        EvalCase @case,
        AgentInvocationResult invocation,
        ToolCallEvidence? evidence,
        MetricSpec spec,
        CancellationToken cancellationToken)
    {
        if (metric is not IToolEvidenceMetric evidenceMetric)
            return await metric.ScoreAsync(@case, invocation, spec, cancellationToken).ConfigureAwait(false);

        try
        {
            return await evidenceMetric.ScoreAsync(@case, invocation, evidence, spec, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A cancellation carries a message as well, so it is raised afresh rather than passed on.
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(
                $"{metric.GetType().Name} failed with {ex.GetType().Name}. Its message is withheld because it could " +
                "quote unredacted tool calls.");
        }
    }
}
