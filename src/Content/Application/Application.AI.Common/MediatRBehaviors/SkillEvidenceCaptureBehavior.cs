using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.MediatR;
using Application.AI.Common.Interfaces.SkillEvidence;
using Application.AI.Common.Interfaces.Telemetry;
using Domain.AI.KnowledgeGraph.Scoping;
using Domain.AI.SkillEvidence;
using Domain.AI.Telemetry.Redaction;
using Domain.Common.Config;
using Domain.Common.Config.AI.SkillEvidence;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Application.AI.Common.MediatRBehaviors;

/// <summary>
/// Post-turn pipeline behavior that records how the skills on each agent turn performed, as a
/// <see cref="SkillTurnEvidence"/> — the evidence base for later proposing edits to a skill from production
/// use. No model call is made.
/// </summary>
/// <remarks>
/// <para>
/// Runs only when <see cref="SkillEvidenceConfig.Enabled"/> is set <em>and</em> the turn's tenant has opted
/// in (<see cref="SkillEvidenceConfig.ContributingTenants"/>, or
/// <see cref="SkillEvidenceConfig.IncludeUntenantedTurns"/> for a turn with no tenant), and only for an
/// <see cref="IAgentTurnRequest"/> whose <see cref="IAgentTurnResult"/> names at least one skill. A
/// multi-agent turn names none, so it records nothing rather than charging one outcome to every
/// participant's skills.
/// </para>
/// <para>
/// The one piece of user text kept is the task gist: the request redacted with every
/// <see cref="RedactionCategory"/> (<see cref="RedactionCategories.All"/>) and then shortened. Redaction runs before shortening, so a secret cut
/// in half at the boundary cannot slip past a pattern that needs the whole value. If no redaction filter is
/// registered the record is not stored at all. The request is also screened for prompt injection; a
/// flagged record is kept for counting but marked so a proposer never sees it, and a host with no scanner
/// marks every record flagged rather than vouching for text nothing checked.
/// </para>
/// <para>
/// Mirrors <see cref="SkillEffectivenessTrackingBehavior{TRequest, TResponse}"/>: the response returns
/// immediately and the record is written fire-and-forget in a fresh DI scope re-established as the ambient
/// request scope, so the store stamps the caller's owner and tenant from a live provider. The closure
/// captures no request-scoped service and not the request cancellation token. Capture failures are logged
/// and never reach the turn.
/// </para>
/// </remarks>
public sealed class SkillEvidenceCaptureBehavior<TRequest, TResponse>
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAmbientRequestScope _ambientScope;
    private readonly IOptionsMonitor<AppConfig> _appConfig;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SkillEvidenceCaptureBehavior<TRequest, TResponse>> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SkillEvidenceCaptureBehavior{TRequest, TResponse}"/> class.
    /// </summary>
    public SkillEvidenceCaptureBehavior(
        IServiceScopeFactory scopeFactory,
        IAmbientRequestScope ambientScope,
        IOptionsMonitor<AppConfig> appConfig,
        TimeProvider timeProvider,
        ILogger<SkillEvidenceCaptureBehavior<TRequest, TResponse>> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(ambientScope);
        ArgumentNullException.ThrowIfNull(appConfig);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _ambientScope = ambientScope;
        _appConfig = appConfig;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var response = await next();

        var config = _appConfig.CurrentValue.AI.SkillEvidence;
        if (!config.Enabled)
            return response;

        if (request is not IAgentTurnRequest turnRequest || response is not IAgentTurnResult turnResult)
            return response;

        if (turnResult.SkillIds.Count == 0)
            return response;

        var tenantId = ScopeIdentity.Canonicalize(
            _ambientScope.Current?.GetService<IKnowledgeScope>()?.TenantId);
        if (!IsContributing(config, tenantId))
            return response;

        var capture = new PendingCapture(
            turnRequest.AgentId,
            turnRequest.ConversationId,
            turnRequest.TurnNumber,
            turnRequest.UserMessage,
            turnResult.SkillIds,
            turnResult.SkillActivity,
            turnResult.InputTokens,
            turnResult.OutputTokens,
            _timeProvider.GetUtcNow(),
            config.TaskGistMaxChars);

        _ = Task.Run(() => PersistAsync(capture));

        return response;
    }

    /// <summary>
    /// Whether a turn in <paramref name="tenantId"/> counts as evidence under <paramref name="config"/>. A
    /// turn with no tenant counts only when <see cref="SkillEvidenceConfig.IncludeUntenantedTurns"/> is set.
    /// </summary>
    internal static bool IsContributing(SkillEvidenceConfig config, string? tenantId) =>
        tenantId is null
            ? config.IncludeUntenantedTurns
            : config.ContributingTenants.Any(t => ScopeIdentity.AreSame(t, tenantId));

    /// <summary>
    /// Builds the per-skill attribution: every skill the turn declared, with the version the registry
    /// currently holds and whether the model loaded it on demand (matched by skill id or name).
    /// </summary>
    internal static IReadOnlyList<SkillEvidenceSkill> BuildSkills(
        IReadOnlyList<string> skillIds,
        IReadOnlyList<string> loadedSkillNames,
        ISkillMetadataRegistry? registry)
    {
        var loaded = new HashSet<string>(loadedSkillNames, StringComparer.OrdinalIgnoreCase);

        return skillIds
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id =>
            {
                var definition = registry?.TryGet(id);
                var wasLoaded = loaded.Contains(id) || (definition is not null && loaded.Contains(definition.Name));
                return new SkillEvidenceSkill(
                    id,
                    definition?.ContentHash,
                    wasLoaded ? SkillExposure.LoadedOnDemand : SkillExposure.Declared);
            })
            .ToList();
    }

    /// <summary>
    /// Redacts the whole request with every category, then shortens it. Shortening after redaction keeps a
    /// secret that straddles the boundary from being cut into a fragment no pattern recognises.
    /// </summary>
    internal static string BuildTaskGist(string userMessage, int maxChars, IContentRedactionFilter redactor)
    {
        var redacted = redactor.Redact(userMessage, RedactionCategories.All);
        if (maxChars <= 0 || redacted.Length <= maxChars)
            return redacted;

        var cut = maxChars;
        if (char.IsHighSurrogate(redacted[cut - 1]))
            cut--;

        return redacted[..cut];
    }

    private async Task PersistAsync(PendingCapture capture)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            using var _ = _ambientScope.BeginScope(scope.ServiceProvider);
            var services = scope.ServiceProvider;

            var redactor = services.GetService<IContentRedactionFilter>();
            if (redactor is null)
            {
                _logger.LogWarning(
                    "Skill evidence not captured for conversation {ConversationId} turn {Turn}: no content redaction filter is registered",
                    capture.ConversationId, capture.TurnNumber);
                return;
            }

            var evidence = BuildEvidence(capture, redactor, services.GetService<IPromptInjectionScanner>(),
                services.GetService<ISkillMetadataRegistry>());

            var result = await services.GetRequiredService<ISkillEvidenceStore>().SaveAsync(evidence, CancellationToken.None);
            if (result.IsSuccess)
                _logger.LogDebug(
                    "Captured skill evidence {EvidenceId} for conversation {ConversationId} turn {Turn}",
                    evidence.EvidenceId, capture.ConversationId, capture.TurnNumber);
            else
                _logger.LogWarning(
                    "Failed to persist skill evidence for conversation {ConversationId} turn {Turn}: {Errors}",
                    capture.ConversationId, capture.TurnNumber, string.Join(", ", result.Errors));
        }
        catch (Exception ex)
        {
            // Runs on a discarded Task.Run: an unobserved exception would otherwise escape.
            _logger.LogWarning(ex,
                "Skill-evidence capture failed for conversation {ConversationId} turn {Turn}",
                capture.ConversationId, capture.TurnNumber);
        }
    }

    private static SkillTurnEvidence BuildEvidence(
        PendingCapture capture,
        IContentRedactionFilter redactor,
        IPromptInjectionScanner? scanner,
        ISkillMetadataRegistry? registry) =>
        new()
        {
            EvidenceId = Guid.NewGuid(),
            AgentId = capture.AgentId,
            ConversationId = capture.ConversationId,
            TurnNumber = capture.TurnNumber,
            CreatedAt = capture.CreatedAt,
            Skills = BuildSkills(capture.SkillIds, capture.Activity.LoadedSkillNames, registry),
            ToolUses = capture.Activity.ToolUses,
            DeniedToolNames = capture.Activity.DeniedToolNames,
            Outcome = capture.Activity.Outcome,
            TaskGist = BuildTaskGist(capture.UserMessage, capture.TaskGistMaxChars, redactor),
            // No scanner means nothing checked the text, so it must not be vouched for.
            TaskGistFlagged = scanner?.Scan(capture.UserMessage).IsInjection ?? true,
            InputTokens = capture.InputTokens,
            OutputTokens = capture.OutputTokens
        };

    /// <summary>The values the background write needs, snapshotted on the request thread.</summary>
    private sealed record PendingCapture(
        string AgentId,
        string ConversationId,
        int TurnNumber,
        string UserMessage,
        IReadOnlyList<string> SkillIds,
        TurnSkillActivity Activity,
        int InputTokens,
        int OutputTokens,
        DateTimeOffset CreatedAt,
        int TaskGistMaxChars);
}
