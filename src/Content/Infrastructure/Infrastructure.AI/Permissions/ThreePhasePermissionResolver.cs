using System.Diagnostics;
using Application.AI.Common.Interfaces.Agent;
using Application.AI.Common.Interfaces.Permissions;
using Domain.AI.Permissions;
using Domain.AI.Telemetry.Conventions;
using Domain.Common.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.Permissions;

/// <summary>
/// Implements the 3-phase tool permission resolution algorithm.
/// </summary>
/// <remarks>
/// <para>Resolution phases:</para>
/// <list type="number">
///   <item><description><strong>Phase 0 (Rate Limit)</strong>: Check denial tracker for auto-deny before any rule evaluation.</description></item>
///   <item><description><strong>Phase 1 (Deny/Safety)</strong>: Check safety gates, then find the first matching Deny rule. A gate asks a human, so it outranks every grant, but it never softens a refusal: a matching Deny rule, or a winning baseline Deny, still denies.</description></item>
///   <item><description><strong>Phase 1.5 (Authoritative baseline)</strong>: Arbitrate the rules flagged <see cref="ToolPermissionRule.IsAuthoritativeBaseline"/> by specificity, then restrictiveness, capped by any grant boundary among them.</description></item>
///   <item><description><strong>Phase 2 (Ask)</strong>: Find the first matching Ask rule. If bypass-immune, return Ask regardless.</description></item>
///   <item><description><strong>Phase 3 (Allow)</strong>: Find the first matching Allow rule. If no match, default to Ask.</description></item>
/// </list>
/// <para>Rules are sorted by <see cref="ToolPermissionRule.Priority"/> ascending before evaluation.</para>
/// <para>
/// <strong>Operation-scoped rules match the call's <see cref="ToolCallOperation"/>.</strong> A rule naming an
/// operation pattern applies only to a call that carries an operation matching it; a call with no
/// operation (a capability gate, a single-purpose tool, most MCP tools) matches no such rule. A call whose operation governance
/// could not read matches every restrictive operation-scoped rule and no Allow, because the tool's own
/// binding may still read a real operation from it. The same distinction governs parameters: a call whose
/// parameters could not be read is asked about, as if a safety gate had fired, since they may name a
/// protected path once the tool binds them.
/// </para>
/// <para>
/// Authoritative baselines are resolved <em>only</em> in phase 1.5 — the phase-ordered scans skip them.
/// That separation is what lets a rule provider close its own allowlist: it can emit per-name baseline
/// grants alongside a catch-all baseline Deny, and the specificity arbitration in phase 1.5 gives the
/// grants precedence while any name they do not cover falls to the Deny. Were baselines also visible to
/// the phase-ordered scans, the catch-all Deny would match in phase 1b and deny the granted names too.
/// </para>
/// <para>
/// Specificity alone is not enough to close an allowlist against <em>other</em> providers, because a peer
/// provider's exact-name baseline is more specific than the catch-all and would outrank it. A provider
/// that is expressing an authorisation boundary rather than a default therefore declares
/// <see cref="PermissionBaselineTier.GrantBoundary"/> on its rules, and phase 1.5 caps the outcome at
/// what that boundary permits. See <see cref="FindFirstAuthoritativeBaseline"/>.
/// </para>
/// </remarks>
public sealed class ThreePhasePermissionResolver : IToolPermissionService
{
    private readonly IEnumerable<IPermissionRuleProvider> _ruleProviders;
    private readonly ISafetyGateRegistry _safetyGateRegistry;
    private readonly IPatternMatcher _patternMatcher;
    private readonly IDenialTracker _denialTracker;
    private readonly IOptionsMonitor<AppConfig> _options;
    private readonly ILogger<ThreePhasePermissionResolver> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThreePhasePermissionResolver"/> class.
    /// </summary>
    /// <param name="ruleProviders">All registered rule providers, aggregated for resolution.</param>
    /// <param name="safetyGateRegistry">Registry of bypass-immune safety gates.</param>
    /// <param name="patternMatcher">Pattern matcher for tool name and operation matching.</param>
    /// <param name="denialTracker">Tracks repeated denials for rate-limiting auto-deny.</param>
    /// <param name="options">Configuration monitor providing the denial rate limit threshold.</param>
    /// <param name="logger">Logger for permission resolution tracing.</param>
    public ThreePhasePermissionResolver(
        IEnumerable<IPermissionRuleProvider> ruleProviders,
        ISafetyGateRegistry safetyGateRegistry,
        IPatternMatcher patternMatcher,
        IDenialTracker denialTracker,
        IOptionsMonitor<AppConfig> options,
        ILogger<ThreePhasePermissionResolver> logger)
    {
        _ruleProviders = ruleProviders;
        _safetyGateRegistry = safetyGateRegistry;
        _patternMatcher = patternMatcher;
        _denialTracker = denialTracker;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask<PermissionDecision> ResolvePermissionAsync(
        string agentId,
        string toolName,
        ToolCallOperation? call = null,
        CancellationToken cancellationToken = default)
    {
        var decision = await DecideAsync(agentId, toolName, call, cancellationToken);
        LogDecision(agentId, toolName, decision);
        return decision;
    }

    private async ValueTask<PermissionDecision> DecideAsync(
        string agentId,
        string toolName,
        ToolCallOperation? call,
        CancellationToken cancellationToken)
    {
        // Phase 0: Rate-limit check — auto-deny tools that have been denied too many times
        if (_denialTracker.IsRateLimited(agentId, toolName, call?.Name))
        {
            var threshold = _options.CurrentValue.AI.Permissions.DenialRateLimitThreshold;
            return PermissionDecision.Deny(
                $"Tool '{toolName}' has been denied {threshold} times. Auto-denied by rate limiter.");
        }

        // Phase 1a: Safety gates (bypass-immune). A gate asks a human, which beats every grant but must
        // not soften a refusal: its verdict is held until the Deny rules and baselines have been checked.
        var safetyGateDecision = CheckSafetyGates(toolName, call);

        var allRules = await CollectRulesAsync(agentId, cancellationToken);
        var sortedRules = allRules.OrderBy(r => r.Priority).ToList();

        // Phase 1b: Deny rules
        var denyRule = FindFirstMatchingRule(sortedRules, toolName, call, PermissionBehaviorType.Deny);
        if (denyRule is not null)
        {
            return PermissionDecision.Deny(
                $"Denied by rule from {denyRule.Source} (pattern: '{denyRule.ToolPattern}').",
                denyRule);
        }

        // Phase 1.5: Authoritative baseline (a plugin's AutonomyLevel scoped to its own tools, or an
        // operator's AI:Permissions:Rules entry). Runs after Deny so a bypass-immune DeniedTools rule still
        // wins, but before Ask/Allow phase ordering so an operator-set baseline takes precedence over the
        // generic tier/default rules in BOTH directions (Allow can loosen, Ask or Deny can tighten). A
        // baseline Deny also beats a safety gate; any other baseline yields to one. Tier rules never set
        // this flag.
        var baselineRule = FindFirstAuthoritativeBaseline(sortedRules, toolName, call);
        if (baselineRule is { Behavior: PermissionBehaviorType.Deny })
            return BaselineDecision(baselineRule);

        if (safetyGateDecision is not null)
            return safetyGateDecision;

        if (baselineRule is not null)
            return BaselineDecision(baselineRule);

        return DecideByPhaseOrder(sortedRules, toolName, call);
    }

    private PermissionDecision? CheckSafetyGates(string toolName, ToolCallOperation? call)
    {
        if (call is { AreParametersUnreadable: true })
        {
            return PermissionDecision.Ask(
                "Safety gate triggered: the call's parameters could not be read, so a protected path cannot be ruled out.");
        }

        var triggeredGate = _safetyGateRegistry.CheckSafetyGate(toolName, call?.Parameters);
        return triggeredGate is null
            ? null
            : PermissionDecision.Ask(
                $"Safety gate triggered: {triggeredGate.Description} (path pattern: '{triggeredGate.PathPattern}')");
    }

    private static PermissionDecision BaselineDecision(ToolPermissionRule baselineRule) =>
        new(
            baselineRule.Behavior,
            $"Authoritative baseline from {baselineRule.Source} (pattern: '{baselineRule.ToolPattern}').",
            baselineRule,
            baselineRule.Source);

    private PermissionDecision DecideByPhaseOrder(
        IReadOnlyList<ToolPermissionRule> sortedRules,
        string toolName,
        ToolCallOperation? call)
    {
        // Phase 2: Ask rules
        var askRule = FindFirstMatchingRule(sortedRules, toolName, call, PermissionBehaviorType.Ask);
        if (askRule is not null)
        {
            return PermissionDecision.Ask(
                $"Confirmation required by rule from {askRule.Source} (pattern: '{askRule.ToolPattern}').",
                askRule);
        }

        // Phase 3: Allow rules
        var allowRule = FindFirstMatchingRule(sortedRules, toolName, call, PermissionBehaviorType.Allow);
        if (allowRule is not null)
        {
            return PermissionDecision.Allow(
                $"Allowed by rule from {allowRule.Source} (pattern: '{allowRule.ToolPattern}').",
                allowRule);
        }

        // No matching rule: default to Ask
        return PermissionDecision.Ask($"No matching permission rule for tool '{toolName}'. Defaulting to Ask.");
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsToolAllowedAsync(
        string agentId,
        string toolName,
        CancellationToken cancellationToken)
    {
        var decision = await ResolvePermissionAsync(agentId, toolName, cancellationToken: cancellationToken);
        return decision.Behavior == PermissionBehaviorType.Allow;
    }

    private async Task<IReadOnlyList<ToolPermissionRule>> CollectRulesAsync(
        string agentId,
        CancellationToken cancellationToken)
    {
        var allRules = new List<ToolPermissionRule>();

        foreach (var provider in _ruleProviders)
        {
            var rules = await provider.GetRulesAsync(agentId, cancellationToken);

            foreach (var rule in rules)
                allRules.Add(EnforceGrantBoundaryOwnership(rule));
        }

        return allRules;
    }

    /// <summary>
    /// Demotes a <see cref="PermissionBaselineTier.GrantBoundary"/> claim from any source other than
    /// the capability envelope, so a provider cannot award itself boundary authority.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The grant boundary is the edge of a <em>per-caller authorization</em>, not a posture a provider
    /// may assert about itself. Boundary rules are arbitrated among themselves by specificity, so a
    /// provider that both claimed the tier and named a tool exactly would outrank the envelope's
    /// closing <c>"*"</c> deny and widen the caller's grant to a tool the host never issued — the same
    /// defect that reached this codebase twice already, one tier up.
    /// </para>
    /// <para>
    /// This is a guard, not arbitration: the ranking logic in <c>Outranks</c> stays free of provider
    /// identity, and the single place that knows who may declare a boundary is here, at the point the
    /// claim enters the system. Demote and log rather than throw — a misconfigured extension provider
    /// should lose its unearned authority, not take down every tool call in the host. This matches how
    /// <c>ReservedPlanCapabilityFilter</c> treats an illegitimate claim from a runtime source.
    /// </para>
    /// <para>
    /// Not reachable from any provider in this repository — all four registered providers are correct.
    /// It exists because adding a rule provider is a documented extension point, and a consumer's fifth
    /// provider is exactly where this stops being true.
    /// </para>
    /// </remarks>
    /// <param name="rule">The rule as emitted by its provider.</param>
    /// <returns>
    /// The rule unchanged, or a copy demoted to <see cref="PermissionBaselineTier.Default"/> when it
    /// claimed a grant boundary it is not entitled to.
    /// </returns>
    private ToolPermissionRule EnforceGrantBoundaryOwnership(ToolPermissionRule rule)
    {
        if (rule.BaselineTier != PermissionBaselineTier.GrantBoundary
            || rule.Source == PermissionRuleSource.CapabilityEnvelope)
        {
            return rule;
        }

        _logger.LogError(
            "Provider source {Source} declared PermissionBaselineTier.GrantBoundary on pattern " +
            "'{ToolPattern}'. Only the capability envelope may declare a grant boundary; demoting to " +
            "Default so it cannot widen a caller's envelope.",
            rule.Source,
            rule.ToolPattern);

        return rule with { BaselineTier = PermissionBaselineTier.Default };
    }

    /// <summary>
    /// Finds the first rule matching the tool, operation, and <paramref name="behavior"/> in priority
    /// order, for the phase-ordered scans (Deny, then Ask, then Allow).
    /// </summary>
    /// <remarks>
    /// Authoritative-baseline rules are deliberately excluded: they are arbitrated as a set in phase 1.5
    /// by <see cref="FindFirstAuthoritativeBaseline"/>, which weighs specificity against restrictiveness.
    /// Letting them also participate here would let phase ordering pre-empt that arbitration — a
    /// catch-all baseline Deny would match in phase 1b and kill the specific baseline Allows that are
    /// supposed to outrank it. Excluding them costs nothing in the other two phases: any baseline that
    /// matches has already caused phase 1.5 to return, so phases 2 and 3 never see a matching one.
    /// </remarks>
    private ToolPermissionRule? FindFirstMatchingRule(
        IReadOnlyList<ToolPermissionRule> rules,
        string toolName,
        ToolCallOperation? call,
        PermissionBehaviorType behavior)
    {
        foreach (var rule in rules)
        {
            if (rule.IsAuthoritativeBaseline)
                continue;

            if (rule.Behavior != behavior)
                continue;

            if (!Matches(rule, toolName, call))
                continue;

            return rule;
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="rule"/> applies to this tool name and call. A rule that names an operation
    /// pattern applies only to a call carrying a matching operation, or, when the rule is restrictive, to a
    /// call whose operation could not be read.
    /// </summary>
    private bool Matches(ToolPermissionRule rule, string toolName, ToolCallOperation? call)
    {
        if (!_patternMatcher.IsMatch(rule.ToolPattern, toolName))
            return false;

        if (rule.OperationPattern is null)
            return true;

        if (call is { IsNameUnreadable: true })
            return rule.Behavior != PermissionBehaviorType.Allow;

        return call?.Name is { } operation && OperationMatches(rule.OperationPattern, operation);
    }

    /// <summary>
    /// Whether an operation-scoped rule names this operation. Matched as written, and again after both
    /// sides are lower-cased with the invariant culture: tools such as <c>FileSystemTool</c> dispatch on
    /// <c>operation.ToLowerInvariant()</c>, which folds characters that an ordinal case-insensitive
    /// comparison keeps apart (the Kelvin sign lower-cases to a plain <c>k</c>, for one). Without the
    /// second test, an operation spelled to slip past the comparison could still run as the operation the
    /// rule forbids. No shipped tool has an operation this affects today; a consumer's tool may.
    /// </summary>
    private bool OperationMatches(string pattern, string operation) =>
        _patternMatcher.IsMatch(pattern, operation)
        || _patternMatcher.IsMatch(pattern.ToLowerInvariant(), operation.ToLowerInvariant());

    /// <summary>
    /// Selects the governing rule flagged <see cref="ToolPermissionRule.IsAuthoritativeBaseline"/>
    /// among all that match the tool name and operation. Returns null when none matches (the
    /// overwhelmingly common case).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Grant boundaries cap the result.</b> Baselines are arbitrated twice: once across every matching
    /// baseline, and once across only those declaring
    /// <see cref="PermissionBaselineTier.GrantBoundary"/>. The more restrictive of the two governs. A
    /// boundary is the outer edge of what a caller was authorised to do at all — a capability envelope's
    /// grant for one bundle run — so no ordinary baseline from any other provider may resolve past it,
    /// however specifically it names the tool. Tightening still works in both directions: a
    /// <see cref="PermissionBaselineTier.Default"/> baseline that is <em>stricter</em> than the boundary
    /// wins, because the boundary is a ceiling on authority and not a floor.
    /// </para>
    /// <para>
    /// This is why the tier lives on the rule rather than being inferred from
    /// <see cref="ToolPermissionRule.Source"/>. Without it, a plugin declaring
    /// <c>AutonomyLevel: Autonomous</c> emits an exact-name baseline Allow which — being more specific
    /// than the envelope's catch-all <c>"*"</c> Deny — silently widened the envelope to a tool the host
    /// never granted. Ranking on a declared property keeps the resolver from having to know which
    /// providers are privileged, and keeps that knowledge with the provider that is making the claim.
    /// </para>
    /// <para>
    /// Within a single tier, arbitration is <b>specificity first, restrictiveness second</b>:
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///   The baseline whose pattern selects most narrowly wins outright (see
    ///   <see cref="IPatternMatcher.Specificity"/>). This is what lets a provider express "deny anything
    ///   I did not name" as a catch-all baseline alongside per-name grants: the grants are written for
    ///   one exact name and therefore outrank the catch-all, while a name no grant covers falls through
    ///   to it. Without specificity ordering the catch-all Deny — being the most restrictive rule in the
    ///   set — would swallow every grant. Between rules on equally specific tool patterns, the one naming
    ///   an operation outranks the one naming the whole tool, so "deny <c>file_system</c>, but allow its
    ///   reads" means what it says.
    ///   </description></item>
    ///   <item><description>
    ///   Among equally specific baselines the <b>most restrictive</b> behavior wins — Deny &gt; Ask &gt;
    ///   Allow — so two plugins declaring the same tool name with opposite autonomy levels resolve to the
    ///   stricter one and never to whichever happened to load first.
    ///   </description></item>
    ///   <item><description>
    ///   Ties fall back to the lowest <see cref="ToolPermissionRule.Priority"/>.
    ///   </description></item>
    /// </list>
    /// <para>
    /// Specificity ranks above restrictiveness rather than below it because a broad pattern is a
    /// <em>default</em> and a narrow one is a <em>decision</em> about a specific name: an operator who
    /// names a tool explicitly has said something more deliberate than whoever wrote the fallback, in
    /// either direction. Restrictiveness still governs the case the operator cannot disambiguate —
    /// two equally specific claims on the same name.
    /// </para>
    /// </remarks>
    private ToolPermissionRule? FindFirstAuthoritativeBaseline(
        IReadOnlyList<ToolPermissionRule> rules,
        string toolName,
        ToolCallOperation? call)
    {
        ToolPermissionRule? best = null;
        ToolPermissionRule? boundary = null;

        foreach (var rule in rules)
        {
            if (!rule.IsAuthoritativeBaseline)
                continue;

            if (!Matches(rule, toolName, call))
                continue;

            if (best is null || Outranks(rule, best))
                best = rule;

            if (rule.BaselineTier != PermissionBaselineTier.GrantBoundary)
                continue;

            if (boundary is null || Outranks(rule, boundary))
                boundary = rule;
        }

        // No boundary in play (every deployment without a capability envelope) leaves `best` untouched,
        // so this is a pure no-op off the bundle path.
        return MoreRestrictive(best, boundary);
    }

    /// <summary>
    /// The stricter of two candidate rules by <see cref="RestrictivenessRank"/>, treating a null as
    /// "no opinion". Ties keep <paramref name="governing"/> so the normally-arbitrated winner — the one
    /// carrying the specificity decision and its rule attribution — survives whenever the boundary agrees
    /// with it.
    /// </summary>
    private static ToolPermissionRule? MoreRestrictive(
        ToolPermissionRule? governing,
        ToolPermissionRule? boundary)
    {
        if (governing is null)
            return boundary;

        if (boundary is null)
            return governing;

        return RestrictivenessRank(boundary.Behavior) < RestrictivenessRank(governing.Behavior)
            ? boundary
            : governing;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> should govern instead of <paramref name="incumbent"/>:
    /// a strictly more specific tool pattern wins; failing that a strictly more specific operation pattern
    /// wins; failing that a strictly more restrictive behavior wins (Deny &gt; Ask &gt; Allow); failing that
    /// the lower (earlier) priority wins.
    /// </summary>
    /// <remarks>
    /// Operation specificity ranks below tool specificity, so it only decides between rules on the same
    /// tool pattern and can never let an operation rule on <c>*</c> outrank an exact-name rule. A rule
    /// naming no operation is the least specific of all. The capability envelope's grant boundary still
    /// caps whatever wins here (see <see cref="FindFirstAuthoritativeBaseline"/>), so an operation-scoped
    /// Allow cannot reach past a caller's envelope.
    /// </remarks>
    private bool Outranks(ToolPermissionRule candidate, ToolPermissionRule incumbent)
    {
        var candidateSpecificity = _patternMatcher.Specificity(candidate.ToolPattern);
        var incumbentSpecificity = _patternMatcher.Specificity(incumbent.ToolPattern);

        if (candidateSpecificity != incumbentSpecificity)
            return candidateSpecificity > incumbentSpecificity;

        var candidateOperationSpecificity = OperationSpecificity(candidate);
        var incumbentOperationSpecificity = OperationSpecificity(incumbent);

        if (candidateOperationSpecificity != incumbentOperationSpecificity)
            return candidateOperationSpecificity > incumbentOperationSpecificity;

        var candidateRank = RestrictivenessRank(candidate.Behavior);
        var incumbentRank = RestrictivenessRank(incumbent.Behavior);

        if (candidateRank != incumbentRank)
            return candidateRank < incumbentRank;

        return candidate.Priority < incumbent.Priority;
    }

    private int OperationSpecificity(ToolPermissionRule rule) =>
        rule.OperationPattern is null || rule.OperationPattern.All(c => c == '*')
            ? -1
            : _patternMatcher.Specificity(rule.OperationPattern);

    private static int RestrictivenessRank(PermissionBehaviorType behavior) => behavior switch
    {
        PermissionBehaviorType.Deny => 0,
        PermissionBehaviorType.Ask => 1,
        _ => 2
    };

    private void LogDecision(string agentId, string toolName, PermissionDecision decision)
    {
        _logger.LogDebug(
            "Permission resolved for agent {AgentId}, tool {ToolName}: {Decision} - {Reason}",
            agentId, toolName, decision.Behavior, decision.Reason);

        Activity.Current?.SetTag(PermissionConventions.ToolName, toolName);
        Activity.Current?.SetTag(PermissionConventions.Decision, decision.Behavior.ToString());

        if (decision.Source is not null)
            Activity.Current?.SetTag(PermissionConventions.RuleSource, decision.Source.ToString());
    }
}
