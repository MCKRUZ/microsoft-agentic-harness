namespace Infrastructure.AI.Skills;

/// <summary>What the sandboxed reader says about a configured root.</summary>
internal enum ContentRootState
{
    /// <summary>It exists and may be opened. Only these roots may be scanned or watched.</summary>
    Available,

    /// <summary>
    /// It does not exist, or its text is not accepted as a path. Either can be a brief mistake: a network
    /// location that has not reconnected yet looks missing, and one bad setting stops every root.
    /// </summary>
    Missing,

    /// <summary>It cannot be checked right now, so nothing in it has been shown to be deleted.</summary>
    Unavailable,

    /// <summary>It is known to lead outside the sandbox.</summary>
    Refused,
}
