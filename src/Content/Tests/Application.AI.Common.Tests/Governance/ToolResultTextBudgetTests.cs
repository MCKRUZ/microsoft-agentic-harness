using System.Text.Json;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Telemetry;
using Application.AI.Common.Services.Governance;
using Domain.AI.Governance;
using Domain.AI.Telemetry.Redaction;
using FluentAssertions;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Governance;

/// <summary>
/// One tool result is judged within one <see cref="SanitizationBudget"/>: however many blocks the
/// result arrives in, and however deeply they nest, every sanitizer call for that result receives the
/// same budget instance, and a separate result gets a budget of its own.
/// </summary>
public sealed class ToolResultTextBudgetTests
{
    private const string ToolName = "fetch";

    [Fact]
    public void Sanitize_MultiBlockResult_GivesEveryBlockTheSameBudget()
    {
        var sanitizer = new RecordingSanitizer();
        AIContent[] blocks = [new TextContent("first"), new TextContent("second"), new TextContent("third")];

        ToolResultText.Sanitize(blocks, sanitizer, ToolName);

        AssertOneSharedBudget(sanitizer, expectedCalls: 3);
    }

    [Fact]
    public void Sanitize_NestedFunctionResult_GivesNestedBlocksTheSameBudgetAsOuterOnes()
    {
        var sanitizer = new RecordingSanitizer();
        AIContent[] nested = [new TextContent("nested one"), new TextContent("nested two")];
        AIContent[] blocks = [new TextContent("outer"), new FunctionResultContent("call-1", nested)];

        ToolResultText.Sanitize(blocks, sanitizer, ToolName);

        AssertOneSharedBudget(sanitizer, expectedCalls: 3);
    }

    [Fact]
    public void Sanitize_SerializedMultiBlockResult_GivesEveryBlockTheSameBudget()
    {
        var sanitizer = new RecordingSanitizer();
        var structured = JsonSerializer.SerializeToElement(new
        {
            content = new object[]
            {
                new { type = "text", text = "first" },
                new { type = "text", text = "second" }
            },
            structuredContent = new { rows = 2 },
            isError = false
        });

        ToolResultText.Sanitize(structured, sanitizer, ToolName);

        AssertOneSharedBudget(sanitizer, expectedCalls: 2);
    }

    [Fact]
    public void SanitizeAndRedact_MultiBlockResult_GivesEveryBlockTheSameBudget()
    {
        var sanitizer = new RecordingSanitizer();
        var redactionFilter = new Mock<IContentRedactionFilter>();
        redactionFilter
            .Setup(f => f.Redact(It.IsAny<string?>(), It.IsAny<IReadOnlyList<RedactionCategory>>()))
            .Returns((string? text, IReadOnlyList<RedactionCategory> _) => text ?? string.Empty);
        AIContent[] blocks = [new TextContent("first"), new TextContent("second")];

        ToolResultText.SanitizeAndRedact(blocks, sanitizer, redactionFilter.Object, ToolName);

        AssertOneSharedBudget(sanitizer, expectedCalls: 2);
    }

    [Fact]
    public void Sanitize_SeparateResults_GetSeparateBudgets()
    {
        var sanitizer = new RecordingSanitizer();

        ToolResultText.Sanitize("first result", sanitizer, ToolName);
        ToolResultText.Sanitize("second result", sanitizer, ToolName);

        sanitizer.Budgets.Should().HaveCount(2).And.OnlyContain(b => b != null);
        sanitizer.Budgets[0].Should().NotBeSameAs(sanitizer.Budgets[1]);
    }

    private static void AssertOneSharedBudget(RecordingSanitizer sanitizer, int expectedCalls)
    {
        sanitizer.Budgets.Should().HaveCount(expectedCalls);
        sanitizer.Budgets.Should().OnlyContain(b => b != null);
        sanitizer.Budgets.Should().AllSatisfy(b => b.Should().BeSameAs(sanitizer.Budgets[0]));
    }

    /// <summary>Records the budget each call receives and changes nothing.</summary>
    private sealed class RecordingSanitizer : ICompositeResponseSanitizer
    {
        public int? FindUnclosedOpener(string content, string? toolName = null) => null;

        public List<SanitizationBudget?> Budgets { get; } = [];

        public SanitizationResult Sanitize(string content, string? toolName = null, SanitizationBudget? budget = null)
        {
            Budgets.Add(budget);
            return SanitizationResult.Clean(content);
        }
    }
}
