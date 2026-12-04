using System.Runtime.CompilerServices;

namespace Infrastructure.AI.Tests;

/// <summary>
/// Removes <c>ANTHROPIC_CUSTOM_HEADERS</c> from the test process before any test runs. Other tools use the same
/// setting, and the harness refuses every Claude call while it is set, so a developer who has it would see
/// unrelated Claude tests fail.
/// </summary>
/// <remarks>
/// This cannot hide a missing block: the tests for it set the value themselves, for new copies of the code.
/// </remarks>
internal static class NoInheritedClaudeHeaders
{
    [ModuleInitializer]
    internal static void Remove() => Environment.SetEnvironmentVariable("ANTHROPIC_CUSTOM_HEADERS", null);
}
