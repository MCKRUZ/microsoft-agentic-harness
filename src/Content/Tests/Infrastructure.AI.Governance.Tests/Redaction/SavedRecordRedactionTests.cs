using System.Text.Encodings.Web;
using System.Text.Json;
using Application.AI.Common.Services;
using Domain.AI.Telemetry.Redaction;
using Domain.Common.Config;
using Infrastructure.AI.Governance.Adapters;
using Infrastructure.AI.Security;
using Infrastructure.AI.Telemetry.Redaction;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Redaction;

/// <summary>Runs a saved tool record through the real filters, in the order the app uses them (#973).</summary>
public sealed class SavedRecordRedactionTests
{
    private const string Value = "correct-horse-battery";

    /// <summary>Writes a quote inside a string as a backslash and a quote, not as a hex code.</summary>
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The first case has no number and no codes, so it is the control for the other two.</summary>
    [Theory]
    [InlineData("short", false)]
    [InlineData("short", true)]
    [InlineData(1084, false)]
    public void Treat_OrdinaryRecord_StaysValidAndRedactsByName(object id, bool defaultEncoder)
    {
        var options = defaultEncoder ? JsonSerializerOptions.Default : Relaxed;
        var response = JsonSerializer.Serialize(new Dictionary<string, string> { ["x-api-key"] = Value }, options);

        var result = Treat(JsonSerializer.Serialize(new { id, response }, options));

        Assert.DoesNotContain(Value, result);
        using var json = JsonDocument.Parse(result);
        Assert.Equal(id.ToString(), json.RootElement.GetProperty("id").ToString());
    }

    /// <summary>
    /// A number after a newline, and one between quotes that the default encoder writes as codes, in a record that also
    /// holds a secret.
    /// </summary>
    [Theory]
    [InlineData("219-09-9999")]
    [InlineData("4111 1111 1111 1111")]
    [InlineData("192.168.10.20")]
    [InlineData("DE89 3704 0044 0532 0130 00")]
    [InlineData("415-555-0132")]
    public void Treat_NumberAfterAJsonCode_IsRemovedAndTheRecordStaysValid(string value)
    {
        var response = JsonSerializer.Serialize(new Dictionary<string, string> { ["x-api-key"] = Value });
        foreach (var note in new[] { "text\n" + value, $"\"{value}\"" })
        {
            var result = Treat(JsonSerializer.Serialize(new { note, response }));

            Assert.DoesNotContain(Value, result);
            using var json = JsonDocument.Parse(result);
            Assert.DoesNotContain(value, json.RootElement.GetProperty("note").GetString());
        }
    }

    private static string Treat(string record) =>
        new ToolCallReplayTreatment(
            new CompositeResponseSanitizer(
                [new CredentialRedactor(), new ResponseInjectionScrubber(), new ExfiltrationUrlDetector()]),
            new DefaultContentRedactionFilter(),
            new PatternSecretRedactor([]),
            Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == new AppConfig()),
            NullLogger<ToolCallReplayTreatment>.Instance).Treat(record, "http");
}
