namespace Infrastructure.AI.Security;

/// <summary>
/// Regex fragments shared by the key/value secret rules (<see cref="PatternSecretRedactor"/>,
/// <c>DefaultContentRedactionFilter</c> and the governance <c>CredentialRedactor</c>), so the rules
/// agree on what an assignment looks like and on which values are ordinary code rather than
/// credentials. The members are constants, so a <c>[GeneratedRegex]</c> pattern can be built from them.
/// </summary>
/// <remarks>
/// Source code names members after credential settings (<c>cancellationToken = default</c>,
/// <c>options.Password = null;</c>, <c>ApiKey =&gt; _options.ApiKey</c>). Without these fragments a
/// secret rule blanks those lines, and a reader of the redacted text (an agent, a log reader) loses
/// code it needs.
/// </remarks>
public static class SecretRuleFragments
{
    /// <summary>
    /// A value that is wholly a language keyword: <c>default</c>, <c>null</c>, <c>true</c>,
    /// <c>false</c>, <c>new</c> or <c>await</c>, plus <c>default!</c>, <c>null!</c>, <c>new()</c> and
    /// <c>default(T)</c>, optionally followed by any of <c>;,)]}</c>. The callers add what must come
    /// next.
    /// </summary>
    private const string KeywordValue =
        @"(?:(?:default|null)!?|true|false|new|await|new\(\)|default\([A-Za-z_][\w.<>?\[\]]*\))[;,)\]}]*";

    /// <summary>
    /// A lookahead that refuses a value that is wholly a language keyword (<c>default</c>,
    /// <c>null</c>, <c>true</c>, <c>false</c>, <c>new</c>, <c>await</c>, <c>default!</c>, <c>null!</c>,
    /// <c>new()</c> or <c>default(T)</c>, optionally followed by any of <c>;,)]}</c>) followed by
    /// whitespace or the end of the text.
    /// </summary>
    public const string CodeKeywordValue = "(?!" + KeywordValue + @"(?:\s|$))";

    /// <summary>
    /// <see cref="CodeKeywordValue"/> for raw text that is still JSON-escaped, such as a serialized
    /// payload too large to parse: the keyword may also end at a quote or at an escaped line break,
    /// tab or quote (<c>\n</c>, <c>\r</c>, <c>\t</c>, <c>\"</c>). Use it only on text known to be JSON;
    /// in plain or decoded text a backslash is an ordinary character.
    /// </summary>
    public const string CodeKeywordValueInEscapedText = "(?!" + KeywordValue + @"(?:\s|$|[""']|\\[nrt""]))";

    /// <summary>
    /// The operator between a key and its value: <c>=</c>, <c>:</c>, <c>:=</c>, or one of
    /// <c>=&gt;</c>, <c>==</c>, <c>===</c>, <c>!=</c>, <c>!==</c> when a quote or an attached value
    /// follows it. The comparison group is atomic so <c>!==</c> and <c>===</c> are never read as
    /// <c>!=</c> or <c>==</c> followed by a value starting with <c>=</c>.
    /// </summary>
    public const string AssignmentOperator = @"(?::=|(?>===|!==?|=>|==)(?=\s*[""']|\S)|=(?![=>])|:(?!=))";

    /// <summary>
    /// The operator in a connection-string setting (<c>Password=...</c>): <c>=</c>, or <c>==</c> or
    /// <c>=&gt;</c> with the value attached.
    /// </summary>
    public const string ConnectionStringOperator = @"(?:(?:==|=>)(?=\S)|=(?![=>]))";
}
