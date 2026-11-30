using System.Reflection;
using System.Reflection.Emit;
using FluentAssertions;
using Tests.Common;
using Xunit;

namespace Presentation.Common.Tests.Architecture;

/// <summary>
/// <see cref="ServiceListScan"/> reports each way of reading a service list as registered, and accepts the correct ones.
/// </summary>
/// <remarks>
/// The production rule passes when production code has no incorrect use, so it cannot show that the scan would report one.
/// These compiled examples show that, and that it accepts correct code. Each incorrect one must be reported only for the
/// problem listed with it, so that no example passes because of a different mistake.
/// </remarks>
public sealed partial class ServiceListScanTests
{
    private static readonly Lazy<IReadOnlyList<ServiceListScan.Use>> Uses =
        new(() => Scan(typeof(ServiceListScanTests).Assembly.Location));

    private static IReadOnlyList<ServiceListScan.Use> Scan(string assemblyPath) => ServiceListScan.Scan(
        [assemblyPath],
        new Dictionary<string, string> { [typeof(IStore).FullName!] = typeof(Required).FullName + "::Distinct" },
        new HashSet<string>
        {
            "Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions",
            "Microsoft.Extensions.DependencyInjection.ServiceDescriptor", typeof(Harmless).FullName!,
            typeof(HarmlessResult<>).FullName!,
        });

    private static IReadOnlyList<ServiceListScan.Use> UsesIn(Type example) => Uses.Value
        .Where(u => u.Method.StartsWith(example.FullName + "::", StringComparison.Ordinal)
            || u.Method.StartsWith(example.FullName + "+", StringComparison.Ordinal))
        .ToList();

    private static readonly Type[] Correct =
    [
        typeof(ParameterPassedStraight), typeof(ParameterNullCheckedFirst), typeof(StaticParameterPassedStraight),
        typeof(LateParameterPassedStraight), typeof(LookupPassedStraight), typeof(EnumerableLookupPassedStraight),
        typeof(ResultInACollectionExpression), typeof(ResultInAnAnonymousType), typeof(ResultAwaited),
    ];

    private const string Reads = "reads a parameter";
    private const string Names = "names the service";

    private static readonly (Type Example, string Problem)[] Incorrect =
    [
        (typeof(ParameterStored), Reads), (typeof(ParameterEnumerated), Reads), (typeof(ParameterQueried), Reads),
        (typeof(ParameterPassedAndRead), Reads), (typeof(ParameterCapturedByALambda), Reads),
        (typeof(ParameterOfALambda), Reads), (typeof(ParameterOfAnAsyncMethod), Reads),
        (typeof(ParameterOfAnIterator), Reads), (typeof(ParameterReadThroughItsAddress), Reads),
        (typeof(ParameterCoalesced), Reads), (typeof(LateParameterStored), Reads),
        (typeof(PrimaryConstructorParameter), Reads), (typeof(RecordProperty), Reads),
        (typeof(ParameterInsideAnotherType), Reads), (typeof(ParameterPassedToTheWrongMethod), Reads),
        (typeof(ParameterPassedToANamesake), Reads), (typeof(ParameterPassedToANestedNamesake), Reads),
        (typeof(ParameterPassedWithText), Reads), (typeof(ParameterReadInANullCheck), Reads),
        (typeof(ParameterOfAGenericWrapper), Reads),
        (typeof(LookupStored), "::GetServices,"), (typeof(EnumerableLookupRead), "::GetService,"),
        (typeof(KeyedLookupRead), "::GetKeyedServices,"), (typeof(SingleLookup), "::GetRequiredService,"),
        (typeof(LookupAsADelegate), "::GetServices,"), (typeof(LookupThroughAGenericMethod), "::All,"),
        (typeof(LookupThroughAGenericType), "+Resolver`1::"), (typeof(FieldOfAGenericType), "+Shared`1::Items,"),
        (typeof(RegistrationOfAGenericReader), "::AddScoped,"), (typeof(DescriptorOfAGenericReader), "::Scoped,"),
        (typeof(FilteredParameterPassedStraight), Reads), (typeof(FilteredLookupPassedStraight), "::GetRequiredService,"),
        (typeof(FilteringMethodPassedStraight), "::Disposable,"),
        (typeof(LookupByTypeof), Names), (typeof(LookupByTypeofTheList), Names), (typeof(LookupInAnExpressionTree), Names),
    ];

