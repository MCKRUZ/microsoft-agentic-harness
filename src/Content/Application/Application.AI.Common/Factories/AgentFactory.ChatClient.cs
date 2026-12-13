using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Compaction;
using Application.AI.Common.Interfaces.Routing;
using Application.AI.Common.Interfaces.Telemetry;
using Application.AI.Common.Models;
using Domain.AI.Agents;
using Domain.AI.Routing.Models;
using Domain.Common.Config.AI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Application.AI.Common.Factories;

// Chat-client half of AgentFactory: everything between "which provider is this agent on" and "here is
// an IChatClient wrapped in the harness middleware". The two provider-specific construction paths
// (IChatClient providers and Foundry Responses), the resilient-client substitution, the middleware
// pipeline both paths share, and the two decisions that pipeline needs — whether sensitive content may
// reach telemetry, and what scope prerequisite completions are tracked against.
//
// These sit apart from the primary partial because none of them decide *what* agent to build: every
// member here is handed an already-resolved provider and options, and is concerned only with the
// transport underneath. That is the line: a member that resolves its own provider belongs next door.
//
// Deliberately a plain comment, not an XML doc: the type's <summary> lives on the primary partial in
// AgentFactory.cs. A second class-level <summary> on the same type would be merged into one <member>
// entry, and which one tooling shows is compile-order dependent.
public partial class AgentFactory
{
    /// <summary>
    /// Builds an agent from an <see cref="IChatClient"/> provider (Azure OpenAI, OpenAI, AI
    /// Inference, Persistent Agents, Anthropic, Echo): uses the resilient client if it is given one, or
    /// otherwise the provider's own, wraps it in the harness middleware pipeline, and constructs a
    /// <see cref="ChatClientAgent"/>.
    /// </summary>
    /// <remarks>
    /// When <see cref="AgentExecutionContextFactory"/> stashed a resilient chat client in the
    /// context (only done when <c>ResilienceConfig.Enabled</c> is true AND the context resolved
    /// to the primary configured provider + default deployment), that client — which spans the
    /// configured provider fallback chain with per-provider Polly retry, circuit breaker, and
    /// timeout pipelines — replaces the raw per-provider client so live turns execute through
    /// the resilience pipelines. The consume side re-checks eligibility
    /// (<see cref="ResilientClientEligibility"/>) as defense in depth: PersistentAgents contexts
    /// keep their provisioned AgentId path, and per-context deployment/framework overrides keep
    /// their raw client even if a stash is present. Coverage note: only contexts built by
    /// <see cref="AgentExecutionContextFactory"/> (skill-built agents) ever carry a stash —
    /// callers constructing <see cref="AgentExecutionContext"/> manually (e.g. evaluation
    /// harnesses) and FoundryResponses agents do not route through the resilient client.
    /// </remarks>
    private async Task<AIAgent> CreateChatClientAgentAsync(
        AgentExecutionContext agentContext,
        IChatClient? resilientClient,
        AIAgentFrameworkClientType clientType,
        string deploymentOrAgentId,
        ChatClientAgentOptions agentOptions,
        TurnLimits limits,
        CancellationToken cancellationToken)
    {
        var chatClient = resilientClient
            ?? await _chatClientFactory.GetChatClientAsync(
                clientType, deploymentOrAgentId, cancellationToken);

        var middlewareEnabledChatClient = BuildMiddlewarePipeline(chatClient, agentContext, limits);

        return new ChatClientAgent(middlewareEnabledChatClient, agentOptions);
    }

    /// <summary>
    /// Returns the resilient chat client stashed in the execution context under
    /// <see cref="Interfaces.Resilience.IResilientChatClientProvider.AdditionalPropertiesKey"/>,
    /// or <see langword="null"/> when nothing is stashed (resilience disabled) or the context is
    /// not eligible for substitution — PersistentAgents (AgentId-bound), Echo, or a per-context
    /// framework/deployment override differing from the primary configured provider. Ineligible
    /// contexts always fall back to the raw per-provider client, even if a stash is present.
    /// </summary>
    private IChatClient? ResolveStashedResilientClient(
        AgentExecutionContext agentContext,
        AIAgentFrameworkClientType clientType,
        string? deploymentOrAgentId)
    {
        if (agentContext.AdditionalProperties?.TryGetValue(
                Interfaces.Resilience.IResilientChatClientProvider.AdditionalPropertiesKey,
                out var stashed) != true
            || stashed is not IChatClient resilientClient)
        {
            return null;
        }

        if (!ResilientClientEligibility.IsEligible(
                clientType, deploymentOrAgentId, _appConfig.CurrentValue.AI?.AgentFramework))
        {
            _logger.LogDebug(
                "Agent {AgentName} carries a stashed resilient client but resolved {ClientType}/{Deployment} is not eligible — using raw provider client",
                agentContext.Name, clientType, deploymentOrAgentId);
            return null;
        }

        _logger.LogInformation(
            "Agent {AgentName} using resilient chat client (provider fallback chain) instead of raw provider client",
            agentContext.Name);
        return resilientClient;
    }

