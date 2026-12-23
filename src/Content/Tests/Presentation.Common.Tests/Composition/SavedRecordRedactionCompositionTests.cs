using System.Text.Encodings.Web;
using System.Text.Json;
using Application.AI.Common.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Presentation.Common.Tests.Composition;

/// <summary>
/// Proves a saved tool-call record loses a nested secret with the services real hosts use (#973), not
/// only with the ones a unit test builds by hand. A redactor registered without
/// <see cref="ISecretRedactor.RedactNamedValues"/> would skip the first pass without an error.
/// </summary>
public sealed class SavedRecordRedactionCompositionTests
{
    private const string Secret = "correct-horse-battery";

    /// <summary>
    /// The credential rule removes the closing quote after <c>Password=hunter2</c>. The last pass can't
    /// read the damaged record, so only the first pass can remove the nested secret.
    /// </summary>
    [Fact]
    public void Treat_CredentialBesideANestedSecret_RemovesTheSecret()
    {
        using var provider = CompositionRootTestHost.BuildProvider(new Dictionary<string, string?>());
        var treatment = provider.GetRequiredService<IToolCallReplayTreatment>();
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };
        var response = JsonSerializer.Serialize(new Dictionary<string, string> { ["x-api-key"] = Secret }, options);

        var treated = treatment.Treat(JsonSerializer.Serialize(new { value = "Password=hunter2", response }, options), "http");

        Assert.Contains("response", treated);
        Assert.DoesNotContain(Secret, treated);
    }
}
