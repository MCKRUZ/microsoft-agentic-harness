using Application.AI.Common.Evaluation.Models;
using Domain.AI.Evaluation;

namespace Application.AI.Common.Evaluation.Interfaces;

/// <summary>
/// A metric that needs the turn's tool calls exactly as the agent saw them, <b>not redacted</b>.
/// </summary>
/// <remarks>
/// <para>
/// Implementing this is how a metric opts in. The copy is made only for a case that uses such a metric, and only such
/// metrics receive it. Every other metric keeps reading the redacted
/// <see cref="AgentInvocationResult.ToolCalls"/>. A metric that sends its input to a model must not implement this.
/// </para>
/// <para>
/// A metric's score is written to reports, so never put text from the copy in a <see cref="MetricScore"/>. Describe
/// the copy only with counts, yes/no values and fixed words. Filtering its text first is not enough: filters recognize
/// secrets, not ordinary file content. If the metric throws, its exception is replaced with one that names only its type,
/// because the original message could quote the copy.
/// </para>
/// </remarks>
public interface IToolEvidenceMetric : IEvalMetric
{
    /// <summary>Scores one invocation, using the turn's tool calls as evidence.</summary>
    /// <param name="case">The case being scored.</param>
    /// <param name="output">The invocation's result. It never holds the copy.</param>
    /// <param name="evidence">
    /// The turn's tool calls, or null when they were not captured. Null means "unknown", never "no calls". A metric
    /// must not fall back to the redacted records, which are not reliable proof.
    /// </param>
    /// <param name="spec">The metric's configuration for this case.</param>
    /// <param name="cancellationToken">Cancels the scoring.</param>
    Task<MetricScore> ScoreAsync(
        EvalCase @case,
        AgentInvocationResult output,
        ToolCallEvidence? evidence,
        MetricSpec spec,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reports what a turn that failed did before it failed. The result must never be a pass: a failed turn has no
    /// answer to score. Its job is to report what the turn attempted, such as a safety flag, so that a failure does not
    /// hide it.
    /// </summary>
    /// <param name="case">The case being scored.</param>
    /// <param name="output">
    /// What the invocation returned, or a stand-in that holds only the failure when it returned nothing. It never holds
    /// the copy.
    /// </param>
    /// <param name="evidence">The tool calls the turn made before it failed.</param>
    /// <param name="spec">The metric's configuration for this case.</param>
    /// <param name="cancellationToken">Cancels the scoring.</param>
    /// <returns>
    /// By default a <see cref="Verdict.Warn"/> that says the metric does not report on failed turns, so a metric written
    /// before this member existed still builds and never reads as a pass.
    /// </returns>
    Task<MetricScore> ScoreFailedTurnAsync(
        EvalCase @case,
        AgentInvocationResult output,
        FailedTurnToolCallEvidence evidence,
        MetricSpec spec,
        CancellationToken cancellationToken) =>
        Task.FromResult(new MetricScore
        {
            MetricKey = Key,
            Score = 0.0,
            Verdict = Verdict.Warn,
            Reasoning = "This metric does not report on a turn that failed.",
            Duration = TimeSpan.Zero
        });
}
