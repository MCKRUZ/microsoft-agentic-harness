namespace Infrastructure.AI.Tools;

/// <summary>What <see cref="SandboxedPathGuard"/> decided about an entry.</summary>
internal enum SandboxAccess
{
    /// <summary>The entry is not part of the sandbox, or is protected.</summary>
    Refused,

    /// <summary>The entry belongs to the sandbox, but cannot be checked right now. It must not be opened.</summary>
    Unavailable,

    /// <summary>The entry is inside the sandbox and may be opened.</summary>
    Allowed,
}
