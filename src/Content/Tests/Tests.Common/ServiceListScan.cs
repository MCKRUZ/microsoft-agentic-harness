using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Tests.Common;

/// <summary>
/// Reads compiled code and reports every place it obtains the list of services registered under a contract, and whether
/// that list goes straight into the one method allowed to read it.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Why each use and not each type.</strong> A type that calls the required method can still read the original
/// list somewhere else. The scan therefore checks every instruction that puts the list on the stack. The next one must
/// pass it to the required method (after at most one constant argument), or to
/// <see cref="ArgumentNullException.ThrowIfNull(object?, string?)"/>. Storing, capturing, copying or enumerating the
/// list is a problem, so code that keeps it in a variable first is refused even when it is harmless. Pass the list
/// directly.
/// </para>
/// <para>
/// <strong>Where a list comes from.</strong> The container supplies only <see cref="IEnumerable{T}"/>, so a parameter
/// whose type is, or contains, that type over the contract is treated as the list. Pass lists that have already been
/// through the required method as another type, such as <see cref="IReadOnlyList{T}"/>. The other sources are a generic
/// call that names the contract, unless it is on the caller's list of calls that cannot resolve a service, a call on a
/// generic type outside <c>System</c> that names it, and <c>typeof</c>, which is always a problem. Anything not known
/// to be safe is reported.
/// </para>
/// <para>
/// <strong>What it cannot see.</strong> A single service taken as a parameter of the contract's own type; a list taken
/// as <c>object</c>, as the non-generic <c>IEnumerable</c>, or as a generic type parameter; a generic
/// <c>System</c> type that resolves the contract itself; a contract type found by name or through other reflection; a
/// <c>dynamic</c> call; and code outside the assemblies it is given. It also does not check what the required method
/// returns or what happens to that result.
/// </para>
/// </remarks>
public static class ServiceListScan
{
    private const string Enumerable = "System.Collections.Generic.IEnumerable`1";
    private const string NullCheck = "System.ArgumentNullException::ThrowIfNull";

    /// <summary>One place a contract's services are obtained.</summary>
    /// <param name="Method">The method that does it, as <c>Type::Method</c>, nested types joined with <c>+</c>.</param>
    /// <param name="Contract">The contract's full name.</param>
    /// <param name="Problem">What is wrong, or null when the list goes straight into the required method.</param>
    public sealed record Use(string Method, string Contract, string? Problem);

    private readonly record struct Instruction(ILOpCode Code, int Operand);

    /// <summary>Scans each assembly and returns every place it obtains a contract's services.</summary>
    /// <param name="assemblyPaths">The compiled assemblies to read.</param>
    /// <param name="requiredMethods">
    /// Each contract's full name, with the method its list must go into as <c>Type::Method</c>. These methods are not
    /// scanned, because each must read the list it is given.
    /// </param>
    /// <param name="cannotResolve">
    /// Full names of types whose generic methods may name a contract because none of them can return a service.
    /// </param>
    /// <returns>Every use found, with or without a problem. Null checks are left out.</returns>
    public static IReadOnlyList<Use> Scan(
        IReadOnlyList<string> assemblyPaths,
        IReadOnlyDictionary<string, string> requiredMethods,
        IReadOnlySet<string> cannotResolve)
    {
        ArgumentNullException.ThrowIfNull(assemblyPaths);
        ArgumentNullException.ThrowIfNull(requiredMethods);
        ArgumentNullException.ThrowIfNull(cannotResolve);

        var uses = new List<Use>();
        foreach (var path in assemblyPaths)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var module = new Module(reader, Path.GetFileNameWithoutExtension(path), requiredMethods, cannotResolve);

            foreach (var type in reader.TypeDefinitions)
            foreach (var handle in reader.GetTypeDefinition(type).GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                var name = $"{PersistenceScan.NestedName(reader, type)}::{reader.GetString(method.Name)}";
                if (method.RelativeVirtualAddress != 0 && !requiredMethods.Values.Contains(name))
                    uses.AddRange(module.Uses(name, method, Decode(pe.GetMethodBody(method.RelativeVirtualAddress))));
            }
        }

