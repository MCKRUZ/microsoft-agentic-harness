using System.Text;
using System.Text.Json;
using Application.AI.Common.Helpers;
using FluentAssertions;
using Infrastructure.AI.Security;
using Xunit;

namespace Infrastructure.AI.Tests.Security;

/// <summary>
/// Source code names members after credential settings (<c>cancellationToken</c>,
/// <c>options.Password</c>, <c>ApiKey</c>). <see cref="PatternSecretRedactor"/> runs on traces,
/// tool-call replays and large tool output that the agent then reads in shortened form, so every
/// line it blanks is a line the agent cannot see. These tests pin both directions: ordinary code
/// passes through unchanged, and a real credential in the same shapes is still removed.
/// </summary>
public class PatternSecretRedactorOrdinaryCodeTests
{
    private static PatternSecretRedactor CreateRedactor() => new([]);

    public static TheoryData<string> OrdinaryCodeLines => new()
    {
        "public Task RunAsync(CancellationToken cancellationToken = default)",
        "public Task RunAsync(CancellationToken cancellationToken = default);",
        "options.Password = default;",
        "options.Password = default!;",
        "_accessToken = null;",
        "string? refreshToken = null,",
        "var token = default(string?);",
        "var secret = default(byte[]);",
        "Credentials = new();",
        "Secret = new()",
        "var token = await provider.GetTokenAsync(cancellationToken);",
        "if (accessToken == null) return;",
        "if (token != null) return;",
        "if (token !== null) return;",
        "if (token === undefinedValue) return;",
        "public string ApiKey => _options.ApiKey;",
        "Password = true,",
        "token: default,",
    };

    [Theory]
    [MemberData(nameof(OrdinaryCodeLines))]
    public void Redact_OrdinaryCodeLine_ReturnsItUnchanged(string line)
    {
        var sut = CreateRedactor();

        var result = sut.Redact(line);

        result.Should().Be(line);
    }

    public static TheoryData<string, string> CredentialShapes => new()
    {
        { "password=hunter2abc", "hunter2abc" },
        { "token = \"default\"", "default" },
        { "api_key: 'null'", "null" },
        { "Password=Default!2024;Server=db", "Default!2024" },
        { "token = null!x7Kq", "null!x7Kq" },
        { "secret = new(Passw0rd", "Passw0rd" },
        { "token = default(string?)hunter2", "hunter2" },
        { "token = truehunter2", "truehunter2" },
        { "token!==hunter2abc", "hunter2abc" },
        { "token===hunter2abc", "hunter2abc" },
        { "token==hunter2abc", "hunter2abc" },
        { "token != \"hunter2abc\"", "hunter2abc" },
        { "api_key => \"sk-abc123xyz\"", "sk-abc123xyz" },
        { "Password=>hunter2abc", "hunter2abc" },
        { "TOKEN := abc123xyz", "abc123xyz" },
        { "access_token:=abc123xyz", "abc123xyz" },
        { @"password=null\tX9fQ7zz", "X9fQ7zz" },
        { @"Password=default\nP4ssw0rd;", "P4ssw0rd" },
        { @"{""note"":""token=null\\tAbc9xyz""}", "Abc9xyz" },
    };

    [Theory]
    [MemberData(nameof(CredentialShapes))]
    public void Redact_CredentialValue_RemovesIt(string input, string secret)
    {
        var sut = CreateRedactor();

        var result = sut.Redact(input);

        result.Should().NotContain(secret);
    }

    [Fact]
    public void Redact_ComparisonOperator_KeepsTheWholeOperator()
    {
        var sut = CreateRedactor();

        var result = sut.Redact("token != \"hunter2abc\"");

        result.Should().Be("token != [REDACTED]");
    }

    [Fact]
    public void Redact_SmallJsonWrappingSourceCode_ReturnsItUnchanged()
    {
        var sut = CreateRedactor();
        var json = JsonSerializer.Serialize(new
        {
            content = "public Task RunAsync(CancellationToken cancellationToken = default)\n{\n    options.Password = default;\n}",
        });

        var result = sut.Redact(json);

        result.Should().Be(json);
    }

    [Fact]
    public void Redact_LargeSourceFileThroughToolPayloadPath_KeepsKeywordAssignments()
    {
        var sut = CreateRedactor();
        var source = LargeSourceFile();

        var result = ToolPayloadRedactor.Redact(source, sut);

        result.Should().Be(source);
    }

    [Fact]
    public void Redact_LargeJsonWrappingSourceCode_KeepsKeywordAssignments()
    {
        var sut = CreateRedactor();
        var json = JsonSerializer.Serialize(new { content = LargeSourceFile() });

        var result = sut.Redact(json);

        result.Should().Be(json);
    }

    [Fact]
    public void Redact_LargeJsonWithTabsAndWindowsLineEnds_KeepsKeywordAssignments()
    {
        var sut = CreateRedactor();
        var json = JsonSerializer.Serialize(new { content = SourceWithTabs() });

        var result = sut.Redact(json);

        result.Should().Be(json);
    }

    [Fact]
    public void Redact_LargeJsonWithBackslashEscapedQuotes_KeepsKeywordAssignments()
    {
        var sut = CreateRedactor();
        var source = SourceWithTabs() + "\tvar label = \"token = null\";\r\n";
        var escaped = source
            .Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        var json = "{\"content\":\"" + escaped + "\"}";

        var result = sut.Redact(json);

        result.Should().Be(json);
    }

    private static string SourceWithTabs() =>
        LargeSourceFile().Replace("\n", "\r\n") + "\t_accessToken = default;\t// reset\r\n";

    [Fact]
    public void Redact_ShortTextThatOnlyStartsLikeJson_UsesPlainTextRules()
    {
        var sut = CreateRedactor();

        var result = sut.Redact(@"[INFO] password=null\tX9fQ7zz");

        result.Should().NotContain("X9fQ7zz");
    }

    [Fact]
    public void Redact_LargeTextThatOnlyStartsLikeJson_UsesPlainTextRules()
    {
        var sut = CreateRedactor();
        var text = "[INFO] build log\n" + LargeSourceFile() + @"password=null\tX9fQ7zz" + "\n";

        var result = sut.Redact(text);

        result.Should().NotContain("X9fQ7zz");
    }

    [Fact]
    public void Redact_LargeJsonWrappingACredential_RemovesIt()
    {
        var sut = CreateRedactor();
        var json = JsonSerializer.Serialize(new
        {
            content = LargeSourceFile() + "\npassword=hunter2abc\nPassword=hunter3abc;\n",
        });

        var result = sut.Redact(json);

        result.Should().NotContain("hunter2abc").And.NotContain("hunter3abc");
    }

    /// <summary>
    /// Ordinary C# well past the 64 KB size at which the redactor stops parsing JSON and scans the
    /// raw text instead.
    /// </summary>
    private static string LargeSourceFile()
    {
        const string Method =
            "    public async Task<string> LoadAsync(string path, CancellationToken cancellationToken = default)\n" +
            "    {\n" +
            "        options.Password = default;\n" +
            "        _accessToken = null;\n" +
            "        if (accessToken == null) return string.Empty;\n" +
            "        return await File.ReadAllTextAsync(path, cancellationToken);\n" +
            "    }\n";
        var builder = new StringBuilder("public sealed class Loader\n{\n");
        while (builder.Length < 80 * 1024)
            builder.Append(Method);
        return builder.Append("}\n").ToString();
    }
}
