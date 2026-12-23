using Application.AI.Common.Helpers;
using Application.AI.Common.Interfaces;
using Domain.Common.Helpers;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Application.AI.Common.Tests.Helpers;

/// <summary>
/// Unit tests for <see cref="ToolPayloadRedactor"/>. The load-bearing invariant here is fail-loud, not
/// fail-open: a redactor that violates <see cref="ISecretRedactor.Redact"/>'s contract (returning
/// <see langword="null"/> for non-null input) must never result in the raw, unredacted payload silently
/// reaching a caller — see <see cref="Redact_ContractViolatingRedactor_ThrowsRatherThanLeakingRawPayload"/>.
/// </summary>
public sealed class ToolPayloadRedactorTests
{
    private sealed class NullReturningRedactor : ISecretRedactor
    {
        public string? Redact(string? input) => null;
        public string? RedactNamedValues(string? input) => null;
        public bool IsSecretKey(string configKey) => false;
    }

    private sealed class MarkerRedactor : ISecretRedactor
    {
        public const string Secret = "super-secret-value";
        public const string Replacement = "[REDACTED]";

        public string? Redact(string? input) => input?.Replace(Secret, Replacement);
        public bool IsSecretKey(string configKey) => false;
    }

    /// <summary>
    /// Returns a LONGER string than it was given, as PatternSecretRedactor can when its marker is longer
    /// than the secret it replaces — without depending on Infrastructure.AI from this Application-layer
    /// test project. Isolates RedactForStreaming's own post-redaction ceiling check.
    /// </summary>
    private sealed class InflatingRedactor : ISecretRedactor
    {
        public string? Redact(string? input) => input + new string('x', ToolPayloadRedactor.MaxStreamedToolCallPayloadLength);
        public bool IsSecretKey(string configKey) => false;
    }

    [Fact]
    public void Redact_NullRedactor_ReturnsPayloadUnchanged()
    {
        var result = ToolPayloadRedactor.Redact("api_key=super-secret", redactor: null);

        result.Should().Be("api_key=super-secret");
    }

    [Fact]
    public void Redact_ContractViolatingRedactor_ThrowsRatherThanLeakingRawPayload()
    {
        var redactor = new NullReturningRedactor();

        var act = () => ToolPayloadRedactor.Redact("api_key=super-secret", redactor);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*violating*")
            .Which.Message.Should().NotContain("super-secret");
    }

    [Fact]
    public void RedactNamedValues_NullRedactor_ReturnsPayloadUnchanged()
    {
        var result = ToolPayloadRedactor.RedactNamedValues("api_key=super-secret", redactor: null);

        result.Should().Be("api_key=super-secret");
    }

    [Fact]
    public void RedactNamedValues_ContractViolatingRedactor_ThrowsRatherThanLeakingRawPayload()
    {
        var act = () => ToolPayloadRedactor.RedactNamedValues("api_key=super-secret", new NullReturningRedactor());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*violating*")
            .Which.Message.Should().NotContain("super-secret");
    }

    /// <summary>A redactor written before this method existed must keep working, and change nothing here.</summary>
    [Fact]
    public void RedactNamedValues_RedactorWithoutTheMethod_ReturnsPayloadUnchanged()
    {
        var result = ToolPayloadRedactor.RedactNamedValues(MarkerRedactor.Secret, new MarkerRedactor());

        result.Should().Be(MarkerRedactor.Secret);
    }

    [Fact]
    public void RedactAndTruncate_RedactsBeforeTruncating()
    {
        var redactor = new MarkerRedactor();
        var padding = new string('x', 20);
        var payload = $"{padding}{MarkerRedactor.Secret}";
        var redactedLength = padding.Length + MarkerRedactor.Replacement.Length;

        // maxLength sits just above the fully-redacted length, but well below the raw payload length —
        // long enough to keep the whole "[REDACTED]" replacement intact, too short to have kept an
        // unredacted secret if truncation had run before redaction instead of after.
        var maxLength = redactedLength + 2;
        payload.Length.Should().BeGreaterThan(maxLength, "the test must force real truncation to be meaningful");

        var result = ToolPayloadRedactor.RedactAndTruncate(payload, redactor, maxLength);

        result.Should().Contain(MarkerRedactor.Replacement);
        result.Should().NotContain("super-secret");
    }

    [Fact]
    public void RedactAndTruncate_NullRedactor_StillTruncates()
    {
        var payload = new string('a', 50);

        var result = ToolPayloadRedactor.RedactAndTruncate(payload, redactor: null, maxLength: 10);

        result.Should().Be(new string('a', 10));
    }

