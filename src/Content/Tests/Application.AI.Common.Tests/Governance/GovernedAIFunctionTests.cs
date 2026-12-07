using Application.AI.Common.Interfaces.Escalation;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Services.Governance;
using Application.AI.Common.Services.Tools;
using Domain.AI.Escalation;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Governance;

/// <summary>
/// Verifies the governed tool-function wrapper runs the ambient admission chain before invoking the
/// inner tool, blocks on a refusal without calling the tool, and passes through when nothing is armed.
/// </summary>
public sealed class GovernedAIFunctionTests
{
    private static (AIFunction inner, Func<bool> wasInvoked) MakeInner()
    {
        var invoked = false;
        var inner = AIFunctionFactory.Create(
            () => { invoked = true; return "inner-result"; },
            new AIFunctionFactoryOptions { Name = "file_system", Description = "test tool" });
        return (inner, () => invoked);
    }

    // ── #553: IsFromMcp is computed from whether the wrapped function is an
    // McpFailureNormalizingAIFunction, not a separately stored/forwarded field ──────────

    [Fact]
    public void IsFromMcp_WrappingAnMcpFailureNormalizingAIFunction_IsTrue()
    {
        var (inner, _) = MakeInner();
        var governed = new GovernedAIFunction(new McpFailureNormalizingAIFunction(inner));

        Assert.True(governed.IsFromMcp);
    }

    [Fact]
    public void IsFromMcp_WrappingAPlainFunction_IsFalse()
    {
        var (inner, _) = MakeInner();
        var governed = new GovernedAIFunction(inner);

        Assert.False(governed.IsFromMcp);
    }

    /// <summary>
    /// An inner function shaped like what <c>AIToolConverter</c> produces for a <c>ToolResult.Fail</c>:
    /// a <see cref="ConvertedToolFailure"/> return, paired with the same <c>MarshalResult</c> override
    /// that lets the marker reach this layer intact instead of being JSON-serialized away — see
    /// <see cref="ConvertedToolFailure"/>'s remarks for why that pairing is required.
    /// </summary>
    private static AIFunction MakeFailingInner(string errorText) =>
        AIFunctionFactory.Create(
            () => new ConvertedToolFailure(errorText),
            new AIFunctionFactoryOptions
            {
                Name = "file_system",
                Description = "test tool",
                MarshalResult = (result, _, _) => new ValueTask<object?>(result)
            });

    private static async Task<object?> InvokeUnder(IToolCallAdmissionPipeline pipeline, AIFunction inner)
    {
        using var armed = ToolAdmissionAccessor.Begin(pipeline);
        return await new GovernedAIFunction(inner)
            .InvokeAsync(new AIFunctionArguments(), CancellationToken.None);
    }

    [Fact]
    public async Task InvokeAsync_GovernorDenies_ReturnsDeniedMessageAndSkipsInner()
    {
        var (inner, wasInvoked) = MakeInner();
        var governor = new Mock<IToolInvocationGovernor>();
        governor
            .Setup(g => g.AuthorizeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyDictionary<string, object?>?>(), null, null, It.IsAny<Domain.AI.Permissions.ToolCallOperation?>()))
            .ReturnsAsync(ToolInvocationDecision.Deny("Error: tool 'file_system' was blocked by governance — denied."));

        var result = await InvokeUnder(AdmissionHarness.Pipeline(governor: governor.Object), inner);

