using Infrastructure.AI.Skills;
using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>The real reading rules over a guard whose probe the test controls.</summary>
internal sealed class GuardedReader(SandboxedPathGuard guard) : SandboxedSkillFileReaderBase
{
    private protected override SandboxedPathGuard CurrentGuard() => guard;

    /// <inheritdoc />
    protected override string OutsideSandboxMessage(string path) => $"Outside the sandbox: {path}";

    /// <inheritdoc />
    protected override void LogSkippedSubdirectory(string subdirectory)
    {
    }
}