    /// <summary>
    /// Builds a Foundry Responses agent (direct inference) via <see cref="IFoundryAgentProvider"/>,
    /// injecting the harness middleware pipeline through the provider's client-factory hook so the
    /// Foundry path retains the same OpenTelemetry, function-invocation, observability, prerequisite,
    /// and caching behaviour as the <see cref="IChatClient"/> providers.
    /// </summary>
    private async Task<AIAgent> CreateFoundryResponsesAgentAsync(
        AgentExecutionContext agentContext,
        string model,
        ChatClientAgentOptions agentOptions,
        TurnLimits limits,
        CancellationToken cancellationToken)
    {
        var provider = _serviceProvider.GetService<IFoundryAgentProvider>()
            ?? throw new InvalidOperationException(
                "ClientType 'FoundryResponses' requires an IFoundryAgentProvider, which is registered " +
                "only when AppConfig:AI:AIFoundry:ProjectEndpoint is configured. Set the Foundry project " +
                "endpoint and Entra credentials, or choose a different ClientType.");

        return await provider.CreateAgentAsync(
            model,
            agentOptions,
            clientFactory: inner => BuildMiddlewarePipeline(inner, agentContext, limits),
            cancellationToken);
    }

    /// <summary>
    /// Wraps an inner <see cref="IChatClient"/> in the harness middleware pipeline:
    /// turn token scope → function invocation → turn token ceiling → OpenTelemetry → observability → tool diagnostics →
    /// (optional) skill-prerequisite gating → offered-tools guard → distributed cache. OpenTelemetry sits below
    /// function invocation so <c>FunctionInvokingChatClient</c> can resolve its ActivitySource and
    /// emit execute_tool spans (see the ordering note on the builder below). Shared by every provider path,
    /// including the Foundry client-factory hook, so middleware behaviour is identical regardless of
    /// how the agent is constructed.
    /// </summary>
    private IChatClient BuildMiddlewarePipeline(
        IChatClient chatClient, AgentExecutionContext agentContext, TurnLimits limits)
    {
        // Gate prompt/completion/tool-argument capture behind the configured content-capture
        // policy (default off). Previously hardcoded true, which exported sensitive content to
        // every trace exporter in every deployment.
        var captureSensitive = ShouldEnableSensitiveData(
            _serviceProvider.GetService<IContentCapturePolicy>());

        var redactor = ResolveRedactorAndWarnIfMissing(agentContext);
        var traceWriter = ResolveStashedTraceWriter(agentContext);

        // Fail closed rather than fail warned. With no redactor registered, ToolPayloadRedactor
        // returns tool payloads untouched — a documented degraded mode that used to reach only an
        // in-process capture. Wiring the writer up makes the same mode write cleartext tool output
        // to a durable file, which is a different exposure class than memory and not one a loud log
        // line is an adequate answer to. Tracing is observability, so dropping it is the cheap side
        // of this trade; writing unredacted secrets to disk is not.
        if (traceWriter is not null && redactor is null)
        {
            _logger.LogWarning(
                "Execution tracing is enabled for agent {AgentName} but no ISecretRedactor is "
                + "registered — tracing is disabled for this agent rather than writing unredacted "
                + "tool output to disk. Register one (Infrastructure.AI's "
                + "AddInfrastructureAIDependencies does) to restore tracing.",
                agentContext.Name);
            traceWriter = null;
        }

        var chatClientBuilder = chatClient.AsBuilder()
            // Outermost, above the tool loop: opens this message's token total (or joins the parent's, for a helper
            // run inside another agent's tool), so every call the loop makes below adds to one total.
            .Use(inner => new Middleware.TurnTokenScopeMiddleware(inner))
            // OpenTelemetry MUST sit below UseFunctionInvocation: FunctionInvokingChatClient
            // resolves its ActivitySource via innerClient.GetService<ActivitySource>() (exposed
            // only by the OpenTelemetry chat client) and emits per-tool execute_tool spans solely
            // when that lookup succeeds. Composed above, the lookup returns null and no execute_tool
            // span is produced, starving the tool-effectiveness/usefulness/causal span processors
            // and their dashboard tiles.
            .UseFunctionInvocation(configure: c =>
            {
                c.AllowConcurrentInvocation = true;
                c.IncludeDetailedErrors = true;
                c.MaximumConsecutiveErrorsPerRequest = 3;
                c.MaximumIterationsPerRequest = limits.MaxToolRounds;
                c.TerminateOnUnknownCalls = true;
                // Answers "not available" to a call the guard below tagged as withheld, instead of running it.
                c.FunctionInvoker = Middleware.OfferedToolsGuardMiddleware.InvokeFunctionAsync;
            })
            // Directly under the tool loop, so it sees every model call: once this message has spent its token
            // ceiling, the next call goes out without function tools and the loop ends with an answer.
            .Use(inner => new Middleware.TurnTokenCeilingMiddleware(
                inner,
                limits.MaxTurnTokens,
                _loggerFactory.CreateLogger<Middleware.TurnTokenCeilingMiddleware>(),
                agentContext.Name))
            // Under the tool loop (only the ceiling, which changes no messages, sits between), so a scored turn that
            // fails partway still shows every call the model asked for and every result it was sent. It passes
            // everything on unchanged, including the service lookup above. It keeps the call objects themselves, so a
            // call the guard below marks informational (not run) is recorded with that mark, and a call it tags as
            // withheld is followed by the "not available" result the loop sends back.
            .Use(inner => new Middleware.ToolCallEvidenceObserver(inner))
            .UseOpenTelemetry(configure: c => c.EnableSensitiveData = captureSensitive)
            .Use(inner => new Middleware.ObservabilityMiddleware(
                inner,
                _loggerFactory.CreateLogger<Middleware.ObservabilityMiddleware>(),
                agentName: agentContext.Name))
            .Use(inner => new Middleware.ToolDiagnosticsMiddleware(
                inner,
                _loggerFactory.CreateLogger<Middleware.ToolDiagnosticsMiddleware>(),
                traceWriter: traceWriter,
                redactor: redactor));

        // Per-turn context compaction — only when enabled in config AND a compaction service is
        // registered. Summarizes conversation history before the model call once its estimated
        // token footprint exceeds the configured budget. Fail-open: a compaction problem forwards
        // the untrimmed history rather than breaking the turn.
        var compactionConfig = _appConfig.CurrentValue.AI?.ContextManagement?.Compaction;
        var compactionService = _serviceProvider.GetService<IContextCompactionService>();
        if (compactionConfig?.MiddlewareEnabled == true && compactionService is not null)
        {
            chatClientBuilder = chatClientBuilder.Use(inner =>
                new Middleware.ContextCompactionMiddleware(
                    inner,
                    compactionService,
                    agentContext.Name ?? "unknown",
                    compactionConfig.MiddlewareMaxContextTokens,
                    Domain.AI.Compaction.CompactionStrategy.Full,
                    _loggerFactory.CreateLogger<Middleware.ContextCompactionMiddleware>()));
        }

        // Cache-stats enrichment — only when a generation-stats client is registered (i.e. the
        // configured provider is the OpenRouter path with prompt caching enabled). For every other
        // provider the service is absent and this middleware is skipped entirely.
        var statsClient = _serviceProvider.GetService<IGenerationStatsClient>();
        if (statsClient is not null)
        {
            var pricing = _appConfig.CurrentValue.Observability.LlmPricing;
            var pricingByModel = pricing.Models.ToDictionary(
                m => m.Name, m => m, StringComparer.OrdinalIgnoreCase);

            chatClientBuilder = chatClientBuilder.Use(inner =>
                new Middleware.CacheStatsEnrichingChatClient(
                    inner, statsClient, agentContext.Name ?? "unknown",
                    pricingByModel, pricing.DefaultModel,
                    _loggerFactory.CreateLogger<Middleware.CacheStatsEnrichingChatClient>()));
        }

        // Wire prerequisite middleware when prerequisite metadata exists
        if (agentContext.AdditionalProperties?.TryGetValue(
                SkillPrerequisiteMap.AdditionalPropertiesKey, out var prereqObj) == true
            && prereqObj is SkillPrerequisiteMap prereqMap
            && prereqMap.HasAnyPrerequisites)
        {
            var conversationId = ResolvePrerequisiteScope(agentContext);

            chatClientBuilder = chatClientBuilder.Use(inner =>
                new Middleware.SkillPrerequisiteMiddleware(
                    inner, _completionTracker, prereqMap, conversationId,
                    _loggerFactory.CreateLogger<Middleware.SkillPrerequisiteMiddleware>()));
        }

        // Last before the cache, so it sees the tools that actually go to the model. The tool loop matches calls against
        // its own full tool list, so a call to a function the model was not offered on this call (withheld by unmet
        // prerequisites above) is tagged here and answered "not available" by the loop's invoker set above; when no
        // function was offered at all (the token ceiling, the loop's last round), every call is marked informational and
        // the loop ends.
        chatClientBuilder = chatClientBuilder.Use(inner => new Middleware.OfferedToolsGuardMiddleware(inner));

        // Every cached response expires (#901): the caching client sets no expiry of its own. And every cached response
        // belongs to the caller who wrote it: the caching client keys on the conversation alone, so without the scoping
        // two users, or two tenants, asking the same thing would share one entry. The real gate is per call: a call with
        // no signed-in caller ambient is not cached (see CallerScopedDistributedCache). The application layer always
        // registers the ambient scope; the null check only covers a composition that leaves it out.
        var ambientScope = _serviceProvider.GetService<IAmbientRequestScope>();
        if (ambientScope is not null)
        {
            chatClientBuilder = chatClientBuilder.UseDistributedCache(new Services.CallerScopedDistributedCache(
                new Services.ExpiringDistributedCache(_distributedCache, ChatResponseExpiry, TimeProvider.System),
                ambientScope,
                _loggerFactory.CreateLogger<Services.CallerScopedDistributedCache>()));
        }

        return chatClientBuilder.Build();
    }

