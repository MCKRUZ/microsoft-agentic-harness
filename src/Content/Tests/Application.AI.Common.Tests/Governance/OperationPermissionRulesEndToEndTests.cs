using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.AI.Governance;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Moq;
using static Application.AI.Common.Tests.Governance.OperationRulesFixture;

namespace Application.AI.Common.Tests.Governance;

/// <summary>
/// Per-operation permission rules on the agent-turn path, driven end to end from the consumer's JSON
/// config through a real governor to a real <see cref="Infrastructure.AI.Tools.FileSystemTool"/>, with each
/// call in the shape the model sends: an <c>operation</c> and a <c>parametersJson</c> object.
/// </summary>
/// <remarks>
/// Most cases run under both tier defaults the shipped hosts use; a case that can only show its point under
/// one tier (an unnamed operation refused even where the tier allows everything) runs under that one. Under <c>Supervised</c> (default Ask)
/// only a working Allow rule lets a read through; under <c>Autonomous</c> (default Allow) only a working
/// Deny rule stops a write. A case that passes under one tier for the wrong reason fails under the other.
/// </remarks>
public sealed class OperationPermissionRulesEndToEndTests
{
    public static TheoryData<string> Tiers => new() { "Supervised", "Autonomous" };

    public static TheoryData<string, string> ReadOnlyOperationsUnderEachTier
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var tier in new[] { "Supervised", "Autonomous" })
                foreach (var operation in new[] { "read", "list", "search", "exists" })
                    data.Add(tier, operation);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Write_ByTheReadOnlyAgent_IsRefusedAndNothingIsWritten(string tier)
    {
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, "write", new { path = "src/app.cs", content = "x" });

        fixture.FileSystem.Verify(
            fs => fs.WriteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
        fixture.LastDecision.Reason.Should().Contain("Authoritative baseline from ProjectSettings");
    }

    [Theory]
    [MemberData(nameof(ReadOnlyOperationsUnderEachTier))]
    public async Task ReadOnlyOperation_ByTheReadOnlyAgent_ReachesTheFileSystem(string tier, string operation)
    {
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, operation, new { path = "src", search_term = "TODO" });

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Allowed);
        fixture.FileSystem.Invocations.Should().ContainSingle();
    }

    [Fact]
    public async Task OperationTheRulesDoNotName_ByTheReadOnlyAgent_IsRefusedEvenUnderAnAllowTier()
    {
        // The rules refuse the whole tool and allow only the reads, so an operation the tool may gain later
        // (here "delete") is refused, not left to a tier that allows everything.
        var fixture = Build("Autonomous");

        await fixture.InvokeAsAgentAsync(ReviewBot, "delete", new { path = "src/app.cs" });

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
        fixture.FileSystem.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_ByAnAgentTheRulesDoNotName_FallsToTheTierDefault()
    {
        // The rules are scoped to one agent: another agent under the Ask tier is not granted reads.
        var fixture = Build("Supervised");

        await fixture.InvokeAsAgentAsync("some-other-agent", "read", new { path = "src/app.cs" });

        fixture.FileSystem.Invocations.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Write_WithTheOperationInUpperCase_IsStillRefused(string tier)
    {
        // The tool lower-cases the operation itself, so "WRITE" runs as a write.
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, "WRITE", new { path = "src/app.cs", content = "x" });

        fixture.FileSystem.Verify(
            fs => fs.WriteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Write_WithTheOperationAsAJsonNode_IsStillRefused(string tier)
    {
        // A caller outside the standard pipeline can hand the operation over in a shape governance does not
        // read as a string, while the tool's own binding may still turn it into "write". Unknown is not "none".
        var fixture = Build(tier);
        var args = new AIFunctionArguments
        {
            ["operation"] = JsonValue.Create("write"),
            ["parametersJson"] = JsonSerializer.SerializeToElement(new { path = "src/app.cs", content = "x" })
        };

        await fixture.InvokeAsAgentAsync(ReviewBot, args);

        fixture.FileSystem.Verify(
            fs => fs.WriteFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Read_OfAProtectedPath_IsStoppedByTheSafetyGate(string tier)
    {
        // An Allow rule for reads must not open the paths the safety gates protect.
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, "read", new { path = "config/.env" });

        fixture.FileSystem.Invocations.Should().BeEmpty();
        fixture.LastDecision.Reason.Should().Contain("Safety gate");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Read_OfAProtectedPath_WithTheParameterNameInUpperCase_IsStillStopped(string tier)
    {
        // The tool reads parameters case-insensitively, so "PATH" is the path it reads.
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, "read", new { PATH = ".git/config" });

        fixture.FileSystem.Invocations.Should().BeEmpty();
        fixture.LastDecision.Reason.Should().Contain("Safety gate");
    }

    [Fact]
    public async Task Read_WithAParameterNameCollision_IsTreatedAsUnreadable()
    {
        // "path" inside parametersJson and "PATH" beside it name one parameter to a case-insensitive reader.
        // Picking either value could check one path while the tool reads the other, so neither is trusted.
        var fixture = Build("Autonomous");
        var args = new AIFunctionArguments
        {
            ["operation"] = JsonSerializer.SerializeToElement("read"),
            ["parametersJson"] = JsonSerializer.SerializeToElement(new { path = "src/app.cs" }),
            ["PATH"] = JsonSerializer.SerializeToElement(".ssh/id_rsa")
        };

        await fixture.InvokeAsAgentAsync(ReviewBot, args);

        fixture.FileSystem.Invocations.Should().BeEmpty();
        fixture.LastDecision.Reason.Should().Contain("Safety gate");
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Write_WithAParameterNameCollision_IsRefusedNotAsked(string tier)
    {
        // Unreadable parameters trip the safety gate, which asks a human. A refused operation must stay
        // refused: softening it to an ask would hand a denied write to an approver.
        var fixture = Build(tier);
        var args = new AIFunctionArguments
        {
            ["operation"] = JsonSerializer.SerializeToElement("write"),
            ["parametersJson"] = JsonSerializer.SerializeToElement(new { path = "src/app.cs", content = "x" }),
            ["PATH"] = JsonSerializer.SerializeToElement("src/other.cs")
        };

        await fixture.InvokeAsAgentAsync(ReviewBot, args);

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
    }

    [Theory]
    [MemberData(nameof(Tiers))]
    public async Task Write_ToAProtectedPath_IsRefusedNotAsked(string tier)
    {
        var fixture = Build(tier);

        await fixture.InvokeAsAgentAsync(ReviewBot, "write", new { path = ".git/config", content = "x" });

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Denied);
    }

    [Fact]
    public async Task RepeatedRefusedWrites_InVaryingCase_TripTheRateLimiter()
    {
        var fixture = Build("Autonomous");

        foreach (var operation in new[] { "write", "Write", "WRITE" })
            await fixture.InvokeAsAgentAsync(ReviewBot, operation, new { path = "src/app.cs", content = "x" });

        await fixture.InvokeAsAgentAsync(ReviewBot, "wRiTe", new { path = "src/app.cs", content = "x" });

        fixture.LastDecision.Reason.Should().Contain("rate limiter");
    }

    [Fact]
    public async Task RepeatedRefusedWrites_TripTheRateLimiterForFurtherWrites()
    {
        // The resolver checks the limiter under the call's operation, so denials must be counted under it
        // too. Counted under the bare tool instead, they would never add up and the limiter would be dead.
        var fixture = Build("Autonomous");

        for (var attempt = 0; attempt < 3; attempt++)
            await fixture.InvokeAsAgentAsync(ReviewBot, "write", new { path = "src/app.cs", content = $"x{attempt}" });

        await fixture.InvokeAsAgentAsync(ReviewBot, "write", new { path = "src/app.cs", content = "x3" });

        fixture.LastDecision.Reason.Should().Contain("rate limiter");
    }

    [Fact]
    public async Task RepeatedRefusedWrites_DoNotRateLimitReads()
    {
        // Refused writes are counted per operation, so they never auto-deny the reads the same agent may do.
        var fixture = Build("Autonomous");

        for (var attempt = 0; attempt < 5; attempt++)
            await fixture.InvokeAsAgentAsync(ReviewBot, "write", new { path = "src/app.cs", content = $"x{attempt}" });

        await fixture.InvokeAsAgentAsync(ReviewBot, "read", new { path = "src/app.cs" });

        fixture.LastDecision.Outcome.Should().Be(ToolDecisionOutcome.Allowed);
    }
}
