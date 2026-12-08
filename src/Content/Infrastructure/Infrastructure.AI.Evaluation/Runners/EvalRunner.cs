using System.Diagnostics;
using System.Runtime.CompilerServices;
using Application.AI.Common.Evaluation;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Exceptions;
using Domain.AI.Evaluation;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Evaluation.Runners;

/// <summary>
/// The default <see cref="IEvalRunner"/> implementation. Runs sequentially when
/// <see cref="EvalRunOptions.Parallelism"/> is 1; otherwise bounds concurrency
/// with a <see cref="SemaphoreSlim"/>.
/// </summary>
/// <remarks>
/// <para>
/// Per case the runner repeats invocation <see cref="EvalRunOptions.Repeats"/> times
/// (one or more) and aggregates per-metric scores via median to smooth out
/// non-deterministic LLM-judge noise. The case's overall verdict is the worst
/// per-metric aggregated verdict (Fail &gt; Warn &gt; Pass).
/// </para>
/// <para>
/// Exceptions thrown by the invoker are captured per-case as
/// <see cref="EvalResult.Error"/> and counted toward <see cref="EvalRunReport.ErroredCount"/>;
/// they do not abort the run. That includes the
/// <see cref="Application.AI.Common.Exceptions.AgentInvocationFaultException"/> an invoker throws for a turn the
/// harness could not run, so such a case reports its reason instead of scoring as an empty wrong answer (#1070).
/// A returned result with <see cref="AgentInvocationResult.Success"/> false (a refusal) is still scored, and its
/// <see cref="AgentInvocationResult.Error"/> is kept in <see cref="EvalResult.InvocationFailurePerRepeat"/> so every
/// report can say why it failed.
/// </para>
/// </remarks>
public sealed class EvalRunner : IEvalRunner
{
    // A failed invocation that gave no reason still needs one in the report, or it reads as a silent wrong answer.
    private const string NoFailureReason = "The invocation reported failure without a reason.";

    /// <summary>
    /// The event every warning found before the first case runs is logged with: an override key the invoker does not
    /// recognize, or what <see cref="IAgentInvoker.CheckBeforeRun"/> reports, such as an agent the host does not have.
    /// </summary>
    /// <remarks>
    /// These warnings are also in <see cref="EvalRunReport.Warnings"/>, but a report is written only once every case
    /// has run. A host that wants them at the start of a long run picks this event out of the runner's other warnings,
    /// which mostly repeat a failure already logged as an error (#1071).
    /// </remarks>
    public static readonly EventId PreRunWarningEvent = new(1071, "EvalPreRunWarning");

    private readonly IAgentInvoker _invoker;
    private readonly IReadOnlyDictionary<string, IEvalMetric> _metricsByKey;
    private readonly ILogger<EvalRunner> _logger;

    /// <summary>Initializes the runner.</summary>
    public EvalRunner(
        IAgentInvoker invoker,
        IEnumerable<IEvalMetric> metrics,
        ILogger<EvalRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);

        _invoker = invoker;
        _logger = logger;
        _metricsByKey = metrics.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<EvalRunReport> RunAsync(
        IReadOnlyList<EvalDataset> datasets,
        EvalRunOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasets);
        ArgumentNullException.ThrowIfNull(options);

        var runId = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();

        var allCases = datasets
            .SelectMany(ds => ds.Cases.Select(c => (Dataset: ds, Case: c)))
            .Where(pair => MatchesTagFilter(pair.Case, options.TagFilter))
            .ToList();

        var warnings = ValidateRecognizedKeys(allCases.Select(pair => pair.Case));
        foreach (var warning in _invoker.CheckBeforeRun([.. allCases.Select(pair => pair.Case)], options.InvocationOverrides))
        {
            warnings.Add(warning);
            _logger.LogWarning(PreRunWarningEvent, "{Warning}", warning);
        }