    /// <summary>
    /// Returns the per-run <see cref="Interfaces.Traces.ITraceWriter"/> stashed in the execution
    /// context under <see cref="Interfaces.Traces.ITraceWriter.AdditionalPropertiesKey"/>, or
    /// <see langword="null"/> when no run is being traced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Read here rather than resolved from DI because the writer is deliberately not a container
    /// service: <see cref="Interfaces.Traces.IExecutionTraceStore.StartRunAsync"/> creates one per
    /// run, bound to that run's scope. The stash is the channel, matching
    /// <see cref="ResolveStashedResilientClient"/> and the skill prerequisite map.
    /// </para>
    /// <para>
    /// Before #505 nothing read this key while two producers wrote it —
    /// <see cref="AgentExecutionContextFactory"/> for production turns and
    /// <c>AgentEvaluationService</c> for meta-harness runs — so
    /// <see cref="Middleware.ToolDiagnosticsMiddleware"/>'s whole trace-writing branch was dead in
    /// every host and every evaluation run wrote a manifest with an empty <c>traces.jsonl</c>.
    /// Nothing failed, which is why it survived: an unread stash breaks no service graph and
    /// resolves perfectly well in a container that never contained it.
    /// </para>
    /// <para>
    /// A wrong-typed stash is ignored rather than thrown on. The dictionary is untyped, and a turn
    /// must not die because an unrelated producer wrote a bad value under this key — tracing is
    /// observability, never on the critical path.
    /// </para>
    /// </remarks>
    private Interfaces.Traces.ITraceWriter? ResolveStashedTraceWriter(AgentExecutionContext agentContext)
    {
        if (agentContext.AdditionalProperties?.TryGetValue(
                Interfaces.Traces.ITraceWriter.AdditionalPropertiesKey,
                out var stashed) != true)
        {
            return null;
        }

        if (stashed is Interfaces.Traces.ITraceWriter writer)
        {
            return writer;
        }

        _logger.LogWarning(
            "Agent {AgentName} carries a value under the trace-writer key that is not an "
            + "ITraceWriter ({ActualType}) — tool results for this run will not be traced.",
            agentContext.Name,
            stashed?.GetType().Name ?? "null");
        return null;
    }

