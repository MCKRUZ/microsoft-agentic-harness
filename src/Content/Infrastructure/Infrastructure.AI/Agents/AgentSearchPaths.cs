namespace Infrastructure.AI.Agents;

/// <summary>
/// What became of the configured agent roots when <see cref="AgentSearchPathResolver"/> checked them.
/// </summary>
/// <remarks>
/// Only <paramref name="Available"/> may be opened or watched. Even opening another root could contact
/// wherever it leads. The rest is for a caller that keeps track of agents, which must treat a root it
/// cannot check differently from one that now leads elsewhere.
/// </remarks>
/// <param name="Available">The absolute, existing directories to scan.</param>
/// <param name="Refused">
/// Roots known to lead outside the sandbox. Nothing found under one earlier may be kept.
/// </param>
/// <param name="HadUnavailable">
/// Whether any root was left out because it cannot be checked right now. Nothing under such a root
/// has been shown to be deleted.
/// </param>
internal sealed record AgentSearchPaths(
    IReadOnlyList<string> Available, IReadOnlyList<string> Refused, bool HadUnavailable);