        Assert.False(wasInvoked(), "inner tool must not run when governance denies");
        Assert.Contains("blocked by governance", result?.ToString());
    }

    [Fact]
    public async Task InvokeAsync_GovernorAllows_InvokesInner()
    {
        var (inner, wasInvoked) = MakeInner();

        await InvokeUnder(AdmissionHarness.Pipeline(), inner);

        Assert.True(wasInvoked(), "inner tool must run when governance allows");
    }

    [Fact]
    public async Task InvokeAsync_NoAmbientChain_PassesThrough()
    {
        var (inner, wasInvoked) = MakeInner();

        await new GovernedAIFunction(inner).InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.True(wasInvoked(), "inner tool must run when no admission chain is ambient");
    }

    /// <summary>
    /// #553: the actual wiring from <see cref="GovernedAIFunction.IsFromMcp"/> to the argument
    /// <see cref="IToolCallAdmissionPipeline.ApplyOutputPolicyAsync"/> receives — the two IsFromMcp_*
    /// tests above prove the property's own value, this proves that value actually reaches the pipeline
    /// call, for both a genuinely MCP-wrapped tool and a plain one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvokeAsync_PassesIsFromMcpToApplyOutputPolicy(bool wrapInMcpNormalizer)
    {
        var (inner, _) = MakeInner();
        bool? seenIsFromMcp = null;
        var sawCall = false;
        var pipeline = ApprovingPipeline(ApprovedCall(), (_, _, _, _, isFromMcp) =>
        {
            sawCall = true;
            seenIsFromMcp = isFromMcp;
        });

        var governedInner = wrapInMcpNormalizer ? new McpFailureNormalizingAIFunction(inner) : inner;
        using var armed = ToolAdmissionAccessor.Begin(pipeline.Object);
        await new GovernedAIFunction(governedInner).InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.True(sawCall);
        Assert.Equal(wrapInMcpNormalizer, seenIsFromMcp);
    }

    [Fact]
    public async Task InvokeAsync_AsksForLoopDetection_UnlikeEveryOtherCaller()
    {
        // The agent turn is the ONE caller that issues a repeatable series of tool calls in a single
        // unit of work, so it is the one caller that opts into the loop guard. If this ever stopped
        // being set, the spin detector would go quiet everywhere and every other test here would still
        // pass — the guard's stages are all permissive by default.
        var (inner, _) = MakeInner();
        ToolCallAdmissionRequest? seen = null;
        var pipeline = new Mock<IToolCallAdmissionPipeline>();
        pipeline
            .Setup(p => p.AdmitAsync(It.IsAny<ToolCallAdmissionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ToolCallAdmissionRequest, CancellationToken>((r, _) => seen = r)
            .Returns(ValueTask.FromResult(ToolCallAdmission.Allow()));
        pipeline
            .Setup(p => p.ApplyOutputPolicyAsync(
                It.IsAny<ToolCallAdmission>(), It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool?>()))
            .Returns<ToolCallAdmission, string, object?, CancellationToken, bool?>(
                (_, _, result, _, _) => ValueTask.FromResult(result));

        await InvokeUnder(pipeline.Object, inner);

        Assert.NotNull(seen);
        Assert.True(seen!.CountsTowardLoopDetection);
        Assert.Equal("file_system", seen.ToolName);
    }

    // ===== #325 execution reporting =====

    private static ApprovedCall ApprovedCall() =>
        new(Guid.NewGuid(), new ApprovalFailureKey("conv-1", "agent-1", "file_system"));

    /// <param name="onApplyOutputPolicy">
    /// Observes every <see cref="IToolCallAdmissionPipeline.ApplyOutputPolicyAsync"/> call without
    /// changing its passthrough return — reused by #553's <c>isFromMcp</c> wiring test instead of that
    /// test hand-rolling its own copy of this same mock (caught in review: a later signature change to
    /// this method would otherwise need updating this helper AND every ad hoc duplicate separately).
    /// </param>
    private static Mock<IToolCallAdmissionPipeline> ApprovingPipeline(
        ApprovedCall call,
        Action<ToolCallAdmission, string, object?, CancellationToken, bool?>? onApplyOutputPolicy = null)
    {
        var pipeline = new Mock<IToolCallAdmissionPipeline>();
        pipeline
            .Setup(p => p.AdmitAsync(It.IsAny<ToolCallAdmissionRequest>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(ToolCallAdmission.Allow().WithApproval(call)));
        if (onApplyOutputPolicy is null)
        {
            pipeline
                .Setup(p => p.ApplyOutputPolicyAsync(
                    It.IsAny<ToolCallAdmission>(), It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>(),
                    It.IsAny<bool?>()))
                .Returns<ToolCallAdmission, string, object?, CancellationToken, bool?>(
                    (_, _, result, _, _) => ValueTask.FromResult(result));
        }
        else
        {
            pipeline
                .Setup(p => p.ApplyOutputPolicyAsync(
                    It.IsAny<ToolCallAdmission>(), It.IsAny<string>(), It.IsAny<object?>(), It.IsAny<CancellationToken>(),
                    It.IsAny<bool?>()))
                .Callback(onApplyOutputPolicy)
                .Returns<ToolCallAdmission, string, object?, CancellationToken, bool?>(
                    (_, _, result, _, _) => ValueTask.FromResult(result));
        }
        return pipeline;
    }

    // GovernedAIFunction does not itself decide whether an approval exists to report against —
    // that no-op belongs to IToolCallAdmissionPipeline.ReportExecutionAsync (pinned in
    // ToolCallAdmissionPipelineTests), so this layer's contract is simply "always ask" on every
    // admitted call. The two tests below, against a raw mocked pipeline that has no such no-op
    // built in, are what prove the call happens on every path (success and failure).

    [Fact]
    public async Task InvokeAsync_ToolSucceeds_WithApproval_ReportsSucceeded()
    {
        var (inner, _) = MakeInner();
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        await InvokeUnder(pipeline.Object, inner);

        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r => r.Status == EscalationExecutionStatus.Succeeded),
                "agent-turn", CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task InvokeAsync_ToolReturnsConvertedFailure_WithApproval_ReportsFailedWithReason()
    {
        // #441: a no-throw ToolResult.Fail, flattened by AIToolConverter into a plain string, used
        // to be indistinguishable from a genuine success — this is the case that used to report
        // Succeeded. The marker is how AIToolConverter tells this layer the call actually failed.
        var inner = MakeFailingInner("Error: boom");
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        var result = await InvokeUnder(pipeline.Object, inner);

        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r =>
                    r.Status == EscalationExecutionStatus.Failed && r.FailureReason == "Error: boom"),
                "agent-turn", CancellationToken.None),
            Times.Once);
        // The model-facing text is unaffected by the marker — unwrapped back to the tool's own plain
        // error text before being returned, never the ConvertedToolFailure wrapper itself. Re-wrapped
        // as a JsonElement, the same shape a genuine success already has: the OpenAI chat client
        // sends a raw string verbatim but re-quotes anything else, so a bare string here would have
        // sent the model differently-formatted text for a failure than for a success.
        var resultStr = result is System.Text.Json.JsonElement je ? je.GetString() : result?.ToString();
        Assert.Equal("Error: boom", resultStr);
    }

    [Fact]
    public async Task InvokeAsync_McpFailureNormalizingWrapper_WithApproval_ReportsFailedWithReason()
    {
        // #468: normalization moved out of this class and into McpFailureNormalizingAIFunction
        // (see McpFailureNormalizingAIFunctionTests for that shape-detection coverage). This is the
        // integration proof that the two layers compose correctly — ToolChainBuilder.WrapGoverned
        // wraps an MCP tool in the normalizer before GovernedAIFunction, so by the time this class
        // sees a result, an MCP failure already looks exactly like every other ConvertedToolFailure.
        var mcpInner = AIFunctionFactory.Create(
            () => new { isError = true, content = new[] { new { type = "text", text = "Error: mcp boom" } } },
            new AIFunctionFactoryOptions { Name = "mcp_tool", Description = "test mcp tool" });
        var inner = new Application.AI.Common.Services.Tools.McpFailureNormalizingAIFunction(mcpInner);
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        var result = await InvokeUnder(pipeline.Object, inner);

        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r =>
                    r.Status == EscalationExecutionStatus.Failed && r.FailureReason == "Error: mcp boom"),
                "agent-turn", CancellationToken.None),
            Times.Once);
        // The marker is unwrapped back to plain text before reaching the model, same as any other
        // ConvertedToolFailure — see InvokeAsync_ToolReturnsConvertedFailure_WithApproval_ReportsFailedWithReason.
        var resultStr = result is System.Text.Json.JsonElement je ? je.GetString() : result?.ToString();
        Assert.Equal("Error: mcp boom", resultStr);
    }

    [Fact]
    public async Task InvokeAsync_UnwrappedToolSuccessShapedLikeMcpFailure_StillReportsSucceeded()
    {
        // This class recognizes exactly one failure shape now: ConvertedToolFailure. A tool that was
        // never wrapped in McpFailureNormalizingAIFunction — every keyed-DI or skill-provided tool,
        // and any MCP tool reached through a channel that doesn't apply the normalizer — has no way to
        // produce that marker just by having a JSON payload that happens to use isError/content field
        // names for unrelated business reasons. That closes the MISCLASSIFICATION risk #451/#465 were
        // about: this class no longer sniffs wire shape at all, so a coincidental isError-shaped
        // success can never be misread as a failure on ANY channel. It does not, on its own, guarantee
        // detection of a genuine MCP failure on a channel the normalizer was never wired onto —
        // ToolChainBuilder applies it, GoverningToolContextProvider's AIContext.Tools channel does not
        // (unchanged from before this class existed; #465's own investigation found no current path
        // for an MCP-backed AITool to reach that channel, which is why this was accepted rather than
        // fixed there too).
        var inner = AIFunctionFactory.Create(
            () => new { isError = true, content = new[] { new { type = "text", text = "3 lint errors found" } } },
            new AIFunctionFactoryOptions { Name = "lint_proxy_tool", Description = "test non-mcp tool" });
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        await InvokeUnder(pipeline.Object, inner);

        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r => r.Status == EscalationExecutionStatus.Succeeded),
                "agent-turn", CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task InvokeAsync_FailureTextCarriesASecret_ReportsRawText_PipelineOwnsRedaction()
    {
        // #460: sanitization and redaction of the reported/audit copy moved out of this class and into
        // ToolCallAdmissionPipeline.ReportExecutionAsync — the one chokepoint every reporting path
        // funnels through (see ToolCallAdmissionPipelineTests for the sanitize/redact proof). This
        // class's job now ends at handing the tool's raw failure text to ReportExecutionAsync
        // untreated; redacting it here too would just run the same treatment twice for no benefit.
        // The model-facing text is a separate concern already governed by the classification gate's
        // RedactsOutput verdict (mocked here as a pass-through).
        const string secret = "contact admin@example.com for access";
        var inner = MakeFailingInner(secret);
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        var result = await InvokeUnder(pipeline.Object, inner);

        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r =>
                    r.Status == EscalationExecutionStatus.Failed
                    && r.FailureReason == secret
                    && r.ToolName == "file_system"),
                "agent-turn", CancellationToken.None),
            Times.Once);

        var resultStr = result is System.Text.Json.JsonElement je ? je.GetString() : result?.ToString();
        Assert.Equal(secret, resultStr);
    }

    [Fact]
    public async Task InvokeAsync_ToolReturnsConvertedFailure_ReturnsSameRuntimeShapeAsSuccess()
    {
        // The OpenAI chat client (Microsoft.Extensions.AI.OpenAI's OpenAIChatClient) sends
        // FunctionResultContent.Result to the model verbatim when it's a raw CLR string, but
        // JSON-serializes (re-quoting) anything else, including a JsonElement. A genuine success
        // already reaches the model as a JsonElement (AIToolConverter's default marshaling) — if a
        // failure unwrapped to a bare string instead, the model would see differently-quoted text
        // for a failure than for a success, contradicting Unwrap's own documented contract.
        var (successInner, _) = MakeInner();
        var failureInner = MakeFailingInner("Error: boom");

        var successResult = await InvokeUnder(ApprovingPipeline(ApprovedCall()).Object, successInner);
        var failureResult = await InvokeUnder(ApprovingPipeline(ApprovedCall()).Object, failureInner);

        Assert.IsType<System.Text.Json.JsonElement>(successResult);
        Assert.IsType<System.Text.Json.JsonElement>(failureResult);
    }

    [Fact]
    public async Task InvokeAsync_NoAmbientChain_UnwrapsConvertedFailureToPlainText()
    {
        // The ungoverned bypass path never reports anything (no admission chain to report against),
        // but it must still unwrap the marker before returning — otherwise an internal type leaks
        // out to whatever called this AIFunction directly.
        var inner = MakeFailingInner("Error: boom");

        var result = await new GovernedAIFunction(inner)
            .InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        var resultStr = result is System.Text.Json.JsonElement je ? je.GetString() : result?.ToString();
        Assert.Equal("Error: boom", resultStr);
    }

    [Fact]
    public async Task InvokeAsync_ToolThrows_WithApproval_ReportsFailedAndStillRethrows()
    {
        Func<string> throwing = () => throw new InvalidOperationException("boom");
        var inner = AIFunctionFactory.Create(
            throwing, new AIFunctionFactoryOptions { Name = "file_system", Description = "test tool" });
        var call = ApprovedCall();
        var pipeline = ApprovingPipeline(call);

        Func<Task> act = () => InvokeUnder(pipeline.Object, inner);

        // MEAI's AIFunctionFactory wraps the delegate's throw in an AIFunctionArgumentException; the
        // wiring under test only needs to prove the report happened and something still escaped.
        await Assert.ThrowsAnyAsync<Exception>(act);
        pipeline.Verify(
            p => p.ReportExecutionAsync(
                It.IsAny<ToolCallAdmission>(),
                It.Is<ToolExecutionReport>(r => r.Status == EscalationExecutionStatus.Failed),
                "agent-turn", CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public void Decorator_PreservesInnerNameAndSchema()
    {
        var (inner, _) = MakeInner();
        var governed = new GovernedAIFunction(inner);

        Assert.Equal(inner.Name, governed.Name);
        Assert.Equal(inner.JsonSchema.ToString(), governed.JsonSchema.ToString());
    }
}
