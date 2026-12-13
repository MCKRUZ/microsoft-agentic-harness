using System.Collections.Immutable;

namespace Application.AI.Common.Services.Agent;

/// <summary>
/// One orchestrated run's delegation restriction, opened by <see cref="DelegationRoster.Begin"/>. While it
/// is open, delegated work may go only to <see cref="AllowedAgents"/>, and each top-level delegation is
/// recorded in <see cref="Outcomes"/>. Disposing it ends the restriction; the outcomes stay readable.
/// </summary>
public sealed class DelegationRun : IDisposable
{
    private ImmutableList<DelegationOutcome> _outcomes = [];
    private IDisposable? _restore;

    internal DelegationRun(ImmutableArray<string> allowedAgents) => AllowedAgents = allowedAgents;

    /// <summary>The agents this run may delegate to; empty when it may delegate to none.</summary>
    public IReadOnlyList<string> AllowedAgents { get; }

    /// <summary>Every top-level delegation this run recorded, in the order they finished.</summary>
    public IReadOnlyList<DelegationOutcome> Outcomes => Volatile.Read(ref _outcomes);

    /// <summary>
    /// Returns the listed agent id that <paramref name="targetAgent"/> names, or <see langword="null"/> when
    /// it names none of them (including when it is blank, which would otherwise mean a capability pick).
    /// </summary>
    /// <param name="targetAgent">The agent id a delegation names.</param>
    public string? Match(string? targetAgent)
    {
        if (string.IsNullOrWhiteSpace(targetAgent))
            return null;

        var trimmed = targetAgent.Trim();
        return AllowedAgents.FirstOrDefault(a => a.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Records a finished top-level delegation.</summary>
    /// <param name="outcome">What was delegated and what came back.</param>
    public void Record(DelegationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ImmutableInterlocked.Update(ref _outcomes, list => list.Add(outcome));
    }

    /// <summary>Ends the restriction for the flow that opened it.</summary>
    public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Dispose();

    internal void SetRestore(IDisposable restore) => _restore = restore;
}
