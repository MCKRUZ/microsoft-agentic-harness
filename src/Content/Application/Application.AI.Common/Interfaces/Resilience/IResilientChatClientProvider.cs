using Domain.AI.Resilience;
using Microsoft.Extensions.AI;

namespace Application.AI.Common.Interfaces.Resilience;

/// <summary>
/// Provides a pre-composed <see cref="IChatClient"/> that wraps the configured
/// provider fallback chain with per-provider resilience pipelines (retry, circuit
/// breaker, timeout). The returned client is transparent to consumers -- it
/// implements <see cref="IChatClient"/> and attaches <see cref="FallbackMetadata"/>
/// to responses when fallback occurs.
/// </summary>
/// <remarks>
/// <para>
/// This is intentionally separate from <see cref="IChatClientFactory"/>. The factory
/// contract is "give me a client for a specific provider + deployment." This contract
/// is "give me a single client that spans all configured providers with automatic
/// fallback and resilience." These are fundamentally different operations.
/// </para>
/// <para>
/// When <c>ResilienceConfig.Enabled</c> is false, the implementation returns the
/// primary provider's raw client directly (no Polly wrapping, no fallback chain).
/// </para>
/// </remarks>
public interface IResilientChatClientProvider
{
	/// <summary>
	/// Key under which <c>AgentExecutionContextFactory</c> stashes the composed resilient
	/// chat client in <c>AgentExecutionContext.AdditionalProperties</c>. Stashed only when
	/// <c>ResilienceConfig.Enabled</c> is true AND the context resolved to the primary
	/// configured provider and default deployment (see <c>ResilientClientEligibility</c>).
	/// <c>AgentFactory</c> consumes this key when building the agent's chat-client pipeline so
	/// that live turns execute through the per-provider Polly pipelines and the fallback chain
	/// instead of the raw provider client.
	/// </summary>
	/// <remarks>
	/// Coverage: skill-built <c>IChatClient</c>-style agents only. Contexts constructed
	/// manually (evaluation harnesses, ad-hoc <c>AgentExecutionContext</c> callers),
	/// PersistentAgents (AgentId-bound), FoundryResponses, Echo, and contexts with per-skill or
	/// per-options framework/deployment overrides do NOT route through the resilient client.
	/// </remarks>
	const string AdditionalPropertiesKey = "__resilientChatClient";

	/// <summary>
	/// Returns a resilient chat client wrapping the full provider fallback chain.
	/// A successful result is cached, so the list of providers then stays the same until a restart.
	/// A failed one is not cached, so the next call tries again. Callers at the same time share one attempt.
	/// </summary>
	/// <remarks>
	/// A provider that cannot be set up does not fail the chain. Its setup is tried again when the chain calls it.
	/// An unexpected setup error, such as a code error, does fail the chain, so that another provider cannot hide it.
	/// </remarks>
	/// <param name="ct">Stops this caller's wait. It does not stop the shared attempt.</param>
	/// <returns>
	/// An <see cref="IChatClient"/> that transparently handles provider failover
	/// and per-provider resilience policies.
	/// </returns>
	Task<IChatClient> GetResilientChatClientAsync(CancellationToken ct = default);
}
