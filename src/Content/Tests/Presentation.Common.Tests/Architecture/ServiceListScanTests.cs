using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Tests.Common;
using Xunit;

namespace Presentation.Common.Tests.Architecture;

/// <summary>
/// <see cref="ServiceListScan"/> reports each way of reading a service list as registered, and accepts the correct ones.
/// </summary>
/// <remarks>
/// Production code has no incorrect use, and no lookup of any kind, for the scan to find. These compiled examples are
/// what show that it would report one, and that it accepts correct code.
/// </remarks>
public sealed class ServiceListScanTests
{
    private interface IStore;

    private interface IOther;

    private static class Required
    {
        public static IReadOnlyList<IStore> Distinct(IEnumerable<IStore> stores, bool keep = true) =>
            keep ? stores.ToList() : stores.Distinct().ToList();

        public static IReadOnlyList<IStore> NotThisOne(IEnumerable<IStore> stores) => stores.ToList();
    }

    private static readonly Lazy<IReadOnlyList<ServiceListScan.Use>> Uses = new(() => ServiceListScan.Scan(
        [typeof(ServiceListScanTests).Assembly.Location],
        new Dictionary<string, string> { [typeof(IStore).FullName!] = typeof(Required).FullName + "::Distinct" },
        new HashSet<string> { "System.Linq.Enumerable", typeof(Harmless).FullName! }));

    private static IReadOnlyList<ServiceListScan.Use> UsesIn(Type example) => Uses.Value
        .Where(u => u.Method.StartsWith(example.FullName + "::", StringComparison.Ordinal)
            || u.Method.StartsWith(example.FullName + "+", StringComparison.Ordinal))
        .ToList();

    private static readonly Type[] Correct =
    [
        typeof(ParameterPassedStraight), typeof(ParameterNullCheckedFirst), typeof(StaticParameterPassedStraight),
        typeof(LateParameterPassedStraight), typeof(LookupPassedStraight), typeof(EnumerableLookupPassedStraight),
    ];

    private static readonly Type[] Incorrect =
    [
        typeof(ParameterStored), typeof(ParameterEnumerated), typeof(ParameterQueried), typeof(ParameterPassedAndRead),
        typeof(ParameterCapturedByALambda), typeof(ParameterOfALambda), typeof(ParameterOfAnAsyncMethod),
        typeof(ParameterOfAnIterator), typeof(ParameterReadThroughItsAddress), typeof(ParameterCoalesced),
        typeof(LateParameterStored), typeof(PrimaryConstructorParameter), typeof(RecordProperty),
        typeof(ParameterInsideAnotherType), typeof(ParameterPassedToTheWrongMethod), typeof(LookupStored),
        typeof(EnumerableLookupRead), typeof(KeyedLookupRead), typeof(SingleLookup), typeof(LookupByTypeof),
        typeof(LookupByTypeofTheList), typeof(LookupThroughAGenericMethod), typeof(LookupThroughAGenericType),
        typeof(LookupAsADelegate),
    ];

    private static readonly Type[] NotUses =
        [typeof(ReadsTheResult), typeof(OtherService), typeof(GenericCallThatCannotResolve)];

    public static TheoryData<Type> CorrectUses() => [.. Correct];

    public static TheoryData<Type> IncorrectUses() => [.. Incorrect];

    public static TheoryData<Type> CodeWithoutAUse() => [.. NotUses];

