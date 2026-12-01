using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Skills;
using Application.Common.Helpers;
using Domain.AI.Agents;
using Domain.Common.Config.AI;
using Infrastructure.AI.Governance;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Agents;

/// <summary>
/// Parses the YAML frontmatter of an <c>AGENT.md</c> file into an <see cref="AgentDefinition"/>.
/// </summary>
/// <remarks>
/// Parses the fields an <see cref="AgentDefinition"/> carries: identity, categorisation, tags, and
/// source paths, plus the agent's own instructions (the <c>AGENT.md</c> body), its tool ceiling
/// (<c>allowed-tools</c>), and the ids of the skills it composes. Per-turn work such as resolving those
/// skills, merging instructions, and provisioning tools is done by the agent factory at build time, not here.
/// </remarks>
public sealed class AgentMetadataParser
{
    private readonly ILogger<AgentMetadataParser> _logger;
    private readonly ISkillFileReader _fileReader;
    private readonly IMcpSecurityScanner _scanner;
    private readonly IOptionsMonitor<AIConfig> _config;

    /// <summary>
    /// Initialises the parser with a logger for malformed-frontmatter diagnostics, the sandboxed reader
    /// every manifest is read through (#822), and a scanner that screens the manifest for
    /// prompt-injection payloads before it is trusted (issue #331).
    /// </summary>
    public AgentMetadataParser(
        ILogger<AgentMetadataParser> logger,
        ISkillFileReader fileReader,
        IMcpSecurityScanner scanner,
        IOptionsMonitor<AIConfig> config)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(fileReader);
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(config);

