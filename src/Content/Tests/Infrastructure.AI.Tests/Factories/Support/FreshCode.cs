using System.Reflection;
using System.Runtime.Loader;

namespace Infrastructure.AI.Tests.Factories.Support;

/// <summary>
/// New copies of some assemblies, as they are when an app has just started, for code that keeps something for the
/// whole process. All other code, including the interfaces a test uses, is shared with the test.
/// </summary>
/// <param name="usualCopies">The assemblies to copy, as the test normally uses them.</param>
internal abstract class FreshCode(params Assembly[] usualCopies) : AssemblyLoadContext(isCollectible: true)
{
    /// <inheritdoc />
    protected override Assembly? Load(AssemblyName assemblyName) =>
        usualCopies.FirstOrDefault(usual => usual.GetName().Name == assemblyName.Name) is { } usual
            ? LoadFromAssemblyPath(usual.Location)
            : null;

    /// <summary>Finds a type in the new copy of its assembly.</summary>
    /// <param name="usual">The type, as the test normally uses it.</param>
    protected Type Find(Type usual)
    {
        var copy = LoadFromAssemblyName(usual.Assembly.GetName());

        return copy != usual.Assembly && GetLoadContext(copy) == this
            ? copy.GetType(usual.FullName!, throwOnError: true)!
            : throw new InvalidOperationException(
                $"{usual.Assembly.GetName().Name} is not a new copy, so a test could change what every other test uses.");
    }
}
