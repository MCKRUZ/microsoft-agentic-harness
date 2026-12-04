using Application.AI.Common.Evaluation.Models;
using Application.AI.Common.Helpers;
using Application.AI.Common.Services;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace Application.AI.Common.Tests.Services;

/// <summary>Pins who may fill the scoring copy: one turn, once, and only while a scorer is waiting for it.</summary>
public sealed class ToolCallEvidenceCaptureTests
{
    [Fact]
    public void ClaimCurrent_NobodyIsScoring_ReturnsNull() =>
        ToolCallEvidenceCapture.ClaimCurrent().Should().BeNull();

    [Fact]
    public async Task RunAsync_TurnRecordsItsCalls_ReturnsThemBesideTheResult()
    {
        var (result, evidence) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            await Task.Yield();
            RecordCall(ToolCallEvidenceCapture.ClaimCurrent()!, "outer");
            return 7;
        });

        result.Should().Be(7);
        evidence!.GetCalls().Single().ToolName.Should().Be("outer");
        evidence.HasEveryCall.Should().BeTrue();
    }

    [Fact]
    public async Task RunAsync_NoTurnClaimsIt_ReturnsNoEvidence()
    {
        // Null, not empty: "nothing was seen" must never read as "no tools were called".
        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() => Task.FromResult(1));

        evidence.Should().BeNull();
    }

    [Fact]
    public async Task RunAsync_TurnFailsBeforeRecording_ReturnsNoEvidence()
    {
        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
            Task.FromResult(ToolCallEvidenceCapture.ClaimCurrent()));

        evidence.Should().BeNull();
    }

    [Fact]
    public async Task ClaimCurrent_NestedTurn_CannotReplaceTheOuterTurnsCalls()
    {
        var (nested, evidence) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            var outer = ToolCallEvidenceCapture.ClaimCurrent()!;
            var claimedByNested = await Task.Run(ToolCallEvidenceCapture.ClaimCurrent);
            RecordCall(outer, "outer");
            return claimedByNested;
        });

        nested.Should().BeNull();
        evidence!.GetCalls().Single().ToolName.Should().Be("outer");
        evidence.Gaps.Should().Be(ToolCallEvidenceGaps.ClaimedTwice, "the nested turn's calls are not in the copy");
    }

    [Fact]
    public async Task ClaimCurrent_TurnStartedAfterTheClaimingTurnReturned_IsRefused()
    {
        // A pipeline step that runs after the handler sees the value as it was before the handler ran.
        var (later, evidence) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            await Task.Run(() => ToolCallEvidenceCapture.ClaimCurrent()!.Record([], []));
            return ToolCallEvidenceCapture.ClaimCurrent();
        });

        later.Should().BeNull();
        evidence!.Gaps.Should().Be(
            ToolCallEvidenceGaps.ClaimedTwice, "the later turn's calls are not in the copy, as after a retry or a replay");
    }

    public enum Moment { BeforeTheClaim, BeforeTheRecord, AfterTheRecord }

    [Theory]
    [InlineData(Moment.BeforeTheClaim)]
    [InlineData(Moment.BeforeTheRecord)]
    [InlineData(Moment.AfterTheRecord)]
    public async Task MarkUnseenWork_AtAnyPointInTheScoring_KeepsTheCallsButMarksThemIncomplete(Moment moment)
    {
        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            await MarkIfAsync(Moment.BeforeTheClaim);
            var capture = ToolCallEvidenceCapture.ClaimCurrent()!;
            await MarkIfAsync(Moment.BeforeTheRecord);
            RecordCall(capture, "outer");
            await MarkIfAsync(Moment.AfterTheRecord);
            return 0;
        });

        (evidence!.Gaps, evidence.GetCalls().Count).Should().Be((ToolCallEvidenceGaps.UnseenWork, 1));

        // Delegated work starts further down the call chain, so the mark must travel back up it.
        Task MarkIfAsync(Moment now) =>
            moment == now ? Task.Run(ToolCallEvidenceCapture.MarkUnseenWork) : Task.CompletedTask;
    }

    [Fact]
    public async Task MarkUnseenWork_NothingWasRecorded_StillGivesNoEvidence()
    {
        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
        {
            ToolCallEvidenceCapture.MarkUnseenWork();
            return Task.FromResult(0);
        });

        evidence.Should().BeNull();
    }

    [Fact]
    public async Task RunAsync_InsideAnotherScoredTurn_MarksOnlyTheOuterCopyIncomplete()
    {
        // While the inner one is in place, the outer one is told about nothing that happens.
        var (inner, outer) = await ToolCallEvidenceCapture.RunAsync(async () =>
        {
            RecordCall(ToolCallEvidenceCapture.ClaimCurrent()!, "outer");
            var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
            {
                RecordCall(ToolCallEvidenceCapture.ClaimCurrent()!, "inner");
                return Task.FromResult(0);
            });
            return evidence;
        });

        (inner!.Gaps, outer!.Gaps).Should().Be((ToolCallEvidenceGaps.None, ToolCallEvidenceGaps.UnseenWork));
    }

    [Fact]
    public async Task MarkUnseenWork_NobodyIsScoring_DoesNotAffectTheNextRun()
    {
        ToolCallEvidenceCapture.MarkUnseenWork();

        var (_, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
        {
            RecordCall(ToolCallEvidenceCapture.ClaimCurrent()!, "t");
            return Task.FromResult(0);
        });

        evidence!.HasEveryCall.Should().BeTrue();
    }

    [Fact]
    public async Task ClaimCurrent_WorkThatOutlivesTheScoring_IsRefused()
    {
        var release = new TaskCompletionSource();
        Task<ToolCallEvidenceCapture?>? background = null;

        await ToolCallEvidenceCapture.RunAsync(() =>
        {
            background = Task.Run(async () =>
            {
                await release.Task;
                return ToolCallEvidenceCapture.ClaimCurrent();
            });
            return Task.FromResult(0);
        });
        release.SetResult();

        (await background!).Should().BeNull();
    }

    [Fact]
    public async Task Record_AfterTheScoringEnded_KeepsNothing()
    {
        // A turn that timed out can still be running. What it records then must not be kept.
        var (capture, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
            Task.FromResult(ToolCallEvidenceCapture.ClaimCurrent()!));

        RecordCall(capture, "late");

        evidence.Should().BeNull();
        capture.IsHoldingEvidence.Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_Finished_LetsGoOfTheEvidence()
    {
        var (capture, evidence) = await ToolCallEvidenceCapture.RunAsync(() =>
        {
            var claimed = ToolCallEvidenceCapture.ClaimCurrent()!;
            RecordCall(claimed, "t");
            return Task.FromResult(claimed);
        });

        evidence.Should().NotBeNull();
        capture.IsHoldingEvidence.Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_DispatchThrows_LetsGoOfTheEvidenceAndRethrows()
    {
        ToolCallEvidenceCapture? claimed = null;

        var act = () => ToolCallEvidenceCapture.RunAsync<int>(() =>
        {
            claimed = ToolCallEvidenceCapture.ClaimCurrent();
            RecordCall(claimed!, "t");
            throw new InvalidOperationException("boom");
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        claimed!.IsHoldingEvidence.Should().BeFalse();
        ToolCallEvidenceCapture.ClaimCurrent().Should().BeNull();
    }

    [Fact]
    public async Task RunAsync_SeveralAtOnce_NeverMixesTheirCalls()
    {
        var runs = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            ToolCallEvidenceCapture.RunAsync(async () =>
            {
                var claimed = ToolCallEvidenceCapture.ClaimCurrent()!;
                await Task.Yield();
                RecordCall(claimed, $"tool-{i}");
                if (i % 2 == 1)
                    ToolCallEvidenceCapture.MarkUnseenWork();
                return i;
            })));

        runs.Should().AllSatisfy(run =>
            (run.Evidence!.GetCalls().Single().ToolName, run.Evidence.HasEveryCall)
                .Should().Be(($"tool-{run.Result}", run.Result % 2 == 0)));
    }

    /// <summary>Records one ordinary call whose original content matches it, so only a mark can make it incomplete.</summary>
    private static void RecordCall(ToolCallEvidenceCapture capture, string toolName) => capture.Record(
        [new ToolExchange("call", toolName, "{}", "result", HasResult: true, RoundOrdinal: 0, Threw: false)],
        [new FunctionCallContent("call", toolName), new FunctionResultContent("call", "result")]);
}
