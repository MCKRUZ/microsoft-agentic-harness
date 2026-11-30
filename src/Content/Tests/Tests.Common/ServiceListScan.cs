using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Tests.Common;

/// <summary>
/// Reads compiled code and reports where it obtains the list of services registered under a contract, and whether that
/// list goes straight into the one method allowed to read it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why each use and not each type.</strong> A type that calls the required method can still read the original
/// list somewhere else. So at each source below, the list must be passed straight to the required method, with at most
/// one constant argument after it. A parameter may also be passed, with its name, to
/// <see cref="ArgumentNullException.ThrowIfNull(object?, string?)"/>. Anything else is a problem. That includes storing
/// the list in a variable first, even when that is harmless.
/// </para>
/// <para>
/// <strong>The sources.</strong> The container supplies a list as <see cref="IEnumerable{T}"/>, or through a type that
/// asks for one, such as <c>Wrapper&lt;T&gt;(IEnumerable&lt;T&gt;)</c>. A generic type counts as one that could, unless
/// it is declared in a <c>System</c> namespace, is one the compiler makes for a collection expression or an anonymous
/// type, or is on the caller's list of exceptions. Each of these is a source:
/// </para>
/// <list type="bullet">
/// <item><description>
/// A parameter whose type contains <see cref="IEnumerable{T}"/> over the contract, or a type that could ask for the list
/// and has the contract among its type arguments. Pass on what the required method returns as another type, such as
/// <see cref="IReadOnlyList{T}"/>.
/// </description></item>
/// <item><description>
/// A generic method that has the contract among its type arguments, unless its declaring type could not ask for the list
/// by the rule above. Even then, it is a source when an argument is a type that could.
/// </description></item>
/// <item><description>
/// A member of a type that could ask for the list and has the contract among its type arguments.
/// </description></item>
/// <item><description>
/// <c>typeof</c>, or an expression tree, that names the contract in method code. This is always a problem, except for an
/// expression tree whose use of a member is not a source by the two rules above.
/// </description></item>
/// </list>
/// <para>
/// <strong>What it cannot see.</strong>
/// </para>
/// <list type="bullet">
/// <item><description>A single service taken as a parameter of the contract's own type.</description></item>
/// <item><description>A list taken as <c>object</c> or as the non-generic <c>IEnumerable</c>.</description></item>
/// <item><description>
/// A <c>System</c> type that supplies the services itself, such as a <c>Lazy&lt;T&gt;</c> or
/// <c>IReadOnlyList&lt;T&gt;</c> that the host has registered to resolve them.
/// </description></item>
/// <item><description>
/// A type named in an attribute, found by its name as text, or reached by other reflection or a <c>dynamic</c> call.
/// </description></item>
/// <item><description>Code outside the assemblies it is given.</description></item>
/// <item><description>What the required method returns, and what happens to that result.</description></item>
/// </list>
/// </remarks>
public static class ServiceListScan
{
    private const string ContainerList = "System.Collections.Generic.IEnumerable`1";
    private const string NullCheck = "System.ArgumentNullException::ThrowIfNull";

    /// <summary>One place a contract's services are obtained.</summary>
    /// <param name="Method">The method that does it, as <c>Type::Method</c>, nested types joined with <c>+</c>.</param>
    /// <param name="Contract">The contract's full name.</param>
    /// <param name="Problem">What is wrong, or null when the list goes straight into the required method.</param>
    public sealed record Use(string Method, string Contract, string? Problem);

    /// <summary>Scans each assembly and returns every source of a contract's services that it finds.</summary>
    /// <param name="assemblyPaths">The compiled assemblies to read.</param>
    /// <param name="requiredMethods">
    /// Each contract's full name, with the method its list must go into as <c>Type::Method</c>. These methods are not
    /// scanned, because each must read the list it is given.
    /// </param>
    /// <param name="exceptions">
    /// Full names of types, generic ones ending in <c>`</c> and their number of type parameters, that never return a
    /// service and never receive the list, whatever their type arguments.
    /// </param>
    /// <returns>Every use found, with or without a problem. Null checks are left out.</returns>
    public static IReadOnlyList<Use> Scan(
        IReadOnlyList<string> assemblyPaths,
        IReadOnlyDictionary<string, string> requiredMethods,
        IReadOnlySet<string> exceptions)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        ArgumentNullException.ThrowIfNull(requiredMethods);
        ArgumentNullException.ThrowIfNull(exceptions);