        _logger.LogInformation(
            "Eval run {RunId} starting — {DatasetCount} dataset(s), {CaseCount} case(s) after filter, repeats={Repeats}, parallelism={Parallelism}",
            runId, datasets.Count, allCases.Count, options.Repeats, options.Parallelism);

        var results = options.Parallelism <= 1
            ? await RunSequentialAsync(allCases, options, cancellationToken)
            : await RunParallelAsync(allCases, options, cancellationToken);

        sw.Stop();
        var passed = results.Count(r => r.Verdict == Verdict.Pass);
        var failed = results.Count(r => r.Verdict == Verdict.Fail);
        var warned = results.Count(r => r.Verdict == Verdict.Warn);
        var errored = results.Count(r => r.Error is not null);
        var totalCost = results.Sum(r => r.CostUsd);
        var scoredCount = passed + failed + warned;
        var failRate = scoredCount == 0 ? 0.0 : (double)failed / scoredCount;
        var overallVerdict = errored > 0 || failRate > options.FailRateThreshold
            ? Verdict.Fail
            : warned > 0 ? Verdict.Warn : Verdict.Pass;

        _logger.LogInformation(
            "Eval run {RunId} complete — {Passed} passed, {Failed} failed, {Warned} warned, {Errored} errored, cost ${Cost:F4}, verdict {Verdict}",
            runId, passed, failed, warned, errored, totalCost, overallVerdict);

