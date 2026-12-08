using Xunit;

namespace Application.Common.Tests.Logging;

/// <summary>
/// Serialises tests that measure this process's CPU time, so a sibling test running in parallel cannot inflate the
/// measurement.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessCpuMeasurementCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "Process CPU measurement";
}
