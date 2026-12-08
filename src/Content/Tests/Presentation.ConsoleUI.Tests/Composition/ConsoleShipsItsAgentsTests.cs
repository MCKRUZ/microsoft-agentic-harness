using Domain.Common.Config;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Tests.Common;
using Xunit;

namespace Presentation.ConsoleUI.Tests.Composition;

/// <summary>
/// Pins that the console's shipped settings point at an agents folder its build output contains. Before, the console
/// had no agents path and did not copy the repo's agents, so the research and orchestrator examples failed with
/// "Agent '...' was not found".
/// </summary>
/// <remarks>
/// Same shape as the EvalRunner's <c>EvalRunnerShipsItsAgentsTests</c> (#1071). The configured paths are resolved
/// against this test's own output folder, which receives the console's content items through the project reference,
/// as the console's own output does.
/// </remarks>
public sealed class ConsoleShipsItsAgentsTests
{
    [Theory]
    [InlineData("research-agent")]
    [InlineData("orchestrator-agent")]
    public void ShippedSettings_AgentsPath_HoldsTheExamplesAgent(string agentName)
    {
        var paths = ShippedConfig().AI.Agents.AllPaths.Select(ResolveAgainstOutput).ToList();

        paths.Should().NotBeEmpty("the research and orchestrator examples look their agents up by name");
        paths.Should().Contain(path => File.Exists(Path.Combine(path, agentName, "AGENT.md")));
    }

    private static AppConfig ShippedConfig()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(RepoRoot.Combine("src", "Content", "Presentation", "Presentation.ConsoleUI", "appsettings.json"))
            .Build();

        return configuration.GetSection("AppConfig").Get<AppConfig>()
            ?? throw new InvalidOperationException("The console's appsettings.json has no AppConfig section.");
    }

    private static string ResolveAgainstOutput(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(path, AppContext.BaseDirectory);
}