        var uses = new List<Use>();
        foreach (var path in assemblyPaths)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var scanner = new AssemblyScanner(reader, Path.GetFileNameWithoutExtension(path), requiredMethods, exceptions);

            foreach (var type in reader.TypeDefinitions)
            foreach (var handle in reader.GetTypeDefinition(type).GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                var name = $"{PersistenceScan.NestedName(reader, type)}::{reader.GetString(method.Name)}";
                if (method.RelativeVirtualAddress != 0 && !requiredMethods.Values.Contains(name))
                    uses.AddRange(scanner.Uses(name, method, IlInstructions.Decode(pe.GetMethodBody(method.RelativeVirtualAddress))));
            }
        }

        return uses;
    }

    /// <summary>The argument an instruction loads, or null when it loads none. Argument 0 is <c>this</c> in an instance method.</summary>
    private static int? LoadedArgument(IlInstruction instruction) => instruction.Code switch
    {
        >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => instruction.Code - ILOpCode.Ldarg_0,
        ILOpCode.Ldarg_s or ILOpCode.Ldarg or ILOpCode.Ldarga_s or ILOpCode.Ldarga => instruction.Operand,
        _ => null,
    };

    private sealed class AssemblyScanner(
        MetadataReader reader, string assembly, IReadOnlyDictionary<string, string> requiredMethods, IReadOnlySet<string> exceptions)
    {
        private readonly PersistenceScan.ShapeProvider _shapes = new(assembly);

        public IEnumerable<Use> Uses(string method, MethodDefinition definition, IReadOnlyList<IlInstruction> body)
        {
            var parameters = ParameterSources(definition);
            for (var i = 0; i < body.Count; i++)
            {
                if (LoadedArgument(body[i]) is { } argument)
                {
                    if (parameters.TryGetValue(argument, out var received) && !IsNullCheck(body, i))
                        yield return Check(method, body, i, received, "reads a parameter that is or could hold the list");
                }
                else if (body[i].Kind == OperandType.InlineTok)
                {
                    var token = MetadataTokens.EntityHandle(body[i].Operand);
                    if ((Contract(Shape(token)) ?? MemberSource(token)) is { } named)
                        yield return new Use(method, named, "names the service with typeof or in an expression tree");
                }
                else if (body[i].Kind is OperandType.InlineMethod or OperandType.InlineField
                    && MemberSource(MetadataTokens.EntityHandle(body[i].Operand)) is { } source)
                {
                    yield return Check(method, body, i, source, $"uses {Target(body[i])}, which could return or receive the list");
                }
            }
        }

        private Use Check(string method, IReadOnlyList<IlInstruction> body, int index, string contract, string problem) =>
            new(method, contract, GoesToRequiredMethod(body, index, contract)
                ? null
                : $"{problem}, without passing it straight to {requiredMethods[contract]}");

        private Dictionary<int, string> ParameterSources(MethodDefinition definition)
        {
            var signature = definition.DecodeSignature(_shapes, null);
            var first = signature.Header.IsInstance ? 1 : 0;
            var sources = new Dictionary<int, string>();
            for (var i = 0; i < signature.ParameterTypes.Length; i++)
            {
                var lists = signature.ParameterTypes[i].SelfAndArguments()
                    .Where(t => t.Name == ContainerList && requiredMethods.ContainsKey(t.Arguments[0].Name));
                if ((Contract(lists) ?? ContractInsideASource([signature.ParameterTypes[i]])) is { } contract)
                    sources[first + i] = contract;
            }

            return sources;
        }

        /// <summary>The contract a member could supply the services of, or null when it could not.</summary>
        private string? MemberSource(EntityHandle member)
        {
            string? contract = null;
            if (member.Kind == HandleKind.MethodSpecification)
            {
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)member);
                var arguments = specification.DecodeSignature(_shapes, null);
                member = specification.Method;
                contract = Target(member) is { } target && !CouldAskForTheList(target.Type)
                    ? ContractInsideASource(arguments)
                    : Contract(arguments);
            }

            return contract ?? ContractInsideASource(Shape(Owner(member).Type));
        }

        private string? Contract(IEnumerable<PersistenceScan.TypeShape> types) =>
            types.SelectMany(t => t.SelfAndArguments()).Select(t => t.Name).FirstOrDefault(requiredMethods.ContainsKey);

        private string? ContractInsideASource(IEnumerable<PersistenceScan.TypeShape> types) =>
            Contract(types.SelectMany(t => t.SelfAndArguments())
                .Where(t => !t.IsArray && CouldAskForTheList(t.Name))
                .SelectMany(t => t.Arguments));

        // Only these two kinds of compiler-made type: others, such as a lambda's, belong to code that can read the list.
        private bool CouldAskForTheList(string type) =>
            !type.StartsWith("System.", StringComparison.Ordinal)
            && !type.StartsWith("<>z__ReadOnly", StringComparison.Ordinal)
            && !type.StartsWith("<>f__AnonymousType", StringComparison.Ordinal)
            && !exceptions.Contains(type);

        private IEnumerable<PersistenceScan.TypeShape> Shape(EntityHandle type) => type.Kind switch
        {
            HandleKind.TypeDefinition => [_shapes.GetTypeFromDefinition(reader, (TypeDefinitionHandle)type, 0)],
            HandleKind.TypeReference => [_shapes.GetTypeFromReference(reader, (TypeReferenceHandle)type, 0)],
            HandleKind.TypeSpecification => [_shapes.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)type, 0)],
            _ => [],
        };

        private bool IsNullCheck(IReadOnlyList<IlInstruction> body, int index) =>
            index + 2 < body.Count
            && body[index + 1].Code == ILOpCode.Ldstr
            && IsCallTo(body[index + 2], NullCheck);

        private bool GoesToRequiredMethod(IReadOnlyList<IlInstruction> body, int index, string contract)
        {
            var next = index + 1;
            if (next < body.Count && body[next].Code is >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4)
                next++;
            return next < body.Count && IsCallTo(body[next], requiredMethods[contract]);
        }

        private bool IsCallTo(IlInstruction instruction, string method) =>
            instruction.Code == ILOpCode.Call && Target(instruction) == method;

        private string? Target(IlInstruction instruction) =>
            instruction.Kind is OperandType.InlineMethod or OperandType.InlineField
            && Target(MetadataTokens.EntityHandle(instruction.Operand)) is { } target
                ? $"{target.Type}::{target.Member}"
                : null;

        /// <summary>The member a token names. Nested types keep their full name, so a nested namesake is never mistaken for it.</summary>
        private (string Type, string Member)? Target(EntityHandle member)
        {
            if (member.Kind == HandleKind.MethodSpecification)
                member = reader.GetMethodSpecification((MethodSpecificationHandle)member).Method;

            var (owner, name) = Owner(member);
            return Shape(owner).FirstOrDefault() is { } type ? (type.Name, reader.GetString(name)) : null;
        }

        private (EntityHandle Type, StringHandle Name) Owner(EntityHandle member) => member.Kind switch
        {
            HandleKind.MethodDefinition when reader.GetMethodDefinition((MethodDefinitionHandle)member) is var method =>
                (method.GetDeclaringType(), method.Name),
            HandleKind.MemberReference when reader.GetMemberReference((MemberReferenceHandle)member) is var reference =>
                (reference.Parent, reference.Name),
            _ => default,
        };
    }
}
