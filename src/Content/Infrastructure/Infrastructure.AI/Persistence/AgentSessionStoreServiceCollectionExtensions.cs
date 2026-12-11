using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Persistence;

/// <summary>
/// Registers <see cref="FileAgentSessionStore"/> together with the sweep that expires its files, so a host that takes the
/// store from its container also gets the retention period.
/// </summary>
public static class AgentSessionStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="FileAgentSessionStore"/> rooted at <paramref name="rootDirectory"/>, and the
    /// background sweep that deletes its files after <c>AppConfig:AI:Conversations:AgentSessionRetention</c>.
    /// </summary>
    /// <remarks>
    /// The sweep is a hosted service, so it runs only in a host that starts the container's hosted services. Resolve the
    /// store from the same container and hand it to the framework's hosting call.
    /// </remarks>
    /// <param name="services">The service collection to add to.</param>
    /// <param name="rootDirectory">The directory session files are written to.</param>
    /// <returns>The same service collection, for chaining.</returns>
    public static IServiceCollection AddFileAgentSessionStore(this IServiceCollection services, string rootDirectory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        services.AddSingleton(provider =>
            new FileAgentSessionStore(rootDirectory, provider.GetRequiredService<ILogger<FileAgentSessionStore>>()));
        services.AddHostedService<AgentSessionRetentionService>();
        return services;
    }
}