    /// <summary>
    /// Resolves the registered <see cref="ISecretRedactor"/> for wiring into
    /// <see cref="Middleware.ToolDiagnosticsMiddleware"/>, warning loudly when none is registered.
    /// </summary>
    /// <remarks>
    /// Optional by design (a template consumer may not register Infrastructure.AI's redactor), but a
    /// missing registration means every tool argument and result that middleware captures reaches
    /// the observability store unscrubbed — the exact failure mode a null redactor here silently
    /// produced before this logging was added. Log loudly rather than degrade silently.
    /// </remarks>
    private ISecretRedactor? ResolveRedactorAndWarnIfMissing(AgentExecutionContext agentContext)
    {
        var redactor = _serviceProvider.GetService<ISecretRedactor>();
        if (redactor is null)
        {
            _logger.LogWarning(
                "No ISecretRedactor is registered — tool arguments and results captured for agent " +
                "{AgentName} will reach the observability store unredacted. Register one " +
                "(Infrastructure.AI's AddInfrastructureAIDependencies does).",
                agentContext.Name);
        }

        return redactor;
    }

    /// <summary>
    /// Computes whether the OpenTelemetry chat/agent instrumentation may attach sensitive GenAI
    /// content — prompts, completions, and tool-call arguments/results — to spans. Returns
    /// <see langword="true"/> only when the configured <see cref="IContentCapturePolicy"/> permits
    /// at least one such capture; defaults to <see langword="false"/> (the secure default) when no
    /// policy is registered.
    /// </summary>
    /// <param name="policy">
    /// The content-capture policy resolved from configuration, or <see langword="null"/> when the
    /// content-capture pipeline is not wired into the container.
    /// </param>
    /// <returns>
    /// <see langword="true"/> to enable OpenTelemetry sensitive-data capture; otherwise
    /// <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The single OTel <c>EnableSensitiveData</c> boolean cannot express the policy's finer-grained
    /// per-attribute toggles (prompt vs. output vs. tool arguments vs. tool result). It is therefore
    /// driven by the "is any sensitive capture enabled" decision. Enforcing each attribute
    /// independently would require a dedicated GenAI span processor that strips the disallowed
    /// attributes after the built-in instrumentation writes them — tracked as a follow-up.
    /// </remarks>
    internal static bool ShouldEnableSensitiveData(IContentCapturePolicy? policy)
        => policy is not null
           && (policy.ShouldCapturePromptContent()
               || policy.ShouldCaptureOutputContent()
               || policy.ShouldCaptureToolCallArguments()
               || policy.ShouldCaptureToolCallResult());

