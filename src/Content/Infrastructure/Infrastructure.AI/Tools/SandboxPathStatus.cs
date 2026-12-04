namespace Infrastructure.AI.Tools;

/// <summary>Whether a path could be resolved to its real location, and why not.</summary>
internal enum SandboxPathStatus
{
    /// <summary>The path's link-free location is known.</summary>
    Resolved,

    /// <summary>An entry in the path exists but could not be inspected, so it could be a link.</summary>
    Unreadable,

    /// <summary>The path, or a link in it, leads to a place that only an operator may name.</summary>
    NotNamed,

    /// <summary>The path, or the target of a link in it, is not a path that can be used as written.</summary>
    Unusable,

    /// <summary>The path goes through a loop of links, or too many of them.</summary>
    TooManyLinks,
}
