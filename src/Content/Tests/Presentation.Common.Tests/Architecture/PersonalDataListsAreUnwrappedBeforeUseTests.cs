using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;
using FluentAssertions;
using Tests.Common;
using Xunit;

namespace Presentation.Common.Tests.Architecture;

/// <summary>
/// Production code that obtains the registered <see cref="IPersonalDataEraser"/> or <see cref="IPersonalDataExporter"/>
/// list passes it straight to <c>PersonalDataRegistrations</c>, which returns the real stores.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddPersonalDataEraser</c> and <c>AddPersonalDataExporter</c> register a holder in place of the store, so that a
/// closing scope cannot dispose it. A holder is not an <see cref="IPersonalDataScrubber"/> and is neither the store's
/// instance nor its type. Code that reads the list as registered can therefore skip the scrub without an error, or report
/// an exported store as one that could not be exported.
/// </para>
/// <para>
/// Receiving either list is valid. Every use of it that the scan can see must be a direct argument to
/// <c>DistinctErasers</c> or <c>DistinctExporters</c>, or a null check. Both methods are internal to
/// <c>Application.AI.Common</c>, so code in another production project cannot call them. Any use there that the scan can
/// see fails, except a null check. <see cref="ServiceListScan"/> says which sources it checks and which it cannot see. It
/// does not prove that the two methods return the real stores: <c>PersonalDataForwardingTests</c> does. It scans this
/// repository's production projects, so it does not check code a deployer adds.
/// </para>
/// </remarks>
public sealed class PersonalDataListsAreUnwrappedBeforeUseTests
{
    private const string Registrations = "Application.AI.Common.Services.Compliance.PersonalDataRegistrations";

    private static readonly string Eraser = typeof(IPersonalDataEraser).FullName!;
    private static readonly string Exporter = typeof(IPersonalDataExporter).FullName!;

    private static readonly IReadOnlyDictionary<string, string> RequiredMethods = new Dictionary<string, string>
    {
        [Eraser] = Registrations + "::DistinctErasers",
        [Exporter] = Registrations + "::DistinctExporters",
    };

    /// <summary>
    /// Types outside <c>System</c> that never return a registered service and never receive the list, whatever their type
    /// arguments. Both of these only register services. A generic class registered through them can still be given the
    /// list, so the scan still reports one that names a contract, unless it is in a <c>System</c> namespace.
    /// </summary>
    private static readonly IReadOnlySet<string> ExemptTypes = new HashSet<string>
    {
        "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions",
        "Microsoft.Extensions.DependencyInjection.ServiceDescriptor",
    };

    [Fact]
    public void ProductionCode_PassesEveryPersonalDataListStraightToTheMethodThatReturnsTheStores()
    {
        var uses = ServiceListScan.Scan(
            PersistenceScan.ProductionAssemblyPaths(Path.Combine(RepoRoot.Path, "src", "Content")), RequiredMethods, ExemptTypes);

        string.Join(Environment.NewLine, uses.Where(u => u.Problem is not null)).Should().BeEmpty(
            "a registered personal-data list holds stand-ins for the stores, and only PersonalDataRegistrations replaces them; "
            + "if the cause is a type outside System that can never return a service or receive the list, add it to ExemptTypes");
        uses.Select(u => (u.Method, u.Contract)).Should().Contain(
            [
                (typeof(ConversationExpiry).FullName + "::.ctor", Eraser),
                (typeof(PersonalDataErasureCoordinator).FullName + "::.ctor", Eraser),
                (typeof(PersonalDataExportCoordinator).FullName + "::.ctor", Eraser),
                (typeof(PersonalDataExportCoordinator).FullName + "::.ctor", Exporter),
            ],
            "the scan must see the uses that exist, or it would pass by finding none");
    }
}