    [Fact]
    public void RedactForStreaming_UnderCeiling_RedactsAndIsNotWithheld()
    {
        var redactor = new MarkerRedactor();
        var payload = $"before {MarkerRedactor.Secret} after";

        var result = ToolPayloadRedactor.RedactForStreaming(payload, redactor, NullLogger.Instance, new SanitizedIdentifier("search"), new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeFalse();
        result.Json.Should().Contain(MarkerRedactor.Replacement).And.NotContain("super-secret");
    }

    [Fact]
    public void RedactForStreaming_AboveCeiling_WithholdsWithoutRedacting()
    {
        var payload = new string('x', ToolPayloadRedactor.MaxStreamedToolCallPayloadLength + 1);

        var result = ToolPayloadRedactor.RedactForStreaming(payload, redactor: null, NullLogger.Instance, new SanitizedIdentifier("search"), new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Json.Should().Be("{}");
    }

    /// <summary>
    /// Redaction can inflate a payload past the ceiling even when the INPUT was under it —
    /// PatternSecretRedactor's marker can be longer than the secret it replaces. The ceiling must be
    /// checked on the OUTPUT too, or the "16KB ceiling" the OpenAPI spec documents isn't actually true.
    /// </summary>
    [Fact]
    public void RedactForStreaming_RedactionInflatesOutputPastCeiling_Withholds()
    {
        var payload = "small input, well under the ceiling";
        payload.Length.Should().BeLessThan(ToolPayloadRedactor.MaxStreamedToolCallPayloadLength,
            "the test must exercise the OUTPUT check, not the input pre-check");

        var result = ToolPayloadRedactor.RedactForStreaming(payload, new InflatingRedactor(), NullLogger.Instance, new SanitizedIdentifier("search"), new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Json.Should().Be("{}");
    }

    /// <summary>
    /// A redaction-contract violation must withhold, not silently pass through as a normal
    /// (Withheld: false) empty-object result — the two failure modes ("too large" and "redaction
    /// broke") must be indistinguishable to the client precisely because both mean "the real
    /// arguments never arrived," and a caller must never mistake either for genuinely empty
    /// arguments.
    /// </summary>
    [Fact]
    public void RedactForStreaming_RedactorThrows_WithholdsRatherThanReturningNormalEmptyObject()
    {
        var redactor = new NullReturningRedactor();

        var result = ToolPayloadRedactor.RedactForStreaming("api_key=super-secret", redactor, NullLogger.Instance, new SanitizedIdentifier("search"), new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Json.Should().Be("{}");
    }

    /// <summary>
    /// The warning must carry the actual exception the redactor threw, not just a message — the shared
    /// RedactWithCeiling helper both call sites route through takes a caller-supplied logging callback
    /// specifically so the exception (needed for its stack trace) isn't dropped along the way.
    /// </summary>
    [Fact]
    public void RedactForStreaming_RedactorThrows_LogsTheActualException()
    {
        var redactor = new NullReturningRedactor();
        var logger = new Mock<ILogger>();

        ToolPayloadRedactor.RedactForStreaming(
            "api_key=super-secret", redactor, logger.Object,
            new SanitizedIdentifier("search"), new SanitizedIdentifier("call-1"));

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.Is<Exception>(ex => ex is InvalidOperationException),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    /// <summary>Result-path counterpart to <see cref="RedactForStreaming_RedactorThrows_LogsTheActualException"/>.</summary>
    [Fact]
    public void RedactResultForStreaming_RedactorThrows_LogsTheActualException()
    {
        var redactor = new NullReturningRedactor();
        var logger = new Mock<ILogger>();

        ToolPayloadRedactor.RedactResultForStreaming(
            "some result text", redactor, logger.Object, new SanitizedIdentifier("call-1"));

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.Is<Exception>(ex => ex is InvalidOperationException),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    /// <summary>
    /// Result-path counterpart to <see cref="RedactForStreaming_RedactorThrows_WithholdsRatherThanReturningNormalEmptyObject"/>.
    /// </summary>
    [Fact]
    public void RedactResultForStreaming_RedactorThrows_WithholdsRatherThanReturningNormalEmptyObject()
    {
        var redactor = new NullReturningRedactor();

        var result = ToolPayloadRedactor.RedactResultForStreaming("some result text", redactor, NullLogger.Instance, new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Text.Should().BeEmpty();
    }

    /// <summary>Result-path counterpart to the args ceiling/inflation tests above.</summary>
    [Fact]
    public void RedactResultForStreaming_AboveCeiling_WithholdsWithoutRedacting()
    {
        var oversized = new string('x', ToolPayloadRedactor.MaxStreamedToolCallPayloadLength + 1);

        var result = ToolPayloadRedactor.RedactResultForStreaming(oversized, redactor: null, NullLogger.Instance, new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Text.Should().BeEmpty();
    }

    [Fact]
    public void RedactResultForStreaming_RedactionInflatesOutputPastCeiling_Withholds()
    {
        var payload = new string('x', ToolPayloadRedactor.MaxStreamedToolCallPayloadLength - 10);
        payload.Length.Should().BeLessThan(ToolPayloadRedactor.MaxStreamedToolCallPayloadLength,
            "the test must exercise the OUTPUT check, not the input pre-check");

        var result = ToolPayloadRedactor.RedactResultForStreaming(payload, new InflatingRedactor(), NullLogger.Instance, new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeTrue();
        result.Text.Should().BeEmpty();
    }

    [Fact]
    public void RedactResultForStreaming_UnderCeiling_ReturnsRedactedTextUnwithheld()
    {
        var result = ToolPayloadRedactor.RedactResultForStreaming(
            $"contains {MarkerRedactor.Secret}", new MarkerRedactor(), NullLogger.Instance, new SanitizedIdentifier("call-1"));

        result.Withheld.Should().BeFalse();
        result.Text.Should().Be($"contains {MarkerRedactor.Replacement}");
    }
}
