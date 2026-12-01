namespace Application.AI.Common.Exceptions;

/// <summary>
/// Thrown when a path belongs to the skill content roots but cannot be checked right now, such as
/// when its drive is offline or this process may not inspect part of it.
/// </summary>
/// <remarks>
/// <para>
/// Distinct from <see cref="SkillPathRefusedException"/> on purpose. That type means the path is
/// known to lead outside the roots, which stops skill discovery. This one is an availability problem,
/// so it must affect only the content it is about, and everything else must still load.
/// </para>
/// <para>
/// Nothing has been learned about what the path holds. Never treat this as "not found". That would
/// make unavailable content look deleted, or load a skill without the limits its manifest sets.
/// </para>
/// <para>
/// Derives from <see cref="IOException"/> because callers already treat that as a fault in one piece
/// of content.
/// </para>
/// </remarks>
public sealed class SkillPathUnavailableException : IOException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SkillPathUnavailableException"/> class.
    /// </summary>
    /// <param name="message">A description of which content could not be checked.</param>
    /// <param name="innerException">The refusal raised by the underlying sandbox, if there was one.</param>
    public SkillPathUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
