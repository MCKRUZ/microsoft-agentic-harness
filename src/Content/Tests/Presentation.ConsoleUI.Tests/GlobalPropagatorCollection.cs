using Xunit;

namespace Presentation.ConsoleUI.Tests;

/// <summary>
/// Serialises every test in this assembly that builds a real composition root, because building one replaces
/// OpenTelemetry's <em>process-wide</em> default propagator.
/// </summary>
/// <remarks>
/// xUnit collections are per assembly, so this is this assembly's copy of
/// <c>Presentation.Common.Tests.GlobalPropagatorCollection</c>; its remarks explain the hazard.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalPropagatorCollection
{
    /// <summary>The collection name. Apply with <c>[Collection(GlobalPropagatorCollection.Name)]</c>.</summary>
    public const string Name = "GlobalPropagator";
}
