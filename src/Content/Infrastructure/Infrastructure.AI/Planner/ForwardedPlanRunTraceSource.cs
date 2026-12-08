using Application.AI.Common.Interfaces.Compliance;
using Domain.Common.Compliance;

namespace Infrastructure.AI.Planner;

/// <summary>
/// Holds the plan store the <see cref="IPlanRunTraceSource"/> registration forwards to, so the scope that resolves the
/// registration does not take ownership of that store.
/// </summary>
/// <remarks>
/// The container disposes whatever a scoped factory returns when the scope closes, even an instance a singleton
/// registration owns. The built-in plan store is scoped, but a deployer can replace it with a disposable singleton, which
/// the first scope to close would then dispose for the whole process. This holder is what the scope owns instead, so it
/// must never implement <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>. Its consumers only call the member
/// below and never compare sources by reference, so nothing needs to unwrap it.
/// </remarks>
/// <param name="store">The plan store as the container resolved it, which this holder does not own.</param>
internal sealed class ForwardedPlanRunTraceSource(IPlanRunTraceSource store) : IPlanRunTraceSource
{
    /// <inheritdoc />
    public Task<PlanRunTraces> ListRunTracesAsync(string ownerId, CancellationToken cancellationToken) =>
        store.ListRunTracesAsync(ownerId, cancellationToken);
}
