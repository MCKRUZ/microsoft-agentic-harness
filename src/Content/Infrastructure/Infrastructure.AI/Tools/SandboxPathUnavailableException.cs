namespace Infrastructure.AI.Tools;

/// <summary>
/// Thrown by <see cref="SandboxedPathGuard"/> for a path that belongs to the sandbox but cannot be
/// checked right now, such as one whose drive is offline.
/// </summary>
/// <remarks>
/// Derives from <see cref="UnauthorizedAccessException"/> and carries the same message as any other
/// refusal, so a caller that does not need the difference still refuses the path in the same way.
/// </remarks>
internal sealed class SandboxPathUnavailableException : UnauthorizedAccessException
{
    /// <summary>Initializes a new instance of the <see cref="SandboxPathUnavailableException"/> class.</summary>
    /// <param name="message">The same message as for any other refusal.</param>
    /// <param name="innerException">The error that stopped the check, if there was one.</param>
    public SandboxPathUnavailableException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
