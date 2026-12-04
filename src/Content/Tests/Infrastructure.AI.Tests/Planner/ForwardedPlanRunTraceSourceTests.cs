using Application.AI.Common.Interfaces.Compliance;
using Domain.Common.Compliance;
using FluentAssertions;
using Infrastructure.AI.Planner;
using Moq;
using Xunit;

namespace Infrastructure.AI.Tests.Planner;

/// <summary>The plan run trace holder passes every call to the plan store unchanged.</summary>
public sealed class ForwardedPlanRunTraceSourceTests
{
    [Fact]
    public async Task ListRunTracesAsync_PassesArgumentsAndResultThrough()
    {
        using var cancellation = new CancellationTokenSource();
        var traces = new PlanRunTraces(["step-conversation"], ["tool-result-scope"], ["run-budget"]);
        var store = new Mock<IPlanRunTraceSource>(MockBehavior.Strict);
        store.Setup(s => s.ListRunTracesAsync("owner", cancellation.Token)).ReturnsAsync(traces);

        var result = await new ForwardedPlanRunTraceSource(store.Object).ListRunTracesAsync("owner", cancellation.Token);

        result.Should().BeSameAs(traces);
    }

    [Fact]
    public void Holder_ImplementsEveryMemberItself()
    {
        typeof(ForwardedPlanRunTraceSource).GetInterfaceMap(typeof(IPlanRunTraceSource)).TargetMethods
            .Where(m => m.DeclaringType!.IsInterface)
            .Should().BeEmpty("a default added to the interface later would answer instead of the store");
    }
}
