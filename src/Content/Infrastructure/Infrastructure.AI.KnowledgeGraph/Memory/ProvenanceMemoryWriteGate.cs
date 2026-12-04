using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Domain.AI.Governance;
using Domain.AI.KnowledgeGraph.Models;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.AI.KnowledgeGraph.Memory;

/// <summary>
/// Default <see cref="IMemoryWriteGate"/>: scans candidate facts for prompt injection, optionally
/// runs an intent ("Task Adherence") check, stamps conversation-memory provenance, and audits the
/// decision — all before a fact is persisted. Implements the "establish intent and provenance
/// before persistence" principle from Microsoft's <em>Guarding AI memory</em> guidance.
/// </summary>
/// <remarks>
/// <para>
/// Classification ladder, per <c>MemoryGuardConfig</c>:
/// <list type="bullet">
///   <item><description>Injection at or above the reject threshold → not persisted (only the rejection is audited).</description></item>
///   <item><description>Injection at or above the quarantine threshold → persisted but marked <see cref="MemoryTrust.Untrusted"/> (withheld from recall).</description></item>
///   <item><description>Otherwise, when the intent check is enabled and reports misalignment → quarantined.</description></item>
///   <item><description>Otherwise → persisted as <see cref="MemoryTrust.Trusted"/>.</description></item>
/// </list>
/// </para>
/// <para>
/// With no scanner that really inspects input — none registered, or the stand-in a host registers when
/// prompt-injection detection is off (<see cref="IPromptInjectionScanner.InspectsInput"/> is
/// <see langword="false"/>) — the gate runs in degraded mode: facts are still persisted as trusted, but the
/// decision and audit say <c>"unchecked"</c> rather than <c>"trusted"</c>, and a warning is logged at
/// construction, so an unchecked fact is never recorded as a checked one.
/// </para>
/// <para>
/// The deterministic injection scan is the always-on protection; the intent check is an opt-in seam.
/// No candidate content is ever written to logs or the audit chain — only the key, entity type, and
/// classification — so the audit trail cannot leak sensitive or attacker-controlled text.
/// </para>
/// </remarks>
public sealed class ProvenanceMemoryWriteGate : IMemoryWriteGate
{
    private const string AuditAgent = "knowledge_memory";
    private const string MemoryPipeline = "conversation_memory";
    private const string MemoryTask = "fact_extraction";

    private readonly IPromptInjectionScanner? _scanner;
    private readonly IMemoryIntentClassifier _intentClassifier;
    private readonly IProvenanceStamper _provenanceStamper;
    private readonly IOptionsMonitor<AppConfig> _config;
    private readonly IGovernanceAuditService? _audit;
    private readonly ILogger<ProvenanceMemoryWriteGate> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProvenanceMemoryWriteGate"/> class.
    /// </summary>
    /// <param name="provenanceStamper">Stamps conversation-memory provenance on persisted facts.</param>
    /// <param name="intentClassifier">The intent ("Task Adherence") check; a fail-open no-op by default.</param>
    /// <param name="config">Application configuration (memory guard thresholds, provenance toggle).</param>
    /// <param name="logger">Logger for gate decisions and degraded-mode warnings.</param>
    /// <param name="scanner">Deterministic prompt-injection scanner. When absent, or when it does not inspect
    /// input, the gate cannot classify injection and runs in degraded mode (see the class remarks).</param>
    /// <param name="audit">Tamper-evident governance audit chain. Falls back to structured logging when absent.</param>
    public ProvenanceMemoryWriteGate(
        IProvenanceStamper provenanceStamper,
        IMemoryIntentClassifier intentClassifier,
        IOptionsMonitor<AppConfig> config,
        ILogger<ProvenanceMemoryWriteGate> logger,
        IPromptInjectionScanner? scanner = null,
        IGovernanceAuditService? audit = null)
    {
        ArgumentNullException.ThrowIfNull(provenanceStamper);
        ArgumentNullException.ThrowIfNull(intentClassifier);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(logger);

        _provenanceStamper = provenanceStamper;
        _intentClassifier = intentClassifier;
        _config = config;
        _logger = logger;
        // A scanner that does not inspect input reports every input clean; its answer is not a check.
        _scanner = scanner is { InspectsInput: true } ? scanner : null;
        _audit = audit;

        if (_scanner is null)
        {
            _logger.LogWarning(
                "Memory write gate constructed without a prompt-injection scanner that inspects input; " +
                "injection classification is disabled and facts will be persisted as trusted but recorded " +
                "as unchecked. Register the governance layer and enable prompt-injection detection " +
                "(AppConfig:AI:Governance:EnablePromptInjectionDetection) to enable full protection.");
        }
    }