        return uses;
    }

    private static List<Instruction> Decode(MethodBodyBlock body)
    {
        var instructions = new List<Instruction>();
        var il = body.GetILReader();
        while (il.RemainingBytes > 0)
        {
            ushort code = il.ReadByte();
            if (code == 0xFE)
                code = (ushort)(0xFE00 | il.ReadByte());

            var operand = 0;
            switch (PersistenceScan.Operands[code])
            {
                case OperandType.InlineMethod or OperandType.InlineTok:
                    operand = il.ReadInt32();
                    break;
                case OperandType.ShortInlineVar:
                    operand = il.ReadByte();
                    break;
                case OperandType.InlineVar:
                    operand = il.ReadUInt16();
                    break;
                case var other:
                    PersistenceScan.Skip(ref il, other);
                    break;
            }

            // A debug build places these between instructions. They do nothing, so they must not hide what comes next.
            if ((ILOpCode)code != ILOpCode.Nop)
                instructions.Add(new Instruction((ILOpCode)code, operand));
        }

        return instructions;
    }

    /// <summary>The argument an instruction loads, or null when it loads none. Argument 0 is <c>this</c> in an instance method.</summary>
    private static int? LoadedArgument(Instruction instruction) => instruction.Code switch
    {
        >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => instruction.Code - ILOpCode.Ldarg_0,
        ILOpCode.Ldarg_s or ILOpCode.Ldarg or ILOpCode.Ldarga_s or ILOpCode.Ldarga => instruction.Operand,
        _ => null,
    };

    private sealed class Module(
        MetadataReader reader, string assembly, IReadOnlyDictionary<string, string> requiredMethods, IReadOnlySet<string> cannotResolve)
    {
        private readonly PersistenceScan.ShapeProvider _shapes = new(assembly);

        public IEnumerable<Use> Uses(string method, MethodDefinition definition, List<Instruction> body)
        {
            var lists = ListParameters(definition);
            for (var i = 0; i < body.Count; i++)
            {
                if (LoadedArgument(body[i]) is { } argument)
                {
                    if (lists.TryGetValue(argument, out var listed) && !IsNullCheck(body, i))
                        yield return new Use(method, listed, GoesToRequiredMethod(body, i, listed)
                            ? null
                            : $"reads the list it receives without passing it straight to {requiredMethods[listed]}");
                }
                else if (body[i].Code == ILOpCode.Ldtoken && Contract(Token(body[i])) is { } named)
                {
                    yield return new Use(method, named, "uses typeof to name the service, which could be used to look it up");
                }
                else if (PersistenceScan.Operands[(ushort)body[i].Code] == OperandType.InlineMethod
                    && Contract(GenericArguments(body[i])) is { } resolved)
                {
                    yield return new Use(method, resolved, GoesToRequiredMethod(body, i, resolved)
                        ? null
                        : $"calls {Target(body[i])}, which could return the services, without passing the result straight to {requiredMethods[resolved]}");
                }
            }
        }

        private Dictionary<int, string> ListParameters(MethodDefinition definition)
        {
            var signature = definition.DecodeSignature(_shapes, null);
            var first = signature.Header.IsInstance ? 1 : 0;
            var lists = new Dictionary<int, string>();
            for (var i = 0; i < signature.ParameterTypes.Length; i++)
            {
                var list = signature.ParameterTypes[i].SelfAndArguments()
                    .FirstOrDefault(t => t.Name == Enumerable && requiredMethods.ContainsKey(t.Arguments[0].Name));
                if (list is not null)
                    lists[first + i] = list.Arguments[0].Name;
            }

            return lists;
        }

        private string? Contract(IEnumerable<PersistenceScan.TypeShape> types) =>
            types.SelectMany(t => t.SelfAndArguments()).Select(t => t.Name).FirstOrDefault(requiredMethods.ContainsKey);

        private IEnumerable<PersistenceScan.TypeShape> Token(Instruction instruction) =>
            Shape(MetadataTokens.EntityHandle(instruction.Operand));

        private IEnumerable<PersistenceScan.TypeShape> Shape(EntityHandle type) => type.Kind switch
        {
            HandleKind.TypeDefinition => [_shapes.GetTypeFromDefinition(reader, (TypeDefinitionHandle)type, 0)],
            HandleKind.TypeReference => [_shapes.GetTypeFromReference(reader, (TypeReferenceHandle)type, 0)],
            HandleKind.TypeSpecification => [_shapes.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)type, 0)],
            _ => [],
        };

        /// <summary>The types a call is made generic over: its own type arguments, and its owner's when that is not a System type.</summary>
        private IEnumerable<PersistenceScan.TypeShape> GenericArguments(Instruction instruction)
        {
            var handle = MetadataTokens.EntityHandle(instruction.Operand);
            var arguments = new List<PersistenceScan.TypeShape>();
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                if (Target(handle) is not { } target || !cannotResolve.Contains(target.Type))
                    arguments.AddRange(specification.DecodeSignature(_shapes, null));
                handle = specification.Method;
            }

            if (handle.Kind == HandleKind.MemberReference)
            {
                arguments.AddRange(Shape(reader.GetMemberReference((MemberReferenceHandle)handle).Parent)
                    .Where(t => !t.IsArray && !t.Name.StartsWith("System.", StringComparison.Ordinal))
                    .SelectMany(t => t.Arguments));
            }

            return arguments;
        }

        private bool IsNullCheck(List<Instruction> body, int index) =>
            index + 2 < body.Count
            && body[index + 1].Code == ILOpCode.Ldstr
            && Calls(body[index + 2], NullCheck);

        private bool GoesToRequiredMethod(List<Instruction> body, int index, string contract)
        {
            var next = index + 1;
            if (next < body.Count && body[next].Code is >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4)
                next++;
            return next < body.Count && Calls(body[next], requiredMethods[contract]);
        }

        private bool Calls(Instruction instruction, string method) =>
            instruction.Code == ILOpCode.Call && Target(instruction) == method;

        private string? Target(Instruction instruction) =>
            Target(MetadataTokens.EntityHandle(instruction.Operand)) is { } target ? $"{target.Type}::{target.Member}" : null;

        /// <summary>The method a token names. Nested types keep their full name, so a nested namesake is never mistaken for it.</summary>
        private (string Type, string Member)? Target(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;

            var (owner, member) = handle.Kind switch
            {
                HandleKind.MethodDefinition when reader.GetMethodDefinition((MethodDefinitionHandle)handle) is var method =>
                    ((EntityHandle)method.GetDeclaringType(), method.Name),
                HandleKind.MemberReference when reader.GetMemberReference((MemberReferenceHandle)handle) is var reference =>
                    (reference.Parent, reference.Name),
                _ => default,
            };

            return Shape(owner).FirstOrDefault() is { } type ? (type.Name, reader.GetString(member)) : null;
        }
    }
}
