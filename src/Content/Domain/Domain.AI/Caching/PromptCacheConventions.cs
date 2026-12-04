namespace Domain.AI.Caching;

/// <summary>
/// Shared conventions between the caller that builds a static system prompt
/// (<c>Application.AI.Common.Factories.AgentExecutionContextFactory</c>) and the connections to a model
/// (<c>Infrastructure.AI</c>), which use or remove what it adds. Lives in Domain because Application must
/// not depend on Infrastructure and vice versa, and both sides need to agree on this exact string.
/// </summary>
public static class PromptCacheConventions
{
    /// <summary>
    /// Marks where an agent's fixed instructions end, so a connection that caches can treat them separately
    /// from the text added after them, which can change on every turn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>AgentExecutionContextFactory</c> adds it once, at the end of the instructions, if
    /// <c>AppConfig:AI:AgentFramework:EnablePromptCaching</c> is on when the agent is built. The agent keeps it
    /// if the setting is turned off later.
    /// </para>
    /// <para>
    /// It is not meant for the model, so each kind of connection has to remove it, whether or not it caches:
    /// </para>
    /// <list type="bullet">
    ///   <item><c>PromptCachingOpenAIClient</c>, for OpenAI if caching is on at startup, splits the system prompt
    ///   at the marker. An app that replaces the registered OpenAI client must use this type to keep the
    ///   split.</item>
    ///   <item><c>AnthropicPromptCachingChatClient</c>, for Claude direct, splits it there if caching is on, and
    ///   otherwise only removes it.</item>
    ///   <item><c>CacheMarkerRemovingChatClient</c>, for every other connection, only removes it.
    ///   <c>ChatClientFactory</c> adds it to every client type unless told not to. A client created anywhere
    ///   else needs it added.</item>
    /// </list>
    /// </remarks>
    public const string CacheBoundaryMarker = "<<cache-boundary-8f2e6c1a>>";
}