        return new EvalRunReport
        {
            RunId = runId,
            StartedAtUtc = startedAt,
            CompletedAtUtc = startedAt + sw.Elapsed,
            Duration = sw.Elapsed,
            Datasets = datasets,
            Results = results,
            PassedCount = passed,
            FailedCount = failed,
            WarnedCount = warned,
            ErroredCount = errored,
            TotalCostUsd = totalCost,
            Repeats = options.Repeats,
            OverallVerdict = overallVerdict,
            Warnings = warnings
        };
    }

    /// <summary>
    /// Compares every case's declared <see cref="MetricSpec.Parameters"/> and
    /// <see cref="EvalCase.InvocationOverrides"/> keys against the resolved metric's/invoker's own
    /// declared <see cref="IEvalMetric.RecognizedParameterKeys"/>/<see cref="IAgentInvoker.RecognizedOverrideKeys"/>,
    /// surfacing anything unrecognized as a report-level warning.
    /// </summary>
    /// <remarks>
    /// <para>
    /// #437: <c>MetricSpecParameterKeyValidationTests</c> (#423) runs this same comparison at build
    /// time, but only against the repo's own checked-in <c>eval-datasets/**</c> corpus — a template
    /// consumer's own dataset, loaded and run through <see cref="RunAsync"/> at runtime, got none of
    /// that protection. This closes the gap for every dataset a real run actually processes, not just
    /// the ones checked into this repo. Deliberately fail-soft, matching
    /// <see cref="IEvalMetric.RecognizedParameterKeys"/>'s own documented contract: a typo'd key still
    /// scores (falling back to whatever default the accessor picks), it just no longer does so
    /// silently.
    /// </para>
    /// <para>
    /// Deliberately does NOT validate <see cref="EvalRunOptions.InvocationOverrides"/> (run-level
    /// overrides) — correctness-review finding on this PR: <c>RecognizedOverrideKeys</c> describes
    /// what an invoker/probe reads from a CASE's overrides, not what actually gets merged from
    /// run-level ones. Only <c>HarnessAgentInvoker.Resolve</c> merges run-level under case-level (its
    /// own 4 keys); <c>RouterEvalInvoker</c>'s <c>target</c> resolution and every probe's tuning-key
    /// read look at <c>EvalCase.InvocationOverrides</c> only. Validating run-level overrides against
    /// the full <c>RecognizedOverrideKeys</c> union would have reported a run-level <c>target</c> or
    /// probe key as "recognized" while it was actually silently inert — a false negative, worse than
    /// not checking at all for exactly the class of bug this validation exists to catch.
    /// </para>
    /// </remarks>
    private List<string> ValidateRecognizedKeys(IEnumerable<EvalCase> cases)
    {
        var warnings = new List<string>();
        var invokerName = _invoker.GetType().Name;

        foreach (var @case in cases)
        {
            AddUnrecognizedKeyWarning(
                warnings,
                @case.InvocationOverrides.Keys,
                _invoker.RecognizedOverrideKeysFor(@case),
                $"Case '{@case.Id}': invocation override",
                invokerName);

            foreach (var spec in @case.MetricSpecs)
            {
                if (!_metricsByKey.TryGetValue(spec.MetricKey, out var metric))
                    continue; // Reported separately when the case is actually scored.

                AddUnrecognizedKeyWarning(
                    warnings,
                    spec.Parameters.Keys,
                    metric.RecognizedParameterKeys,
                    $"Case '{@case.Id}', metric '{spec.MetricKey}': parameter",
                    spec.MetricKey);
            }
        }

        return warnings;
    }

    /// <summary>
    /// Shared by every <see cref="ValidateRecognizedKeys"/> comparison: if any of
    /// <paramref name="declaredKeys"/> is absent from <paramref name="recognizedKeys"/>, adds a
    /// warning naming the unrecognized key(s) to <paramref name="warnings"/> and the log.
    /// </summary>
    /// <param name="subject">The already-formatted lead-in, e.g. <c>"Case 'c1': invocation override"</c>.</param>
    /// <param name="owner">The name of the thing that declares <paramref name="recognizedKeys"/> (an invoker type name or a metric key), reported so the warning is actionable.</param>
    /// <remarks>
    /// Builds no string at all when nothing is unrecognized — the common case for a clean dataset —
    /// and never round-trips through <see cref="string.Format(string, object?, object?)"/> on a
    /// caller-supplied template: <paramref name="subject"/> already carries interpolated,
    /// YAML-author-supplied text (a case ID, a metric key) that could itself contain <c>{</c>/<c>}</c>,
    /// which a <c>string.Format</c> template built from it would throw on (found by /simplify —
    /// independently, by both the efficiency and simplification angles) — exactly the kind of crash
    /// this fail-soft validation path must never cause.
    /// </remarks>
    private void AddUnrecognizedKeyWarning(
        List<string> warnings,
        IEnumerable<string> declaredKeys,
        IReadOnlySet<string> recognizedKeys,
        string subject,
        string owner)
    {
        List<string>? unrecognized = null;
        foreach (var key in declaredKeys)
        {
            if (!recognizedKeys.Contains(key))
                (unrecognized ??= []).Add(key);
        }

        if (unrecognized is null)
            return;

        var warning =
            $"{subject} key(s) {string.Join(", ", unrecognized.Select(k => $"'{k}'"))} " +
            $"not recognized by {owner} (recognized: {string.Join(", ", recognizedKeys)}).";
        warnings.Add(warning);
        _logger.LogWarning(PreRunWarningEvent, "{Warning}", warning);
    }

    private async Task<IReadOnlyList<EvalResult>> RunSequentialAsync(
        IReadOnlyList<(EvalDataset Dataset, EvalCase Case)> cases,
        EvalRunOptions options,
        CancellationToken cancellationToken)
    {
        var results = new List<EvalResult>(cases.Count);
        foreach (var (_, @case) in cases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await ScoreCaseAsync(@case, options, cancellationToken));
        }
        return results;
    }

    private async Task<IReadOnlyList<EvalResult>> RunParallelAsync(
        IReadOnlyList<(EvalDataset Dataset, EvalCase Case)> cases,
        EvalRunOptions options,
        CancellationToken cancellationToken)
    {
        using var gate = new SemaphoreSlim(options.Parallelism);
        var tasks = cases.Select(async pair =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                return await ScoreCaseAsync(pair.Case, options, cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        });
        return await Task.WhenAll(tasks);
    }

    private async Task<EvalResult> ScoreCaseAsync(
        EvalCase @case,
        EvalRunOptions options,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var outputs = new List<string>(options.Repeats);
        var scoresPerRepeat = new List<IReadOnlyList<MetricScore>>(options.Repeats);
        var failurePerRepeat = new List<string?>(options.Repeats);
        decimal totalCost = 0m;
        string? caseError = null;
        IReadOnlyList<MetricScore> failedTurnReports = [];

        for (var i = 0; i < options.Repeats; i++)
        {
            AgentInvocationResult invocation;
            ToolCallEvidence? evidence;
            var failedTurn = new StrongBox<FailedTurnToolCallEvidence?>();
            try
            {
                (invocation, evidence) = await ToolEvidenceScoring.InvokeAsync(
                    @case,
                    _metricsByKey,
                    () => _invoker.InvokeAsync(
                        @case,
                        options.InvocationOverrides,
                        options.ForceDeterministic,
                        cancellationToken),
                    failedTurn);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Case {CaseId} repeat {Repeat} failed to invoke harness", @case.Id, i);
                caseError = ex.Message;
                var partial = (ex as AgentInvocationFaultException)?.PartialResult;
                // A turn can spend tokens before it fails; that cost was paid, so it stays in the case and run totals.
                totalCost += partial?.CostUsd ?? 0m;
                failedTurnReports = await ReportFailedTurnAsync(
                    @case, partial ?? new AgentInvocationResult { Success = false, Output = string.Empty, Error = caseError },
                    failedTurn.Value, cancellationToken);
                totalCost += failedTurnReports.Sum(r => r.CostUsd);
                break;
            }

            outputs.Add(invocation.Output);
            failurePerRepeat.Add(invocation.Success ? null : invocation.Error ?? NoFailureReason);
            totalCost += invocation.CostUsd;

            var repeatScores = new List<MetricScore>(@case.MetricSpecs.Count);
            foreach (var spec in @case.MetricSpecs)
            {
                var score = await ScoreOneAsync(@case, spec, invocation, evidence, failedTurn.Value, cancellationToken);
                repeatScores.Add(score);
                totalCost += score.CostUsd;
            }
            scoresPerRepeat.Add(repeatScores);
        }

        sw.Stop();

        if (caseError is not null)
        {
            return new EvalResult
            {
                Case = @case,
                OutputPerRepeat = outputs,
                ScoresPerRepeat = scoresPerRepeat,
                AggregatedScores = new Dictionary<string, MetricScore>(),
                Verdict = Verdict.Fail,
                CostUsd = totalCost,
                Duration = sw.Elapsed,
                Error = caseError,
                InvocationFailurePerRepeat = failurePerRepeat.Any(f => f is not null) ? failurePerRepeat : [],
                FailedTurnReports = failedTurnReports
            };
        }

        var aggregated = AggregateMedianByMetric(@case, scoresPerRepeat);
        var caseVerdict = WorstVerdict(aggregated.Values);

        return new EvalResult
        {
            Case = @case,
            OutputPerRepeat = outputs,
            ScoresPerRepeat = scoresPerRepeat,
            AggregatedScores = aggregated,
            Verdict = caseVerdict,
            CostUsd = totalCost,
            Duration = sw.Elapsed,
            InvocationFailurePerRepeat = failurePerRepeat.Any(f => f is not null) ? failurePerRepeat : []
        };
    }

    // Only the metrics that read tool calls report on a failed turn: there is no answer for the others to score.
    private async Task<IReadOnlyList<MetricScore>> ReportFailedTurnAsync(
        EvalCase @case,
        AgentInvocationResult invocation,
        FailedTurnToolCallEvidence? failedTurn,
        CancellationToken cancellationToken)
    {
        if (failedTurn is null)
            return [];

        var reports = new List<MetricScore>();
        foreach (var spec in @case.MetricSpecs)
        {
            if (_metricsByKey.TryGetValue(spec.MetricKey, out var metric) && metric is IToolEvidenceMetric)
                reports.Add(await ScoreOneAsync(@case, spec, invocation, evidence: null, failedTurn, cancellationToken));
        }

        return reports;
    }

    private async Task<MetricScore> ScoreOneAsync(
        EvalCase @case,
        MetricSpec spec,
        AgentInvocationResult invocation,
        ToolCallEvidence? evidence,
        FailedTurnToolCallEvidence? failedTurn,
        CancellationToken cancellationToken)
    {
        if (!_metricsByKey.TryGetValue(spec.MetricKey, out var metric))
            return Warning(spec, $"No registered metric with key '{spec.MetricKey}'.");

        try
        {
            return failedTurn is null
                ? await ToolEvidenceScoring.ScoreAsync(metric, @case, invocation, evidence, spec, cancellationToken)
                : await ToolEvidenceScoring.ScoreFailedTurnAsync(
                    metric, @case, invocation, failedTurn, spec, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Metric {MetricKey} threw on case {CaseId}", spec.MetricKey, @case.Id);
            return Warning(spec, $"Metric threw: {ex.Message}");
        }
    }

    private static MetricScore Warning(MetricSpec spec, string reasoning) => new()
    {
        MetricKey = spec.MetricKey,
        Score = 0.0,
        Verdict = Verdict.Warn,
        Reasoning = reasoning,
        Duration = TimeSpan.Zero
    };

    private static IReadOnlyDictionary<string, MetricScore> AggregateMedianByMetric(
        EvalCase @case,
        IReadOnlyList<IReadOnlyList<MetricScore>> scoresPerRepeat)
    {
        var byKey = new Dictionary<string, MetricScore>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in @case.MetricSpecs)
        {
            var samples = scoresPerRepeat
                .SelectMany(r => r.Where(s => string.Equals(s.MetricKey, spec.MetricKey, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (samples.Count == 0) continue;

            var medianScore = Median(samples.Select(s => s.Score).ToList());
            var verdict = medianScore >= spec.Threshold ? Verdict.Pass : Verdict.Fail;
            var anyWarn = samples.Any(s => s.Verdict == Verdict.Warn);

            // A single repeat's evidence carried whole (RawOutput/Consensus/Spread/
            // ViolatedClause/Evidence, via `with` so any field MetricScore gains later
            // rides along automatically) rather than synthesized from a mix of repeats —
            // a clause from repeat 1 paired with raw output from repeat 3 would
            // misattribute what a human reviewing a failure is looking at.
            var representative = RepresentativeSelector.PickClosest(samples, s => s.Score, medianScore);

            byKey[spec.MetricKey] = representative with
            {
                MetricKey = spec.MetricKey,
                Score = medianScore,
                Verdict = anyWarn ? Verdict.Warn : verdict,
                Reasoning = samples.Count == 1 ? samples[0].Reasoning : $"Median of {samples.Count} repeats.",
                CostUsd = samples.Sum(s => s.CostUsd),
                Duration = TimeSpan.FromTicks(samples.Sum(s => s.Duration.Ticks))
            };
        }
        return byKey;
    }

    private static Verdict WorstVerdict(IEnumerable<MetricScore> scores)
    {
        var list = scores.ToList();
        if (list.Count == 0) return Verdict.Warn;
        if (list.Any(s => s.Verdict == Verdict.Fail)) return Verdict.Fail;
        if (list.Any(s => s.Verdict == Verdict.Warn)) return Verdict.Warn;
        return Verdict.Pass;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 0
            ? (sorted[mid - 1] + sorted[mid]) / 2.0
            : sorted[mid];
    }

    private static bool MatchesTagFilter(EvalCase @case, IReadOnlyList<string>? filter)
    {
        if (filter is null || filter.Count == 0) return true;
        return @case.Tags.Any(t => filter.Contains(t, StringComparer.OrdinalIgnoreCase));
    }
}
