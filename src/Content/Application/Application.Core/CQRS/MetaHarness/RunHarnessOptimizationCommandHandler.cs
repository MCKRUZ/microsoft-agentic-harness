using System.Text.Json;
using System.Text.Json.Serialization;
using Application.AI.Common.Exceptions;
using Application.AI.Common.Interfaces.MetaHarness;
using Application.Common.Interfaces.Common;
using Domain.Common.Config.MetaHarness;
using Domain.Common.MetaHarness;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Application.Core.CQRS.MetaHarness;

/// <summary>
/// MediatR handler for <see cref="RunHarnessOptimizationCommand"/>.
/// </summary>
/// <remarks>
/// <para>
/// Orchestrates the full propose-evaluate iteration cycle:
/// <list type="number">
///   <item>Load eval tasks from <see cref="MetaHarnessConfig.EvalTasksPath"/>.</item>
///   <item>Resolve or build the seed candidate. A resumed run reuses the seed its <c>run_manifest.json</c> recorded.</item>
///   <item>Establish the baseline: restore the best a resumed run already accepted, reuse a resumed run's measured
///   seed, or evaluate the seed and seed the regression suite from it. A seed that cannot be evaluated fails the run
///   with <see cref="InvalidOperationException"/>, because no proposal can be judged without a baseline.</item>
///   <item>On resume, restore the loop state an uninterrupted run would have had: the candidate the next proposal is
///   built from, the iterations since the last improvement, and the ids of the earlier candidates.</item>
///   <item>For each iteration: propose → build snapshot → evaluate → score against the baseline or the best so far →
///   track best.</item>
///   <item>Write final <c>_proposed/</c> snapshot and <c>summary.md</c>.</item>
/// </list>
/// </para>
/// <para>
/// Recoverable failures (proposer parse errors, a screening refusal of the proposer's task, evaluation
/// exceptions) are caught per-iteration, recorded as <see cref="HarnessCandidateStatus.Failed"/> candidates, and do not abort the run.
/// <see cref="OperationCanceledException"/> always propagates to the caller.
/// </para>
/// </remarks>
public sealed partial class RunHarnessOptimizationCommandHandler
    : IRequestHandler<RunHarnessOptimizationCommand, OptimizationResult>
{
    private readonly IHarnessProposer _proposer;
    private readonly IEvaluationService _evaluationService;
    private readonly IHarnessCandidateRepository _candidateRepository;
    private readonly ISnapshotBuilder _snapshotBuilder;
    private readonly IRegressionSuiteService _regressionService;
    private readonly IOptionsMonitor<MetaHarnessConfig> _config;
    private readonly ILogger<RunHarnessOptimizationCommandHandler> _logger;
    private readonly IOwnerOnlyDirectoryCreator _directoryCreator;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Initializes a new instance of <see cref="RunHarnessOptimizationCommandHandler"/>.</summary>
    public RunHarnessOptimizationCommandHandler(
        IHarnessProposer proposer,
        IEvaluationService evaluationService,
        IHarnessCandidateRepository candidateRepository,
        ISnapshotBuilder snapshotBuilder,
        IRegressionSuiteService regressionService,
        IOptionsMonitor<MetaHarnessConfig> config,
        ILogger<RunHarnessOptimizationCommandHandler> logger,
        IOwnerOnlyDirectoryCreator directoryCreator)
    {
        ArgumentNullException.ThrowIfNull(proposer);
        ArgumentNullException.ThrowIfNull(evaluationService);
        ArgumentNullException.ThrowIfNull(candidateRepository);
        ArgumentNullException.ThrowIfNull(snapshotBuilder);
        ArgumentNullException.ThrowIfNull(regressionService);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(directoryCreator);
        _proposer = proposer;
        _evaluationService = evaluationService;
        _candidateRepository = candidateRepository;
        _snapshotBuilder = snapshotBuilder;
        _regressionService = regressionService;
        _config = config;
        _logger = logger;
        _directoryCreator = directoryCreator;
    }

    /// <inheritdoc />
    public async Task<OptimizationResult> Handle(
        RunHarnessOptimizationCommand command,
        CancellationToken cancellationToken)
    {
        var cfg = _config.CurrentValue;
        var maxIterations = command.MaxIterations ?? cfg.MaxIterations;
        var runDir = Path.Combine(
            cfg.TraceDirectoryRoot, "optimizations", command.OptimizationRunId.ToString());
        _directoryCreator.Create(runDir, _logger);

        // Abort early if no eval tasks — not a crash, just a no-op with a warning
        var evalTasks = await LoadEvalTasksAsync(cfg.EvalTasksPath, cancellationToken);
        if (evalTasks.Count == 0)
        {
            _logger.LogWarning(
                "No eval tasks found at '{Path}'. Optimization run {RunId} completed with 0 iterations.",
                cfg.EvalTasksPath, command.OptimizationRunId);
            return new OptimizationResult
            {
                OptimizationRunId = command.OptimizationRunId,
                BestCandidateId = null,
                BestScore = 0.0,
                IterationCount = 0,
                ProposedChangesPath = string.Empty,
            };
        }

        EnforceRetentionPolicy(cfg.MaxRunsToKeep, cfg.TraceDirectoryRoot, command.OptimizationRunId);

        var manifest = await LoadOrCreateRunManifest(runDir, command.OptimizationRunId);
        var startIteration = manifest.LastCompletedIteration + 1;

        var recordedBest = await RestoreRecordedBestAsync(
            manifest.BestCandidateId, command.OptimizationRunId, cancellationToken);
        var noImprovementLimit = cfg.ConsecutiveNoImprovementLimit;
        var consecutiveNoImprovement = NoImprovementCountSoFar(
            manifest.LastCompletedIteration, manifest.BestCandidateId, recordedBest);

        // A resumed run with no iterations left, or one that had already stopped for lack of improvement, has no
        // proposal to judge. It reports the best it already accepted without measuring the seed or seeding the
        // regression suite, exactly where the uninterrupted run would have stopped (#1077).
        var alreadyStoppedEarly = noImprovementLimit > 0 && consecutiveNoImprovement >= noImprovementLimit;
        if (startIteration > maxIterations || alreadyStoppedEarly)
        {
            return await CompleteRunAsync(
                command.OptimizationRunId, runDir, recordedBest, seedScore: null, iterationCount: 0,
                earlyStopReason: startIteration > maxIterations ? null : "no_improvement", cancellationToken);
        }

        var (seed, seedRestored) = await ResolveRunSeedAsync(
            command, cfg, manifest.SeedCandidateId, cancellationToken);

        // Record the seed before it is measured, so a run interrupted before its first iteration completes still
        // resumes with this seed instead of building a second one.
        UpdateRunManifest(runDir, manifest, manifest.LastCompletedIteration, manifest.BestCandidateId,
            seed.CandidateId, workingCandidateId: manifest.WorkingCandidateId ?? seed.CandidateId);

        // Pre-loop: every comparison needs a measured side, so the run restores the best it already accepted or
        // scores the seed before the first proposal (issue #1075).
        var baseline = await EstablishBaselineAsync(
            command, recordedBest, seed, seedRestored, evalTasks,
            await _regressionService.LoadAsync(runDir, cancellationToken), runDir, cancellationToken);

        // A resumed run carries on from the state the uninterrupted run would have had (#1077).
        // A working candidate that is the seed itself is already in hand, freshly scored when it came from another run.
        var resuming = startIteration > 1;
        var workingIsTheSeed = manifest.WorkingCandidateId is null || manifest.WorkingCandidateId == seed.CandidateId;
        var currentCandidate = (workingIsTheSeed
                ? null
                : await RestoreWorkingCandidateAsync(manifest.WorkingCandidateId, command.OptimizationRunId, cancellationToken))
            ?? baseline.EvaluatedSeed ?? seed;
        var toBeat = baseline.ToBeat;
        var currentBestCandidate = baseline.RestoredBest;
        var regressionSuite = baseline.RegressionSuite;
        var previousBestEvalResult = baseline.ToBeatEvaluation;
        var priorCandidateIds = resuming
            ? await ListPriorCandidateIdsAsync(command.OptimizationRunId, manifest.LastCompletedIteration, cancellationToken)
            : [];
        var executedIterations = 0;

        var priorLearnings = await ReadLearningsFileAsync(runDir);
        string? earlyStopReason = null;

        for (var i = startIteration; i <= maxIterations; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            executedIterations++;

            // Step 1: Propose
            HarnessProposal proposal;
            try
            {
                var proposerCtx = new HarnessProposerContext
                {
                    CurrentCandidate = currentCandidate,
                    OptimizationRunDirectoryPath = runDir,
                    PriorCandidateIds = priorCandidateIds.AsReadOnly(),
                    Iteration = i,
                    PriorLearnings = priorLearnings,
                };
                proposal = await _proposer.ProposeAsync(proposerCtx, cancellationToken);
            }
            // A failed run, unreadable output and a screening refusal (blocked, injection, screener down) are all
            // proposer failures: the iteration is recorded as a failed candidate and the run goes on.
            catch (Exception ex) when (ex is HarnessProposalParsingException or HarnessProposerRunFailedException or IScreeningRefusal)
            {
                // The reason reaches the learnings file and so the next proposer prompt: a refusal
                // records the fixed client message, never the screener's own detail.
                var reason = ex is IScreeningRefusal refusal ? refusal.ClientMessage : ex.Message;
                var failed = new HarnessCandidate
                {
                    CandidateId = Guid.NewGuid(),
                    OptimizationRunId = command.OptimizationRunId,
                    ParentCandidateId = currentCandidate.CandidateId,
                    Iteration = i,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Snapshot = currentCandidate.Snapshot,
                    Status = HarnessCandidateStatus.Failed,
                    FailureReason = reason,
                };
                await _candidateRepository.SaveAsync(failed, cancellationToken);
                priorCandidateIds.Add(failed.CandidateId);
                _logger.LogWarning(
                    "Iteration {Iteration}: proposer failure — {Message}", i, reason);
                UpdateRunManifest(runDir, manifest, i, currentBestCandidate?.CandidateId,
                    seed.CandidateId, workingCandidateId: currentCandidate.CandidateId);
                await AppendLearningsAsync(runDir, BuildFailedLearningsEntry(i, reason));
                priorLearnings = await ReadLearningsFileAsync(runDir);
                consecutiveNoImprovement++;
                if (noImprovementLimit > 0 && consecutiveNoImprovement >= noImprovementLimit)
                {
                    earlyStopReason = "no_improvement";
                    _logger.LogInformation(
                        "Stopping early at iteration {Iteration}: {Count} consecutive with no improvement",
                        i, consecutiveNoImprovement);
                    break;
                }
                continue;
            }

            // Step 2: Create candidate from proposal
            var newSnapshot = BuildSnapshotFromProposal(currentCandidate.Snapshot, proposal);
            var candidate = new HarnessCandidate
            {
                CandidateId = Guid.NewGuid(),
                OptimizationRunId = command.OptimizationRunId,
                ParentCandidateId = currentCandidate.CandidateId,
                Iteration = i,
                CreatedAt = DateTimeOffset.UtcNow,
                Snapshot = newSnapshot,
                Status = HarnessCandidateStatus.Proposed,
            };
            await _candidateRepository.SaveAsync(candidate, cancellationToken);
            WriteSnapshotFiles(runDir, candidate, _directoryCreator, _logger);

            // Step 3: Evaluate
            EvaluationResult evalResult;
            try
            {
                evalResult = await _evaluationService.EvaluateAsync(
                    candidate, evalTasks, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var failed = candidate with
                {
                    Status = HarnessCandidateStatus.Failed,
                    FailureReason = ex.Message,
                };
                await _candidateRepository.SaveAsync(failed, cancellationToken);
                priorCandidateIds.Add(failed.CandidateId);
                _logger.LogWarning(
                    "Iteration {Iteration}: evaluation exception — {Message}", i, ex.Message);
                UpdateRunManifest(runDir, manifest, i, currentBestCandidate?.CandidateId,
                    seed.CandidateId, workingCandidateId: currentCandidate.CandidateId);
                await AppendLearningsAsync(runDir, BuildFailedLearningsEntry(i, ex.Message));
                priorLearnings = await ReadLearningsFileAsync(runDir);
                consecutiveNoImprovement++;
                if (noImprovementLimit > 0 && consecutiveNoImprovement >= noImprovementLimit)
                {
                    earlyStopReason = "no_improvement";
                    _logger.LogInformation(
                        "Stopping early at iteration {Iteration}: {Count} consecutive with no improvement",
                        i, consecutiveNoImprovement);
                    break;
                }
                continue;
            }

            // Step 4: Score, regression-gate, and track best
            var evaluated = candidate with
            {
                BestScore = evalResult.PassRate,
                TokenCost = evalResult.TotalTokenCost,
                Status = HarnessCandidateStatus.Evaluated,
            };
            await _candidateRepository.SaveAsync(evaluated, cancellationToken);
            priorCandidateIds.Add(evaluated.CandidateId);

            var acceptedAsNewBest = false;
            if (IsBetter(evaluated, toBeat, cfg.ScoreImprovementThreshold))
            {
                var regressionCheck = _regressionService.Check(regressionSuite, evalResult);
                if (regressionCheck.Passed)
                {
                    regressionSuite = await _regressionService.PromoteAsync(
                        regressionSuite, evalResult, previousBestEvalResult, runDir, cancellationToken);
                    previousBestEvalResult = evalResult;
                    currentBestCandidate = evaluated;
                    toBeat = evaluated;
                    acceptedAsNewBest = true;
                    _logger.LogInformation(
                        "Iteration {Iteration}: accepted as new best (pass rate: {PassRate:P2}, regression gate: {RegressionPassRate:P0})",
                        i, evalResult.PassRate, regressionCheck.PassRate);
                }
                else
                {
                    _logger.LogWarning(
                        "Iteration {Iteration}: IsBetter=true but regression gate FAILED " +
                        "(pass rate: {RegressionPassRate:P0}, failed tasks: [{FailedTasks}])",
                        i, regressionCheck.PassRate,
                        string.Join(", ", regressionCheck.FailedTaskIds));
                }
            }

            // Early-stop tracking
            if (acceptedAsNewBest)
                consecutiveNoImprovement = 0;
            else
                consecutiveNoImprovement++;

            // Step 5: Persist run state and learnings. The next proposal is built from this candidate, so it is the
            // working candidate the manifest records for a resume.
            currentCandidate = evaluated;
            UpdateRunManifest(runDir, manifest, i, currentBestCandidate?.CandidateId,
                seed.CandidateId, workingCandidateId: currentCandidate.CandidateId);

            await AppendLearningsAsync(runDir, BuildLearningsEntry(i, proposal, evalResult, acceptedAsNewBest));
            priorLearnings = await ReadLearningsFileAsync(runDir);

            if (noImprovementLimit > 0 && consecutiveNoImprovement >= noImprovementLimit)
            {
                earlyStopReason = "no_improvement";
                _logger.LogInformation(
                    "Stopping early at iteration {Iteration}: {Count} consecutive with no improvement",
                    i, consecutiveNoImprovement);
                break;
            }
        }

        // Use the regression-gate-validated best, not the repository's ungated PassRate pick.
        // _candidateRepository.GetBestAsync selects purely by PassRate among all Evaluated
        // candidates and has no knowledge of regression-gate outcomes, so it can return a
        // candidate whose regression check FAILED. currentBestCandidate is only advanced inside
        // the passed-gate branch above (or restored from the manifest on resume), so it is the only
        // selection consistent with the run manifest's bestCandidateId and the documented promotion
        // contract. If no proposal beat the seed and cleared the gate, this stays null and no
        // _proposed/ snapshot is written: the seed is the unchanged starting point, not a change to
        // propose, and a gate-failing (regressive) artifact is never emitted.
        return await CompleteRunAsync(
            command.OptimizationRunId, runDir, currentBestCandidate, baseline.EvaluatedSeed?.BestScore,
            executedIterations, earlyStopReason, cancellationToken);
    }

    // Writes the run's closing artifacts and result. bestCandidate is the gate-validated best (or null when no proposal
    // was accepted), never the seed.
    private async Task<OptimizationResult> CompleteRunAsync(
        Guid optimizationRunId, string runDir, HarnessCandidate? bestCandidate, double? seedScore,
        int iterationCount, string? earlyStopReason, CancellationToken ct)
    {
        var proposedDir = Path.Combine(runDir, "_proposed");
        WriteProposedSnapshot(proposedDir, bestCandidate, _directoryCreator, _logger);
        await WriteSummaryMarkdownAsync(runDir, optimizationRunId, ct);

        return new OptimizationResult
        {
            OptimizationRunId = optimizationRunId,
            BestCandidateId = bestCandidate?.CandidateId,
            BestScore = bestCandidate?.BestScore ?? 0.0,
            SeedScore = seedScore,
            IterationCount = iterationCount,
            ProposedChangesPath = bestCandidate is not null ? proposedDir : string.Empty,
            EarlyStopReason = earlyStopReason,
        };
    }

    private sealed record RunManifest
    {
        [JsonPropertyName("optimizationRunId")]
        public Guid OptimizationRunId { get; init; }

        [JsonPropertyName("lastCompletedIteration")]
        public int LastCompletedIteration { get; init; }

        [JsonPropertyName("bestCandidateId")]
        public Guid? BestCandidateId { get; init; }

        // The run's seed, so a resume reuses it rather than building and measuring a second one. Null in manifests
        // written before #1077.
        [JsonPropertyName("seedCandidateId")]
        public Guid? SeedCandidateId { get; init; }

        // The candidate the next proposal is built from: the latest evaluated one, or the seed. Null in manifests
        // written before #1077.
        [JsonPropertyName("workingCandidateId")]
        public Guid? WorkingCandidateId { get; init; }

        [JsonPropertyName("startedAt")]
        public DateTimeOffset StartedAt { get; init; }

        [JsonPropertyName("writeCompleted")]
        public bool WriteCompleted { get; init; }
    }
}