    /// <inheritdoc />
    public async Task<MemoryWriteDecision> EvaluateAsync(
        string key,
        string content,
        string entityType,
        CancellationToken cancellationToken = default)
    {
        // Snapshot config once so the guard thresholds and provenance toggle below are read from a
        // single consistent view, even if config reloads mid-evaluate.
        var config = _config.CurrentValue.AI;
        var guard = config.KnowledgeBridge.MemoryGuard;
        if (!guard.Enabled)
            return MemoryWriteDecision.Allow();

        var (outcome, classification) = _scanner is null
            ? (InjectionOutcome.Allow, "unchecked")
            : ClassifyInjection(_scanner.Scan(content ?? string.Empty), guard);

        // Reject: never persist content that trips the reject threshold; audit only the decision.
        if (outcome == InjectionOutcome.Reject)
        {
            Audit(key, entityType, persist: false, classification);
            return new MemoryWriteDecision
            {
                Persist = false,
                Trust = MemoryTrust.Untrusted,
                Reason = classification
            };
        }

        var quarantine = outcome == InjectionOutcome.Quarantine;

        // Optional intent ("Task Adherence") check — only when not already quarantined.
        if (!quarantine && guard.IntentCheckEnabled)
        {
            var intent = await _intentClassifier
                .ClassifyAsync(content ?? string.Empty, entityType, cancellationToken)
                .ConfigureAwait(false);

            if (!intent.Aligned)
            {
                quarantine = true;
                classification = $"quarantined: intent/{intent.Reason ?? "misaligned"}";
            }
        }

        var provenance = config.Rag.GraphRag.ProvenanceEnabled
            ? _provenanceStamper.CreateStamp(MemoryPipeline, MemoryTask)
            : null;

        Audit(key, entityType, persist: true, classification);

        return new MemoryWriteDecision
        {
            Persist = true,
            Trust = quarantine ? MemoryTrust.Untrusted : MemoryTrust.Trusted,
            Provenance = provenance,
            Reason = classification
        };
    }

    private enum InjectionOutcome { Allow, Quarantine, Reject }

    // Maps an injection scan to a write outcome + audit-safe classification string. Reject is the more
    // severe action and must never sit below the quarantine bar — a misconfiguration
    // (RejectThreshold < QuarantineThreshold) would otherwise silently drop facts that should be
    // quarantine-and-retained for forensics, so the reject bar is clamped up defensively.
    private static (InjectionOutcome Outcome, string Classification) ClassifyInjection(
        InjectionScanResult scan, MemoryGuardConfig guard)
    {
        if (!scan.IsInjection)
            return (InjectionOutcome.Allow, "trusted");

        var rejectThreshold = guard.RejectThreshold < guard.QuarantineThreshold
            ? guard.QuarantineThreshold
            : guard.RejectThreshold;

        if (scan.ThreatLevel >= rejectThreshold)
            return (InjectionOutcome.Reject, $"rejected: {scan.ThreatLevel}/{scan.InjectionType}");

        if (scan.ThreatLevel >= guard.QuarantineThreshold)
            return (InjectionOutcome.Quarantine, $"quarantined: injection/{scan.InjectionType}");

        return (InjectionOutcome.Allow, "trusted");
    }

    private void Audit(string key, string entityType, bool persist, string classification)
    {
        var decision = persist ? $"persist/{classification}" : classification;

        if (_audit is not null)
            _audit.Log(AuditAgent, $"memory_write:{entityType}:{key}", decision);
        else
            _logger.LogInformation(
                "Memory write {Decision} for key {Key} (type {EntityType})", decision, key, entityType);
    }
}
