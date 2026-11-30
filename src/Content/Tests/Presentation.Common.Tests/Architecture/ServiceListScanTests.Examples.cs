using Microsoft.Extensions.DependencyInjection;

namespace Presentation.Common.Tests.Architecture;

// The compiled examples the scan is tested against. They are never run.
public sealed partial class ServiceListScanTests
{
    private interface IStore;

    private interface IOther;

    private static class Required
    {
        public static IReadOnlyList<IStore> Distinct(IEnumerable<IStore> stores, bool keep = true) =>
            keep ? stores.ToList() : stores.Distinct().ToList();

        public static IReadOnlyList<IStore> NotThisOne(IEnumerable<IStore> stores) => stores.ToList();

        public static class Nested
        {
            public static int Distinct(IEnumerable<IStore> stores) => stores.Count();
        }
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

        public static int CountArray(IStore[] stores) => stores.Length;

        public static int CountSpan(IStore first, IStore second)
        {
            ReadOnlySpan<IStore> stores = [first, second];
            return stores.Length;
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

    private static class Namesake
    {
        public static int Distinct(IEnumerable<IStore> stores) => stores.Count();
    }

    private interface ICensus;

    private sealed class Census<T>(IEnumerable<T> items) : ICensus
    {
        public int Count => items.Count();
    }

    private static class Shared<T>
    {
        public static readonly List<T> Items = [];
    }

    private sealed class ResultInACollectionExpression(IEnumerable<IStore> stores) : IExample
    {
        public IReadOnlyList<IStore> Stores { get; } = [.. Required.Distinct(stores)];
    }

    private sealed class ResultInAnAnonymousType : IExample
    {
        public static int Count(IEnumerable<IStore> stores) =>
            Required.Distinct(stores).Select(s => new { Store = s }).Count(x => x.Store is IDisposable);
    }

    private sealed class ResultAwaited : IExample
    {
        public static Task<IReadOnlyList<IStore>> Load(IEnumerable<IStore> stores) => Task.FromResult(Required.Distinct(stores));

        public static async Task<int> CountAsync(Task<IReadOnlyList<IStore>> loading) =>
            (await loading).Count + Array.Empty<IStore>().Length;
    }

    private sealed class LookupInAnExpressionTree : IExample
    {
        public static System.Linq.Expressions.Expression<Func<IServiceProvider, object>> Find() =>
            services => services.GetServices<IStore>();
    }

    private sealed class ParameterPassedWithText : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => CountOf(stores, nameof(stores));

        private static int CountOf(object stores, string name) => stores.GetHashCode() + name.Length;
    }

    private sealed class ParameterPassedToANamesake : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => Namesake.Distinct(stores);
    }

    private sealed class ParameterPassedToANestedNamesake : IExample
    {
        public static int Count(IEnumerable<IStore> stores) => Required.Nested.Distinct(stores);
    }

    private sealed class RegistrationOfAGenericReader : IExample
    {
        public static void Add(IServiceCollection services) => services.AddScoped<ICensus, Census<IStore>>();
    }

    private sealed class DescriptorOfAGenericReader : IExample
    {
        public static ServiceDescriptor Create() => ServiceDescriptor.Scoped<ICensus, Census<IStore>>();
    }

    private sealed class ParameterReadInANullCheck : IExample
    {
        public static void Check(object other, IEnumerable<IStore> stores) =>
            ArgumentNullException.ThrowIfNull(other, stores.ToString());
    }

    private sealed class ParameterOfAGenericWrapper : IExample
    {
        public static object Keep(Census<IStore> stores) => stores;
    }

    private sealed class Filtered<T>(IEnumerable<T> items) : List<T>(items.Where(i => i is IDisposable));

    private sealed class FilteredParameterPassedStraight : IExample
    {
        public static int Count(Filtered<IStore> stores) => Required.Distinct(stores).Count;
    }

    private sealed class FilteredLookupPassedStraight : IExample
    {
        public static int Count(IServiceProvider services) =>
            Required.Distinct(services.GetRequiredService<Filtered<IStore>>()).Count;
    }

    private sealed class FilteringMethodPassedStraight : IExample
    {
        public static int Count(IServiceProvider services) => Required.Distinct(Disposable<IStore>(services)).Count;

        private static IEnumerable<T> Disposable<T>(IServiceProvider services) =>
            services.GetServices<T>().Where(s => s is IDisposable);
    }

    private sealed class FieldOfAGenericType : IExample
    {
        public static int Count() => Shared<IStore>.Items.GetHashCode();
    }

    private sealed record HarmlessResult<T>(T Value);

    private sealed class GenericTypeThatCannotResolve : IExample
    {
        public static bool IsDisposable(HarmlessResult<IStore> result) => result.Value is IDisposable;
    }
}
