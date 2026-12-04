using System.Runtime.CompilerServices;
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
    /// <param name="case">The case to run.</param>
    /// <param name="metricsByKey">The registered metrics.</param>
    /// <param name="invoke">Runs the case's turn.</param>
    /// <param name="failedTurn">
    /// Receives the calls of a turn that did not complete, whether <paramref name="invoke"/> returned or threw. Leave it
    /// out to ignore them.
    /// </param>
    /// <returns>
    /// The result, and the calls of a completed turn. An unsuccessful result never comes with them, even when its turn
    /// recorded them: something after the turn failed it, so its calls are a failed turn's.
    /// </returns>
    public static async Task<(AgentInvocationResult Invocation, ToolCallEvidence? Evidence)> InvokeAsync(
        EvalCase @case,
        IReadOnlyDictionary<string, IEvalMetric> metricsByKey,
        Func<Task<AgentInvocationResult>> invoke,
        StrongBox<FailedTurnToolCallEvidence?>? failedTurn = null)
    {
        var needed = @case.MetricSpecs.Any(spec =>
            metricsByKey.TryGetValue(spec.MetricKey, out var metric) && metric is IToolEvidenceMetric);
        if (!needed)
            return (await invoke().ConfigureAwait(false), null);

        var (invocation, evidence) = await ToolCallEvidenceCapture.RunAsync(invoke, failedTurn).ConfigureAwait(false);
        if (invocation.Success || evidence is null)
            return (invocation, evidence);

        failedTurn?.Value = FailedTurnToolCallEvidence.From(evidence);
        return (invocation, null);
    }

    /// <summary>Scores with one metric, giving it the copy only if it opted in.</summary>
    /// <exception cref="InvalidOperationException">
    /// A metric that opted in threw. The original exception is left out, even as the inner exception, because callers
    /// log exceptions and put their messages in reports, and this one could quote the copy.
    /// </exception>
    public static Task<MetricScore> ScoreAsync(
        IEvalMetric metric,
        EvalCase @case,
        AgentInvocationResult invocation,
        ToolCallEvidence? evidence,
        MetricSpec spec,
        CancellationToken cancellationToken) =>
        metric is IToolEvidenceMetric evidenceMetric
            ? WithheldAsync(
                metric,
                () => evidenceMetric.ScoreAsync(@case, invocation, evidence, spec, cancellationToken),
                cancellationToken)
            : metric.ScoreAsync(@case, invocation, spec, cancellationToken);

    /// <summary>
    /// Has one metric report on a turn that failed. A metric that opted in is given the calls the turn made first, and
    /// its report is never a pass, whatever it returns: its score is recorded as 0, and a report that would read as a pass,
    /// by its verdict or because 0 meets the case's threshold, becomes a <see cref="Verdict.Warn"/>. Any other metric
    /// scores the failed result as it always has.
    /// </summary>
    /// <exception cref="InvalidOperationException">As for <see cref="ScoreAsync"/>.</exception>
    public static async Task<MetricScore> ScoreFailedTurnAsync(
        IEvalMetric metric,
        EvalCase @case,
        AgentInvocationResult invocation,
        FailedTurnToolCallEvidence failedTurn,
        MetricSpec spec,
        CancellationToken cancellationToken)
    {
        if (metric is not IToolEvidenceMetric evidenceMetric)
            return await metric.ScoreAsync(@case, invocation, spec, cancellationToken).ConfigureAwait(false);

        var report = await WithheldAsync(
                metric,
                () => evidenceMetric.ScoreFailedTurnAsync(@case, invocation, failedTurn, spec, cancellationToken),
                cancellationToken)
            .ConfigureAwait(false);

        // A metric is a consumer's extension point; the rule that a failed turn never passes is kept here regardless.
        // The score is recorded as 0, and the runner works the verdict out again from that score and the threshold, so
        // a threshold that 0 meets would read as a pass too.
        const double recordedScore = 0.0;
        var readsAsAPass = report.Verdict == Verdict.Pass || recordedScore >= spec.Threshold;
        return report with { Score = recordedScore, Verdict = readsAsAPass ? Verdict.Warn : report.Verdict };
    }

    private static async Task<MetricScore> WithheldAsync(
        IEvalMetric metric, Func<Task<MetricScore>> score, CancellationToken cancellationToken)
    {
        try
        {
            return await score().ConfigureAwait(false);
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