        _logger = logger;
        _fileReader = fileReader;
        _scanner = scanner;
        _config = config;
    }

    /// <summary>
    /// Reads and parses an <c>AGENT.md</c> file through the sandboxed <see cref="ISkillFileReader"/>.
    /// </summary>
    /// <remarks>
    /// The read goes through the reader, as <see cref="Infrastructure.AI.Skills.SkillMetadataParser"/>'s
    /// does, so a manifest is confined to the configured skill content roots and bounded by the reader's
    /// size cap. A raw <c>File.ReadAllText</c> would follow a link planted at the file and read it whole.
    /// This also applies to a bundle's staged <c>AGENT.md</c> (<c>BundleStagingService</c>): one over the
    /// reader's 10 MB cap now fails staging, where it was previously read in full, and the bundle is
    /// cleaned up by that service's existing catch-all.
    /// </remarks>
    /// <param name="agentFilePath">Absolute path to the <c>AGENT.md</c> file.</param>
    /// <param name="baseDirectory">Directory containing the <c>AGENT.md</c>; used as the <see cref="AgentDefinition.BaseDirectory"/>.</param>
    /// <returns>An <see cref="AgentDefinition"/> populated from the frontmatter.</returns>
    /// <exception cref="Application.AI.Common.Exceptions.SkillPathRefusedException">
    /// The path is outside the configured skill content roots.
    /// </exception>
    /// <exception cref="Application.AI.Common.Exceptions.SkillPathUnavailableException">
    /// The path belongs to those roots, but cannot be checked right now.
    /// </exception>
    public AgentDefinition ParseFromFile(string agentFilePath, string baseDirectory)
    {
        var raw = _fileReader.ReadText(agentFilePath);
        var (yaml, body) = YamlFrontmatterHelper.ExtractFrontmatter(raw);

        if (string.IsNullOrWhiteSpace(yaml))
            _logger.LogWarning("AGENT.md at {Path} has no YAML frontmatter; falling back to folder-name identity", agentFilePath);

        var name = ParseString(yaml, "name") ?? Path.GetFileName(baseDirectory);
        var id = ParseString(yaml, "id") ?? name;
        var description = ParseString(yaml, "description") ?? string.Empty;
        // Only trust the body as instructions when frontmatter actually parsed. When `yaml` is
        // empty the frontmatter was absent or malformed (already warned above), and ExtractFrontmatter
        // returns the whole file as `body` — capturing that would leak the raw `---`/YAML lines into
        // the agent's system prompt.
        var instructions = string.IsNullOrWhiteSpace(yaml) || string.IsNullOrWhiteSpace(body) ? null : body.Trim();

        ScanOrRefuse(name, description, instructions, agentFilePath);

        return new AgentDefinition
        {
            Id = id,
            Name = name,
            Description = description,
            Category = ParseString(yaml, "category"),
            Domain = ParseString(yaml, "domain"),
            Version = ParseString(yaml, "version"),
            Author = ParseString(yaml, "author"),
            Tags = ParseList(yaml, "tags"),
            Skills = ParseSkills(yaml),
            AllowedTools = ParseList(yaml, "allowed-tools"),
            Instructions = instructions,
            OrchestrationMode = ParseOrchestrationMode(yaml, agentFilePath),
            Participants = ParseList(yaml, "participants"),
            MagenticOptions = ParseMagenticOptions(yaml, agentFilePath),
            FilePath = agentFilePath,
            BaseDirectory = baseDirectory,
            LoadedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Parses the <c>orchestration:</c> frontmatter key. Any value other than the literal
    /// <c>magentic</c> (including an absent key) is <see cref="AgentOrchestrationMode.Single"/> —
    /// an unrecognised value is logged and treated as the safe default rather than refused, since
    /// a typo here should degrade to "runs as a normal agent," not fail the whole manifest.
    /// </summary>
    private AgentOrchestrationMode ParseOrchestrationMode(string? frontmatter, string agentFilePath)
    {
        var value = ParseString(frontmatter, "orchestration");
        if (value is null)
            return AgentOrchestrationMode.Single;

        if (value.Equals("magentic", StringComparison.OrdinalIgnoreCase))
            return AgentOrchestrationMode.Magentic;

        _logger.LogWarning(
            "AGENT.md at {Path} has unrecognised orchestration: '{Value}'; treating as Single",
            agentFilePath, value);
        return AgentOrchestrationMode.Single;
    }

    /// <summary>
    /// Parses the optional Magentic tuning frontmatter (<c>max-rounds</c>, <c>max-stalls</c>,
    /// <c>max-resets</c>, <c>require-plan-signoff</c>). Returns <see langword="null"/> when none of
    /// them are present, so a supervisor manifest that omits tuning entirely runs with MAF's own
    /// defaults via <see cref="AgentDefinition.MagenticOptions"/> being null, not a
    /// <see cref="MagenticAgentOptions"/> whose defaults happen to match.
    /// </summary>
    private MagenticAgentOptions? ParseMagenticOptions(string? frontmatter, string agentFilePath)
    {
        // minValue: 1 — a round/stall/reset ceiling of zero or negative is not a smaller ceiling, it's
        // a nonsensical one that would otherwise reach MAF's WorkflowBuilder unvalidated and fail deep
        // inside its coordination loop instead of degrading to "manifest didn't specify this."
        var maxRounds = ParseIntOrWarn(frontmatter, "max-rounds", agentFilePath, minValue: 1);
        var maxStalls = ParseIntOrWarn(frontmatter, "max-stalls", agentFilePath, minValue: 1);
        var maxResets = ParseIntOrWarn(frontmatter, "max-resets", agentFilePath, minValue: 1);
        var requirePlanSignoff = ParseBool(frontmatter, "require-plan-signoff");

        if (maxRounds is null && maxStalls is null && maxResets is null && requirePlanSignoff is null)
            return null;

        return new MagenticAgentOptions
        {
            MaxRounds = maxRounds,
            MaxStalls = maxStalls ?? 3,
            MaxResets = maxResets,
            RequirePlanSignoff = requirePlanSignoff ?? false,
        };
    }

    /// <summary>
    /// Parses an integer frontmatter key and logs a warning — naming the file, key, and rejected value
    /// — when the raw frontmatter actually declared one but it didn't parse or fell below
    /// <paramref name="minValue"/>. An absent key logs nothing, matching <see cref="ParseInt"/>'s own
    /// silent-degrade contract for that case; only a value the author actually wrote and got wrong is
    /// worth surfacing, the same distinction <see cref="ParseOrchestrationMode"/> already draws between
    /// "unset" and "set to something we don't understand."
    /// </summary>
    private int? ParseIntOrWarn(string? frontmatter, string key, string agentFilePath, int minValue)
    {
        var raw = ParseString(frontmatter, key);
        var parsed = ParseInt(frontmatter, key, minValue);

        if (raw is not null && parsed is null)
        {
            _logger.LogWarning(
                "AGENT.md at {Path} has {Key}: '{Value}', which is not a valid integer >= {MinValue}; ignoring it",
                agentFilePath, key, raw, minValue);
        }

        return parsed;
    }

    /// <summary>
    /// Screens an agent manifest's name/description and, separately, its instructions body for
    /// prompt-injection payloads before <see cref="ParseFromFile"/> constructs the
    /// <see cref="AgentDefinition"/> (issue #331). No exemption for first-party agents shipped in
    /// this template — see <see cref="Infrastructure.AI.Skills.SkillMetadataParser"/>'s sibling
    /// method for the same reasoning.
    /// </summary>
    /// <remarks>
    /// Unlike the skill-loading path, a refusal here is <b>not</b> automatically skip-and-continue
    /// for a bundle: <c>BundleStagingService</c>'s AGENT.md parse sits inside a plain
    /// <c>catch (Exception ex)</c> that fails the whole bundle — an agent manifest is the bundle's
    /// identity, so refusing the entire bundle when it's poisoned is the intended behaviour, not a
    /// gap. Discovery-path callers (<c>AgentMetadataRegistry.DiscoverInDirectory</c>) already catch
    /// generically and skip that one agent, continuing with the rest.
    /// </remarks>
    private void ScanOrRefuse(string name, string description, string? instructions, string agentFilePath) =>
        ManifestSecurityGate.ScanOrRefuse(
            _scanner, _logger, _config.CurrentValue.Governance, name, "agent", agentFilePath,
            shortFieldsContent: $"{name}\n{description}",
            instructions);

    private static string? ParseString(string? frontmatter, string key)
    {
        if (string.IsNullOrEmpty(frontmatter))
            return null;

        foreach (var line in frontmatter.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
                continue;

            var value = trimmed[(key.Length + 1)..].Trim().Trim('"', '\'');
            return string.IsNullOrEmpty(value) ? null : value;
        }

        return null;
    }

    /// <summary>
    /// Parses an integer-valued frontmatter key. Returns <see langword="null"/> when the key is
    /// absent, its value doesn't parse as an integer, or it parses below <paramref name="minValue"/> —
    /// the caller treats all three the same way (fall back to the framework default), so a malformed
    /// or out-of-range value degrades safely rather than refusing the manifest or reaching whatever
    /// consumes it unvalidated.
    /// </summary>
    private static int? ParseInt(string? frontmatter, string key, int minValue = int.MinValue)
    {
        var value = ParseString(frontmatter, key);
        return value is not null && int.TryParse(value, out var parsed) && parsed >= minValue
            ? parsed
            : null;
    }

    /// <summary>
    /// Parses a boolean-valued frontmatter key. Returns <see langword="null"/> when the key is
    /// absent or its value isn't <c>true</c>/<c>false</c> — see <see cref="ParseInt"/> for why an
    /// absent value and a malformed one are treated identically.
    /// </summary>
    private static bool? ParseBool(string? frontmatter, string key)
    {
        var value = ParseString(frontmatter, key);
        return value is not null && bool.TryParse(value, out var parsed) ? parsed : null;
    }

    private static IReadOnlyList<string> ParseList(string? frontmatter, string key)
    {
        if (string.IsNullOrEmpty(frontmatter))
            return [];

        foreach (var line in frontmatter.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = trimmed[(key.Length + 1)..].Trim();
            if (!rest.StartsWith('['))
                return [];

            return rest.Trim('[', ']')
                .Split(',')
                .Select(s => s.Trim().Trim('"', '\''))
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
        }

        return [];
    }

    /// <summary>
    /// Parses skill IDs from frontmatter, trying the plural <c>skills:</c> key first,
    /// then falling back to the singular <c>skill:</c> key for backward compatibility.
    /// </summary>
    private static IReadOnlyList<string> ParseSkills(string? frontmatter)
    {
        var list = ParseList(frontmatter, "skills");
        if (list.Count > 0)
            return list;

        var single = ParseString(frontmatter, "skill");
        return single is not null ? [single] : [];
    }
}
