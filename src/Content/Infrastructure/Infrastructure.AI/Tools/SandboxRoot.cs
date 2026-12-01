namespace Infrastructure.AI.Tools;

/// <summary>
/// One allowed root, as configured and as <see cref="SandboxPathCanonicalizer"/> resolved it.
/// </summary>
/// <param name="Setting">The root exactly as it was configured.</param>
/// <param name="Location">
/// Where the root is, in the form requests are compared with. <see langword="null"/> when nothing in
/// the root may be allowed.
/// </param>
/// <param name="IsResolved">
/// Whether <paramref name="Location"/> is known to be link-free. When <see langword="false"/>, it is
/// as far as the root could be followed, for example because a network location was unavailable.
/// </param>
internal sealed record SandboxRoot(string Setting, string? Location, bool IsResolved);
