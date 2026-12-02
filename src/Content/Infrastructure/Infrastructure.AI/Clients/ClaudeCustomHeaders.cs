using System.Runtime.CompilerServices;
using Anthropic.Core;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Decides, once per process, whether Claude calls are blocked because <c>ANTHROPIC_CUSTOM_HEADERS</c> is set.
/// </summary>
/// <remarks>
/// <para>
/// The Claude SDK adds that variable's headers to every request, and one can be another login, which would be
/// sent beside the configured key. The SDK reads the variable once, in the static constructor of
/// <see cref="ParamsBase"/>, and keeps the result until the process ends. This class makes it do that between two
/// checks of its own. The decision then matches what the SDK kept, and later changes to the variable do not
/// affect either.
/// </para>
/// <para>
/// It cannot see headers that the SDK read earlier and that were then removed. That can happen only if other
/// code in the same process uses the SDK first.
/// </para>
/// </remarks>
internal static class ClaudeCustomHeaders
{
    /// <summary>The name of the environment variable. Using it does not run the check.</summary>
    public const string Setting = "ANTHROPIC_CUSTOM_HEADERS";

    static ClaudeCustomHeaders()
    {
        var wasSet = IsSet();
        RuntimeHelpers.RunClassConstructor(typeof(ParamsBase).TypeHandle);
        BlockCalls = wasSet || IsSet();
    }

    /// <summary>
    /// <c>true</c> if the variable had any value that was not blank, even one with no header in it. A blank value
    /// adds no headers. The value itself is never kept.
    /// </summary>
    public static bool BlockCalls { get; }

    private static bool IsSet() => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Setting));
}
