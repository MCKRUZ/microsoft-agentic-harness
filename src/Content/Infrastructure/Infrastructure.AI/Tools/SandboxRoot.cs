namespace Infrastructure.AI.Tools;

/// <summary>
/// One allowed root, as configured and as <see cref="SandboxPathCanonicalizer"/> resolved it.
/// </summary>
/// <param name="Setting">The root exactly as it was configured.</param>
/// <param name="Resolution">What was found out about it.</param>
internal sealed record SandboxRoot(string Setting, SandboxPathResolution Resolution)
{
    /// <summary>
    /// Where the root is, in the form requests are compared with. <see langword="null"/> when nothing in
    /// the root may be allowed; <see cref="Status"/> says why. When the root is not resolved but this
    /// is set, it is as far as the root could be followed, for example because a network location was
    /// unavailable.
    /// </summary>
    public string? Location => Resolution.Location ?? Resolution.Furthest;

    /// <summary>Whether the root was resolved, and why not.</summary>
    public SandboxPathStatus Status => Resolution.Status;

    /// <summary>Whether <see cref="Location"/> is known to be link-free.</summary>
    public bool IsResolved => Status == SandboxPathStatus.Resolved;
}