    [Theory]
    [MemberData(nameof(CorrectUses))]
    public void Scan_ListPassedStraightToTheRequiredMethod_IsAUseWithoutAProblem(Type example)
    {
        UsesIn(example).Should().ContainSingle().Which.Problem.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(IncorrectUses))]
    public void Scan_ListReadAnyOtherWay_IsAProblem(Type example)
    {
        UsesIn(example).Should().Contain(u => u.Problem != null);
    }

    [Theory]
    [MemberData(nameof(CodeWithoutAUse))]
    public void Scan_CodeThatDoesNotObtainTheList_IsNotAUse(Type example)
    {
        UsesIn(example).Should().BeEmpty();
    }

    [Fact]
    public void Examples_AreAllListed()
    {
        // An example missing from the lists above would look covered and check nothing.
        typeof(ServiceListScanTests).GetNestedTypes(System.Reflection.BindingFlags.NonPublic)
            .Where(t => t.IsAssignableTo(typeof(IExample)) && t != typeof(IExample))
            .Should().BeEquivalentTo([.. Correct, .. Incorrect, .. NotUses]);
    }

    private interface IExample;

    private sealed class ParameterPassedStraight(IEnumerable<IStore> stores) : IExample
    {
        public IReadOnlyList<IStore> Stores { get; } = Required.Distinct(stores);
    }

    private sealed class ParameterNullCheckedFirst : IExample
    {
        public ParameterNullCheckedFirst(IEnumerable<IStore> stores)
        {
            ArgumentNullException.ThrowIfNull(stores);
            Count = Required.Distinct(stores, keep: false).Where(s => s is not null).Count();
        }

        public int Count { get; }
    }

    private sealed class StaticParameterPassedStraight : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => Required.Distinct(stores).Count;
    }

    private sealed class LateParameterPassedStraight : IExample
    {
        public static int Count(int a, int b, int c, int d, int e, IEnumerable<IStore> stores) =>
            a + b + c + d + e + Required.Distinct(stores).Count;
    }

    private sealed class LookupPassedStraight : IExample
    {
        public static int Count(IServiceProvider services) => Required.Distinct(services.GetServices<IStore>()).Count;
    }

    private sealed class EnumerableLookupPassedStraight : IExample
    {
        public static int Count(IServiceProvider services) =>
            Required.Distinct(services.GetRequiredService<IEnumerable<IStore>>()).Count;
    }

    private sealed class ParameterStored : IExample
    {
        private readonly IEnumerable<IStore> _stores;

        public ParameterStored(IEnumerable<IStore> stores) => _stores = stores;

        public int Count => Required.Distinct(_stores).Count;
    }

    private sealed class ParameterEnumerated : IExample
    {
        public static int Count(IEnumerable<IStore> stores)
        {
            var count = 0;
            foreach (var _ in stores)
                count++;
            return count;
        }
    }

    private sealed class ParameterQueried : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => stores.OfType<IDisposable>().Count();
    }

    private sealed class ParameterPassedAndRead : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => Required.Distinct(stores).Count + stores.Count();
    }

    private sealed class ParameterCapturedByALambda : IExample
    {
        public static Func<int> Count(IEnumerable<IStore> stores) => () => stores.Count();
    }

    private sealed class ParameterOfALambda : IExample
    {
        public static Func<IEnumerable<IStore>, int> Count() => stores => stores.Count();
    }

    private sealed class ParameterOfAnAsyncMethod : IExample
    {
        public static async Task<int> CountAsync(IEnumerable<IStore> stores)
        {
            await Task.Yield();
            return stores.Count();
        }
    }

    private sealed class ParameterOfAnIterator : IExample
    {
        public static IEnumerable<string?> Names(IEnumerable<IStore> stores)
        {
            foreach (var store in stores)
                yield return store.ToString();
        }
    }

    private sealed class ParameterReadThroughItsAddress : IExample
    {
        // Reads the list only through its address, so nothing else here can be what the scan reports.
        public static int Count(IEnumerable<IStore> stores)
        {
            ref var address = ref stores;
            return address.Count();
        }
    }

    private sealed class ParameterCoalesced : IExample
    {
        public static int Count(IEnumerable<IStore>? stores) => Required.Distinct(stores ?? []).Count;
    }

    private sealed class LateParameterStored : IExample
    {
        private readonly IEnumerable<IStore> _stores;

        public LateParameterStored(int a, int b, int c, int d, IEnumerable<IStore> stores)
        {
            Sum = a + b + c + d;
            _stores = stores;
        }

        public int Sum { get; }

        public int Count => Required.Distinct(_stores).Count;
    }

    private sealed class PrimaryConstructorParameter(IEnumerable<IStore> stores) : IExample
    {
        public int Count() => Required.Distinct(stores).Count;
    }

    private sealed record RecordProperty(IEnumerable<IStore> Stores) : IExample;

    private sealed class ParameterInsideAnotherType : IExample
    {
        public static int Count(Lazy<IEnumerable<IStore>> stores) => Required.Distinct(stores.Value).Count;
    }

    private sealed class ParameterPassedToTheWrongMethod : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => Required.NotThisOne(stores).Count;
    }

    private sealed class LookupStored : IExample
    {
        public static int Count(IServiceProvider services)
        {
            var stores = services.GetServices<IStore>();
            return stores.Count() + Required.Distinct(stores).Count;
        }
    }

    private sealed class EnumerableLookupRead : IExample
    {
        public static int Count(IServiceProvider services) => services.GetService<IEnumerable<IStore>>()!.Count();
    }

    private sealed class KeyedLookupRead : IExample
    {
        public static int Count(IServiceProvider services) => services.GetKeyedServices<IStore>("key").Count();
    }

    private sealed class SingleLookup : IExample
    {
        public static bool IsDisposable(IServiceProvider services) => services.GetRequiredService<IStore>() is IDisposable;
    }

    private sealed class LookupByTypeof : IExample
    {
        public static int Count(IServiceProvider services) => services.GetServices(typeof(IStore)).Count();
    }

    private sealed class LookupByTypeofTheList : IExample
    {
        public static object? Find(IServiceProvider services) => services.GetService(typeof(IEnumerable<IStore>));
    }

    private sealed class LookupThroughAGenericMethod : IExample
    {
        public static int Count(IServiceProvider services) => All<IStore>(services).Count;

        private static List<T> All<T>(IServiceProvider services) => services.GetServices<T>().ToList();
    }

    private sealed class Resolver<T>(IServiceProvider services)
    {
        public List<T> All() => services.GetServices<T>().ToList();
    }

    private sealed class LookupThroughAGenericType : IExample
    {
        public static int Count(IServiceProvider services) => new Resolver<IStore>(services).All().Count;
    }

    private sealed class LookupAsADelegate : IExample
    {
        public static Func<IEnumerable<IStore>> Later(IServiceProvider services) => services.GetServices<IStore>;
    }

    private static class Harmless
    {
        public static string Name<T>() => nameof(T);
    }

    private sealed class ReadsTheResult : IExample
    {
        public static int Count(IReadOnlyList<IStore> stores)
        {
            var count = 0;
            foreach (var _ in stores.Where(s => s is not null))
                count++;
            return count + new List<IStore>(stores).Count;
        }
    }

    private sealed class OtherService : IExample
    {
        public static int Count(IServiceProvider services, IEnumerable<IOther> others) =>
            others.Count() + services.GetServices<IOther>().Count() + typeof(IOther).Name.Length;
    }

    private sealed class GenericCallThatCannotResolve : IExample
    {
        public static string Name() => Harmless.Name<IStore>();
    }
}
