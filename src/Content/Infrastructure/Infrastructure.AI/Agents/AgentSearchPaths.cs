using Infrastructure.AI.Skills;

namespace Infrastructure.AI.Agents;

/// <summary>
/// What became of the configured agent roots when <see cref="AgentSearchPathResolver"/> checked them.
/// </summary>
/// <param name="Roots">
/// Every configured root, in order. A caller that keeps track of agents needs them all, because what it
/// may keep depends on why a root cannot be used.
/// </param>
internal sealed record AgentSearchPaths(IReadOnlyList<ContentRoot> Roots)
{
    /// <summary>
    /// The absolute, existing directories. Only these may be opened or watched. Even opening another
    /// root could contact wherever it leads.
    /// </summary>
    public IReadOnlyList<string> Available => ContentRoot.AvailablePaths(Roots);
}
