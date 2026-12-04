namespace Domain.AI.Permissions;

/// <summary>
/// The operation a tool call asks for and the parameters it passes to that operation, as governance
/// reads them before the tool runs. Permission rules that name an operation match against
/// <see cref="Name"/>; safety gates that protect paths inspect <see cref="Parameters"/>.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Built by the code that dispatches the call, from the values it dispatches.</strong> The agent
/// turn, the Execution API and a plan step each carry the operation in a different shape, and only the
/// dispatching code knows which values the tool will actually receive. A permission check run against a
/// different reading of the call than the one the tool executes is no check at all.
/// </para>
/// <para>
/// <strong>"Unreadable" is a distinct state, not a null.</strong> A call with no operation and a call
/// whose operation governance could not read are different facts, and a single nullable name would
/// conflate them. The first matches no operation-scoped rule. The second matches every restrictive one
/// (<c>Deny</c>, <c>Ask</c>) and no <c>Allow</c>, because the tool's own binding may still read a real
/// operation out of a shape governance did not recognise. Parameters follow the same rule: null means
/// they could not be read, and an empty dictionary means the call has none.
/// </para>
/// </remarks>
public sealed record ToolCallOperation
{
    private ToolCallOperation(string? name, bool isNameUnreadable, IReadOnlyDictionary<string, object?>? parameters)
    {
        Name = name;
        IsNameUnreadable = isNameUnreadable;
        Parameters = parameters;
    }

    /// <summary>
    /// Gets the operation name the call asks for, such as <c>read</c> or <c>write</c>. Null when the call
    /// carries no operation, or when <see cref="IsNameUnreadable"/> is true.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// Gets a value indicating whether the call carries an operation that governance could not read as a
    /// string. Restrictive operation-scoped rules treat such a call as matching.
    /// </summary>
    public bool IsNameUnreadable { get; }

    /// <summary>
    /// Gets the parameters the operation receives, or null when they could not be read. Path safety gates
    /// treat unreadable parameters as possibly naming a protected path.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Parameters { get; }

    /// <summary>Gets a value indicating whether the call's parameters could not be read.</summary>
    public bool AreParametersUnreadable => Parameters is null;

    /// <summary>
    /// Describes a call whose operation was read (or which carries none).
    /// </summary>
    /// <param name="name">The operation name, or null when the call carries no operation.</param>
    /// <param name="parameters">The operation's parameters, or null when they could not be read.</param>
    /// <returns>The description.</returns>
    public static ToolCallOperation Of(string? name, IReadOnlyDictionary<string, object?>? parameters) =>
        new(name, isNameUnreadable: false, parameters);

    /// <summary>
    /// Describes a call that carries an operation governance could not read as a string.
    /// </summary>
    /// <param name="parameters">The operation's parameters, or null when they could not be read either.</param>
    /// <returns>The description.</returns>
    public static ToolCallOperation WithUnreadableName(IReadOnlyDictionary<string, object?>? parameters) =>
        new(name: null, isNameUnreadable: true, parameters);
}