    private static readonly Type[] NotUses =
    [
        typeof(ReadsTheResult), typeof(OtherService), typeof(GenericCallThatCannotResolve),
        typeof(GenericTypeThatCannotResolve),
    ];

    public static TheoryData<Type> CorrectUses() => [.. Correct];

    public static TheoryData<Type, string> IncorrectUses()
    {
        var data = new TheoryData<Type, string>();
        foreach (var (example, problem) in Incorrect)
            data.Add(example, problem);
        return data;
    }

    public static TheoryData<Type> CodeWithoutAUse() => [.. NotUses];

    /// <summary>Incorrect uses of a list parameter, argument 0. A C# example could not guarantee these instructions.</summary>
    private static readonly IReadOnlyDictionary<string, Action<ILGenerator>> IncorrectInstructions =
        new Dictionary<string, Action<ILGenerator>>
    {
        ["loaded by a long instruction"] = il => il.Emit(OpCodes.Ldarg, (short)0),
        ["its address loaded by a long instruction"] = il => il.Emit(OpCodes.Ldarga, (short)0),
        ["put in a delegate for the required method"] = il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, RequiredMethod);
        },
        ["read by another method before the required one"] = il =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(Required).GetMethod(nameof(Required.NotThisOne))!);
            il.Emit(OpCodes.Call, RequiredMethod);
        },
        // The last four bytes of a switch are its last jump, here 32. Decoded as an instruction, they would be one that
        // takes a four-byte operand, which would hide the load that follows.
        ["loaded after a switch"] = il =>
        {
            var target = il.DefineLabel();
            il.Emit(OpCodes.Switch, [target]);
            il.Emit(OpCodes.Ldarg_0);
            for (var i = 1; i < 32; i++)
                il.Emit(OpCodes.Nop);
            il.MarkLabel(target);
        },
    };

    private static MethodInfo RequiredMethod => typeof(Required).GetMethod(nameof(Required.Distinct))!;

    public static TheoryData<string> IncorrectInstructionNames() => [.. IncorrectInstructions.Keys];

    [Theory]
    [MemberData(nameof(CorrectUses))]
    public void Scan_ListPassedStraightToTheRequiredMethod_IsAUseWithoutAProblem(Type example)
    {
        UsesIn(example).Should().ContainSingle().Which.Problem.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(IncorrectUses))]
    public void Scan_ListReadAnyOtherWay_IsReportedForThatProblemOnly(Type example, string problem)
    {
        UsesIn(example).Select(u => u.Problem).OfType<string>()
            .Should().NotBeEmpty().And.OnlyContain(p => p.Contains(problem));
    }

    [Theory]
    [MemberData(nameof(CodeWithoutAUse))]
    public void Scan_CodeThatDoesNotObtainTheList_IsNotAUse(Type example)
    {
        UsesIn(example).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(IncorrectInstructionNames))]
    public void Scan_IncorrectInstructions_AreReported(string name)
    {
        UsesInGeneratedCode(IncorrectInstructions[name])
            .Should().ContainSingle().Which.Problem.Should().Contain(Reads);
    }

    /// <summary>Scans a method that has one list parameter and these instructions. The method is never run.</summary>
    private static IReadOnlyList<ServiceListScan.Use> UsesInGeneratedCode(Action<ILGenerator> generate)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Generated"), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("Generated").DefineType("Generated", TypeAttributes.Public);
        var il = type.DefineMethod(
            "Read", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [typeof(IEnumerable<IStore>)]).GetILGenerator();
        generate(il);
        il.Emit(OpCodes.Ret);
        type.CreateType();

        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            assembly.Save(path);
            return Scan(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Examples_AreAllListed()
    {
        // An example missing from the lists above would look covered and check nothing.
        typeof(ServiceListScanTests).GetNestedTypes(BindingFlags.NonPublic)
            .Where(t => t.IsAssignableTo(typeof(IExample)) && t != typeof(IExample))
            .Should().BeEquivalentTo([.. Correct, .. Incorrect.Select(i => i.Example), .. NotUses]);
    }
}
