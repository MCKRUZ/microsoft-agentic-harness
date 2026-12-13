using Domain.Common.Config.AI;
using Domain.Common.MetaHarness;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Domain.AI.Agents;

/// <summary>
/// Runtime execution context for an AI agent instance.
/// Passed to the Agent Framework to create a configured, running agent.
/// </summary>
/// <remarks>
/// <para><b>Relationship chain:</b></para>
/// <list type="bullet">
///   <item><b>AgentDefinition</b> — declarative definition from AGENT.md (static, source-controlled)</item>
///   <item><b>SkillDefinition</b> — skill loaded from SKILL.md (progressive disclosure)</item>
///   <item><b>AgentExecutionContext</b> — runtime config for Agent Framework (dynamic, per-execution)</item>
///   <item><b>AIAgent</b> — the running agent instance created by the framework</item>
/// </list>
/// </remarks>
public class AgentExecutionContext
{
    /// <summary>
    /// Display name of the agent, used for identification, logging, and UI.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Behavioral instructions defining how the agent should respond and interact.
    /// Becomes the system prompt for the underlying LLM.
    /// </summary>
    public string? Instruction { get; set; }

    /// <summary>
    /// The rounds of tool calls this agent may make per message, when <see cref="Instruction"/> already states
    /// that limit to the agent. <see langword="null"/> when it does not: the agent factory then states the
    /// configured limit itself.
    /// </summary>
    /// <remarks>
    /// Set by the context factory, which writes the limit into the instruction before it budgets that text. The
    /// agent factory enforces this number, so the limit an agent is told is always the one it gets. A copy of a
    /// context must carry this value with its instruction, or the agent is told the limit twice.
    /// </remarks>
    public int? MaxToolRounds { get; set; }

    /// <summary>
    /// The tokens one message may spend, when <see cref="Instruction"/> already states that limit to the agent.
    /// <see langword="null"/> when it does not: the agent factory then uses the configured limit.
    /// </summary>
    /// <remarks>
    /// Set together with <see cref="MaxToolRounds"/> by the context factory, which states both limits in one sentence.
    /// The agent factory enforces this number, so the limit an agent is told is always the one it gets. A copy of a
    /// context must carry this value with its instruction.
    /// </remarks>
    public int? MaxTurnTokens { get; set; }

    /// <summary>
    /// Description of the agent's purpose and capabilities.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Model deployment name (e.g., "gpt-4o", "gpt-4-turbo").
    /// Null to use the default deployment from config.
    /// </summary>
    public string? DeploymentName { get; set; }

    /// <summary>
    /// AI Foundry persistent agent ID. Required when
    /// <see cref="AIAgentFrameworkType"/> is <see cref="AIAgentFrameworkClientType.PersistentAgents"/>.
    /// </summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// Which AI service provider to use (Azure OpenAI, OpenAI, Persistent Agents).
    /// </summary>
    public AIAgentFrameworkClientType AIAgentFrameworkType { get; set; } = AIAgentFrameworkClientType.AzureOpenAI;

    /// <summary>
    /// Tools available to the agent for function calling.
    /// </summary>
    public IList<AITool>? Tools { get; set; }

    /// <summary>
    /// Names of the tools in <see cref="Tools"/> that were sourced from an MCP server,
    /// as opposed to native keyed-DI tools. Populated by <c>ToolChainBuilder</c> as it
    /// merges MCP tools into the chain so downstream code (per-turn context snapshots,
    /// governance, telemetry) can attribute each tool to its origin without re-querying
    /// the MCP provider. Null when no tools came from MCP this build.
    /// </summary>
    public IReadOnlySet<string>? McpToolNames { get; set; }

    /// <summary>
    /// Ids of the skills the agent was constructed with, in the order they were
    /// composed. Captured by <c>AgentExecutionContextFactory</c> so per-turn context
    /// snapshots can itemize each skill (name, instruction tokens) without round-tripping
    /// through the skill registry. Null when the agent was built without skill ids.
    /// </summary>
    public IReadOnlyList<string>? SkillIds { get; set; }

    /// <summary>
    /// Ids of the skills in <see cref="SkillIds"/> whose instruction bodies were deliberately
    /// <em>left out</em> of <see cref="Instruction"/> because the framework serves them on demand
    /// (Tier 2 progressive disclosure). Null or empty means every skill's body was inlined.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Recorded for the same reason as <see cref="McpToolNames"/>: downstream code has to attribute
    /// content to its origin and cannot recover that fact by inspecting the result. The instruction is
    /// one opaque string — nothing in it says which skill bodies were folded in and which were held
    /// back — so a consumer that assumes "every registered skill's text is in here" is wrong by exactly
    /// the bodies listed here, with no way to detect it.
    /// </para>
    /// <para>
    /// That mistake is not hypothetical: the context bar sized its system-prompt lane as the
    /// instruction minus <em>every</em> registered skill, which on the default path subtracts text the
    /// instruction never contained — reporting the system prompt as smaller than it is, and charging
    /// the skills lane for bodies the model never received (#507). Both lanes read from this instead.
    /// </para>
    /// </remarks>
    public IReadOnlySet<string>? DisclosedOnDemandSkillIds { get; set; }

    /// <summary>
    /// Middleware types to apply to the agent's chat client pipeline.
    /// </summary>
    public IList<Type>? MiddlewareTypes { get; set; }

    /// <summary>
    /// AI context providers to invoke before and after each agent turn.
    /// Used for progressive skill disclosure, memory, and compaction.
    /// </summary>
    public IList<AIContextProvider>? AIContextProviders { get; set; }

    /// <summary>
    /// Trace scope for this execution run. Set by <c>AgentExecutionContextFactory</c>
    /// when an <c>IExecutionTraceStore</c> is wired in.
    /// </summary>
    public TraceScope? TraceScope { get; set; }

    /// <summary>
    /// Sampling temperature for the underlying chat client. Null preserves provider defaults.
    /// </summary>
    public float? Temperature { get; set; }

    /// <summary>
    /// Extensible configuration properties.
    /// </summary>
    public Dictionary<string, object>? AdditionalProperties { get; set; }

    /// <summary>
    /// Current delegation nesting depth. Null when the agent is not executing within a delegation.
    /// 0 = top-level delegation, increments with each nested delegation.
    /// </summary>
    public int? DelegationDepth { get; set; }

    /// <summary>
    /// Current delegation ID. Links child delegations to their parent.
    /// Null when not in a delegation context.
    /// </summary>
    public Guid? DelegationId { get; set; }

    /// <summary>
    /// The SubagentType of the delegating agent. Enables tier resolution from agent context
    /// without a back-reference to the SubagentDefinition.
    /// </summary>
    public SubagentType? DelegatingAgentType { get; set; }
}
