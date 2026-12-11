using FluentAssertions;
using Infrastructure.AI.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Infrastructure.AI.Tests.Persistence;

/// <summary>
/// Tests for <see cref="AgentSessionStoreServiceCollectionExtensions.AddFileAgentSessionStore"/>: the store FoundryHost
/// takes from its container must come with the sweep that expires its files, or the files are kept forever (#901).
/// </summary>
public sealed class AgentSessionStoreServiceCollectionExtensionsTests
{
    [Fact]
    public void AddFileAgentSessionStore_RegistersTheStoreAtItsRoot_AndTheRetentionSweep()
    {
        var root = Path.Combine(Path.GetTempPath(), "agent-sessions-registration");
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddFileAgentSessionStore(root);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<FileAgentSessionStore>().RootDirectory.Should().Be(Path.GetFullPath(root));
        services.Should().ContainSingle(d => d.ServiceType == typeof(FileAgentSessionStore))
            .Which.Lifetime.Should().Be(ServiceLifetime.Singleton);
        services.Should().ContainSingle(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(AgentSessionRetentionService));
    }
}
