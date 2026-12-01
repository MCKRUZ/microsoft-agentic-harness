using Infrastructure.AI.Skills;
using Infrastructure.AI.Tests.Tools;
using Infrastructure.AI.Tools;

namespace Infrastructure.AI.Tests.Skills;

/// <summary>
/// The real reading rules over a guard whose probe the test controls. With <paramref name="disk"/>,
/// allowed paths are also read from where that probe keeps them.
/// </summary>
internal sealed class GuardedReader(SandboxedPathGuard guard, BlockingProbe? disk = null)
    : SandboxedSkillFileReaderBase
{
    /// <summary>The guard in use. A test replaces it the way a settings change does.</summary>
    public SandboxedPathGuard Guard { get; set; } = guard;

    private protected override SandboxedPathGuard CurrentGuard() => Guard;

    private protected override string ToDiskPath(string checkedPath) =>
        disk is null ? checkedPath : disk.ToDiskPath(checkedPath);

    private protected override IEnumerable<string> ListDirectories(string checkedPath) =>
        disk?.Unlistable.Contains(checkedPath) is true
            ? throw new IOException("The directory cannot be listed.")
            : Directory.EnumerateDirectories(ToDiskPath(checkedPath))
                .Select(entry => Path.Join(checkedPath, Path.GetFileName(entry)));

    /// <inheritdoc />
    protected override string OutsideSandboxMessage(string path) => $"Outside the sandbox: {path}";

    /// <inheritdoc />
    protected override void LogSkippedSubdirectory(string subdirectory)
    {
    }
}
