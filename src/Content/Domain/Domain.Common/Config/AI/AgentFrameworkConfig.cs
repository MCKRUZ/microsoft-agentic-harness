namespace Domain.Common.Config.AI;

/// <summary>
/// Configuration for the AI agent framework provider and default deployment settings.
/// Bound from <c>AppConfig:AI:AgentFramework</c> in appsettings.json.
/// </summary>
public class AgentFrameworkConfig
{
    /// <summary>
    /// Gets or sets the provider endpoint URL.
    /// For Azure OpenAI: <c>https://your-resource.openai.azure.com/</c>. The client calls the resource's
    /// GA <c>/openai/v1/</c> route and sends the API key as <c>Authorization: Bearer</c> (not the legacy
    /// <c>api-key</c> header), with the deployment name as the model and no <c>api-version</c>. A gateway in
    /// front of the resource (API Management, a proxy) must therefore serve <c>/openai/v1/</c> and accept a
    /// bearer key; one that only exposes the legacy <c>/openai/deployments/{name}/</c> routes or reads the
    /// <c>api-key</c> header will return 404 or 401. The endpoint must be https (loopback http is allowed
    /// for local stubs) with no credentials, query string or fragment.
    /// For Claude on Azure Foundry (<c>Anthropic</c>): the Foundry resource address, under the same rules. A
    /// call to any other address fails without sending the key. Redirects are not followed, so this must be
    /// the final address.
    /// For OpenAI: leave empty (uses default endpoint).
    /// Store in User Secrets or Key Vault — never in appsettings.json.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// Gets or sets the API key for the provider.
    /// Store in User Secrets or Key Vault — never in appsettings.json.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Gets or sets the default deployment/model name used when no override is specified.
    /// </summary>
    public string DefaultDeployment { get; set; } = "default";

    /// <summary>
    /// Gets or sets the authoritative list of deployment/model names a caller may request
    /// as a per-conversation override. When empty, consumers should treat
    /// <c>[<see cref="DefaultDeployment"/>]</c> as the single available option.
    /// </summary>
    public List<string> AvailableDeployments { get; set; } = [];

    /// <summary>
    /// Gets or sets the default AI framework client type.
    /// Determines which provider is used when no override is specified per-skill or per-agent.
    /// </summary>
    public AIAgentFrameworkClientType ClientType { get; set; } = AIAgentFrameworkClientType.AzureOpenAI;

    /// <summary>
    /// Gets or sets the most tokens one turn may spend: the model calls an agent makes while answering one message,
    /// including the calls of any helper agent it runs through a tool. Enforced twice: before the turn, against an
    /// estimate, and while it runs, against the real usage.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to 200,000 tokens — a conservative ceiling that accommodates multi-step
    /// tool-call chains on large-context models while still guarding against runaway loops.
    /// Tune per deployment via <c>AppConfig:AI:AgentFramework:DefaultTokenBudget</c>; must be positive.
    /// </para>
    /// <para>
    /// <strong>Before the turn:</strong> seeds the request-scoped <c>ITokenBudgetTracker</c>. A pre-flight check rejects
    /// any token-consuming request whose estimated cost exceeds the remaining budget; actual usage is decremented
    /// after the turn.
    /// </para>
    /// <para>
    /// <strong>While the turn runs:</strong> each model call's reported input plus output tokens are added up for the
    /// message. Once the total reaches this budget, the next call is sent without its tools, so the agent gives its
    /// final answer with the work done so far, the same way it does at <see cref="MaxToolRoundsPerRequest"/>. The
    /// agent is told this number in its system prompt. The check runs between calls, so a turn can go over by the call
    /// that crosses the budget plus the final answer. Every round re-sends the conversation, so a long tool session
    /// on a large context reaches the budget sooner than its replies alone suggest. Each time it binds, the chat
    /// pipeline logs a warning and counts <c>agent.tokens.turn_ceiling_reached</c>.
    /// </para>
    /// </remarks>
    public int DefaultTokenBudget { get; set; } = 200_000;

    /// <summary>
    /// Gets or sets the conversation-lifetime token budget — the cumulative input+output token ceiling
    /// across <em>all</em> turns of a single conversation. When a conversation reaches this ceiling, the
    /// next turn is refused gracefully (the loop breaks / the live turn is declined with a message)
    /// rather than throwing. Distinct from <see cref="DefaultTokenBudget"/>, which is checked before a single turn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to 1,000,000 tokens — roughly 50–100 exchanges once each turn's resent history is counted,
    /// which is a long support or voice session rather than a limit an ordinary conversation reaches. It is
    /// a runaway guard, not a business rule: work that loops or is never closed stops at a bounded cost
    /// instead of billing indefinitely.
    /// </para>
    /// <para>
    /// <strong>The default has to be positive.</strong> A durable conversation outlives any single run, so
    /// the per-run caps (<c>maxTurns</c> and the seed-message cap) deliberately do not bound it — this
    /// budget is the only thing that does, and the Execution API contract says so. Set it to <c>0</c> to
    /// disable, and that is what <em>unbounded</em> means: nothing else is watching.
    /// </para>
    /// <para>
    /// <strong>Applies per budget key, of which there are two kinds.</strong> Conversational turns key by
    /// conversation, and an exhausted conversation declines further turns gracefully with an explanatory
    /// message — no model call, no error. Plan execution keys by plan run instead, and an exhausted run
    /// fails the step as a policy denial. Same ceiling, two units and two failure shapes.
    /// </para>
    /// <para>
    /// Enforced by <c>IConversationBudgetTracker</c> between turns, never mid-turn — a turn already in
    /// flight always finishes, and its own cost is bounded by <see cref="DefaultTokenBudget"/> and
    /// <see cref="MaxToolRoundsPerRequest"/>.
    /// </para>
    /// </remarks>
    public int ConversationTokenBudget { get; set; } = 1_000_000;

