using Domain.Common.Compliance;

namespace Application.AI.Common.Interfaces.Compliance;

/// <summary>Makes a copy of everything the harness can find for one person (#902).</summary>
/// <remarks>
/// To change how export works, decorate the registered implementation or replace individual stores. Do not rebuild it
/// from the registered <see cref="IPersonalDataExporter"/> and <see cref="IPersonalDataEraser"/> lists: a store added
/// with <c>AddPersonalDataExporter</c> or <c>AddPersonalDataEraser</c> appears there as a holder, which is neither the
/// store's instance nor its type. Comparing instances would list a store that was exported as one that could not be,
/// and reading the store's attributes from the holder's type would miss them.
/// </remarks>
public interface IPersonalDataExport
{
    /// <summary>Collects <paramref name="ownerId"/>'s data from every registered store, with a manifest of what each returned.</summary>
    /// <param name="ownerId">The person, exactly as their identity provider issues the id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The copy and its manifest.</returns>
    Task<PersonalDataExport> ExportOwnerAsync(string ownerId, CancellationToken cancellationToken);
}