    /// <summary>
    /// Resolves the conversation scope used to key per-conversation skill-completion tracking
    /// for the prerequisite middleware.
    /// </summary>
    /// <param name="agentContext">The execution context whose additional properties carry the scope.</param>
    /// <returns>The non-empty conversation identifier supplied by the caller.</returns>
    /// <remarks>
    /// The prerequisite middleware records skill completions against this scope. The scope MUST be a
    /// stable conversation identifier supplied by the caller via
    /// <see cref="AgentExecutionContext.AdditionalProperties"/>[<see cref="ConversationIdPropertyKey"/>].
    /// A synthetic per-build identifier is deliberately NOT generated here: it would silently reset
    /// unlock state every time the cached agent is rebuilt (e.g. on sliding-expiration eviction) and
    /// would leak tracker entries keyed by throwaway identifiers that no eviction path can ever clear.
    /// Missing wiring is therefore treated as a construction-time error and surfaced loudly, unlike
    /// this factory's other optional collaborators (e.g. <see cref="ResolveRedactorAndWarnIfMissing"/>):
    /// those degrade safely to a documented no-op when absent, so warning and continuing is the
    /// correct response. There is no equivalent safe degraded mode for a missing conversation scope
    /// — every candidate default actively corrupts unlock state rather than merely omitting an
    /// enhancement — so throwing is what this specific gap requires, not a house-wide "reject every
    /// misconfiguration" convention.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Thrown when no non-empty conversation scope is present in the context's additional properties.
    /// </exception>
    private static string ResolvePrerequisiteScope(AgentExecutionContext agentContext)
    {
        if (agentContext.AdditionalProperties is not null
            && agentContext.AdditionalProperties.TryGetValue(ConversationIdPropertyKey, out var convId)
            && convId?.ToString() is { Length: > 0 } scope
            && !string.IsNullOrWhiteSpace(scope))
        {
            return scope;
        }

        throw new InvalidOperationException(
            $"Agent '{agentContext.Name}' declares skill prerequisites but no conversation scope was " +
            $"supplied in AgentExecutionContext.AdditionalProperties[\"{ConversationIdPropertyKey}\"]. " +
            "The caller that builds the agent must flow the real conversation identifier in under that " +
            "key (e.g. via SkillAgentOptions.AdditionalProperties) so that prerequisite completion state " +
            "is scoped to the conversation and can be cleared when the conversation is evicted. A " +
            "synthetic identifier is not generated here because it would silently reset unlocked skills " +
            "whenever the cached agent is rebuilt and leak unclearable tracker entries.");
    }
}