    /// <summary>
    /// Gets or sets how many rounds of tool calls an agent may make while answering one message. Each
    /// round is one model call that asks for tools, then the tools' results sent back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to 40, the default of Microsoft.Extensions.AI's function-invoking client. On the last round
    /// that client removes the tools and asks for a final answer, so an agent that reaches the limit still
    /// replies; it replies with whatever it has done so far. The agent is told this number in its system
    /// prompt, so it can plan its work to fit.
    /// </para>
    /// <para>
    /// This is a runaway guard. Inside one turn, the model calls are bounded by this limit, by
    /// <see cref="DefaultTokenBudget"/> (whichever is reached first ends the tool loop), by the turn timeout and,
    /// when enabled, by ProgressGuard. Set via <c>AppConfig:AI:AgentFramework:MaxToolRoundsPerRequest</c>; must be
    /// positive.
    /// </para>
    /// </remarks>
    public int MaxToolRoundsPerRequest { get; set; } = 40;

    /// <summary>
    /// Gets or sets the most tokens a Claude reply may use when the request sets no limit of its own.
    /// Applies to <see cref="AIAgentFrameworkClientType.Anthropic"/> and
    /// <see cref="AIAgentFrameworkClientType.AnthropicDirect"/>, which must send a limit on every call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to 16,000. Claude's thinking counts toward this limit, and current Claude models think by
    /// default, so a small limit can be used up before the visible reply is finished. A reply of 16,000
    /// tokens still ends well inside the Claude SDK's ten-minute request timeout when it is not streamed.
    /// The limit costs nothing unless a reply uses it.
    /// </para>
    /// <para>
    /// A request that sets <c>ChatOptions.MaxOutputTokens</c> overrides this. A reply cut off at the limit
    /// is logged as a warning by the chat pipeline. Set via
    /// <c>AppConfig:AI:AgentFramework:ClaudeMaxOutputTokens</c>; must be positive.
    /// </para>
    /// <para>
    /// It is read when a Claude client is created. <see cref="AIAgentFrameworkClientType.AnthropicDirect"/>
    /// clients are cached per model, so after a configuration reload one already in use keeps the old value
    /// until it goes unused for an hour; <see cref="AIAgentFrameworkClientType.Anthropic"/> picks up the new
    /// value with the next client.
    /// </para>
    /// </remarks>
    public int ClaudeMaxOutputTokens { get; set; } = 16_000;

    /// <summary>
    /// Gets or sets whether to ask Claude to cache the start of each prompt, which makes that part cost about
    /// 90% less each time it is reused. Applies to <see cref="AIAgentFrameworkClientType.OpenAI"/>, for Claude
    /// through a gateway such as OpenRouter, and to <see cref="AIAgentFrameworkClientType.AnthropicDirect"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default, so consumers opt in deliberately. Saving text to the cache costs more than sending it
    /// normally, so caching costs extra when that text is not reused. Prompts below the provider's minimum size
    /// are not cached.
    /// </para>
    /// <list type="bullet">
    ///   <item><see cref="AIAgentFrameworkClientType.OpenAI"/> caches an agent's fixed instructions, but not the
    ///   text added after them, which can change on every turn. It caches only if this is on when the app
    ///   starts, and then keeps caching until a restart, even if this is turned off.</item>
    ///   <item><see cref="AIAgentFrameworkClientType.AnthropicDirect"/> caches the tools, the fixed instructions
    ///   and the text added after them. Each time that added text changes, saving it again costs more than
    ///   normal input. It reads this setting on every call.</item>
    /// </list>
    /// <para>
    /// An agent built while this was off has nothing to show where its fixed instructions end, so both
    /// connections cache its whole system prompt as one piece.
    /// </para>
    /// <para>
    /// The other client types ignore this, including <see cref="AIAgentFrameworkClientType.Anthropic"/>. Azure
    /// OpenAI caches automatically.
    /// </para>
    /// </remarks>
    public bool EnablePromptCaching { get; set; }

    /// <summary>
    /// Returns true when minimum configuration is present to create a chat client.
    /// </summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
