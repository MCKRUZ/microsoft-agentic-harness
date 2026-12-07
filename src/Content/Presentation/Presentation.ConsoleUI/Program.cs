using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Presentation.Common.Extensions;
using Presentation.ConsoleUI.Examples;

namespace Presentation.ConsoleUI;

/// <summary>
/// Entry point for the Agentic Harness Console UI.
/// </summary>
/// <remarks>
/// <para><b>Command-line arguments:</b></para>
/// <list type="bullet">
///   <item><c>--example research</c> — Run the research agent demo non-interactively</item>
///   <item><c>--example orchestrator</c> — Run the orchestrator demo non-interactively</item>
///   <item><c>--example mcp-tools</c> — Run the MCP tools discovery demo non-interactively</item>
///   <item><c>--example tool-converter</c> — Run the tool converter demo non-interactively</item>
///   <item><c>--example persistent-agent</c> — Run the persistent agent demo non-interactively</item>
///   <item><c>--example a2a</c> — Run the A2A agent-to-agent demo non-interactively</item>
///   <item><c>--example a2a-sre-workspace</c> — Run the A2A SRE-to-workspace demo non-interactively</item>
///   <item><c>--example magentic</c> — Run the Magentic orchestration demo non-interactively</item>
///   <item><c>--example skill-training</c> — Run the skill-training (SkillOpt) demo non-interactively</item>
///   <item><c>--example setup-secrets</c> — Run the user secrets setup wizard</item>
///   <item><c>--example optimize</c> — Run the meta-harness optimization loop</item>
///   <item>(no args) — Interactive menu mode</item>
/// </list>
/// </remarks>
public class Program
{
	public static async Task Main(string[] args)
	{
		var services = new ServiceCollection();

		// Register all layers: Domain, Application, Infrastructure, Presentation
		// HealthChecks UI disabled — requires a web server (IServer)
		services.GetServices(includeHealthChecksUI: false);
		AddConsoleServices(services);

		// `await using` guarantees the container (and every IDisposable/IAsyncDisposable
		// singleton it owns — named-pipe logger provider, JSONL audit writers, EF Core
		// resources) is flushed and disposed on exit, mirroring Presentation.EvalRunner.
		// BuildValidatedServiceProvider enables ValidateScopes + ValidateOnBuild (audit H2).
		await using var serviceProvider = services.BuildValidatedServiceProvider();

		// Track only the services we actually started so a mid-startup failure on service N
		// doesn't leave us calling StopAsync on services that never started.
		var allHostedServices = serviceProvider.GetServices<IHostedService>().ToList();
		var startedHostedServices = new List<IHostedService>(allHostedServices.Count);

		// Bound the shutdown wait so a hung hosted service can't pin the process forever.
		var shutdownTimeout = TimeSpan.FromSeconds(15);

		try
		{
			// Start hosted services (skill seeding, etc.) — required because the console app
			// doesn't use IHost which would start (and later stop) them automatically.
			foreach (var hostedService in allHostedServices)
			{
				await hostedService.StartAsync(CancellationToken.None);
				startedHostedServices.Add(hostedService);
			}

			// The scope is disposed at the end of this block, so its scoped services are
			// released before the hosted services below stop.
			var (sessionScope, app) = await OpenSessionAsync(serviceProvider);
			await using (sessionScope)
			{
				// Route based on command-line arguments
				if (args.Length >= 2 && args[0].Equals("--example", StringComparison.OrdinalIgnoreCase))
				{
					await app.RunExampleAsync(args[1]);
				}
				else
				{
					await app.RunAsync();
				}
			}
		}
		finally
		{
			// Gracefully stop background services so in-flight work drains and buffered state
			// (retry-queue requests, audit writes) is flushed before the provider is disposed.
			using var stopCts = new CancellationTokenSource(shutdownTimeout);
			foreach (var hostedService in startedHostedServices)
			{
				try { await hostedService.StopAsync(stopCts.Token); }
				catch { /* best-effort; we're shutting down */ }
			}
		}
	}

	/// <summary>
	/// Registers the console's own services: every example and the <see cref="App"/> menu that runs them.
	/// </summary>
	/// <param name="services">A collection that already holds the solution's services
	/// (<c>GetServices</c> or <c>BuildGlobalSolutionServices</c>).</param>
	/// <remarks>
	/// Kept apart from <see cref="Main"/> so the composition tests build the graph the console runs.
	/// A new example is registered here and injected into <see cref="App"/>.
	/// </remarks>
	internal static void AddConsoleServices(IServiceCollection services)
	{
		services.AddTransient<ResearchAgentExample>();
		services.AddTransient<OrchestratorExample>();
		services.AddTransient<McpToolsExample>();
		services.AddTransient<ToolConverterExample>();
		services.AddTransient<PersistentAgentExample>();
		services.AddTransient<A2AExample>();
		services.AddTransient<SetupSecretsExample>();
		services.AddTransient<OptimizeExample>();
		services.AddTransient<RagPipelineExample>();
		services.AddTransient<KnowledgeGraphMemoryExample>();
		services.AddTransient<KnowledgeGraphComplianceExample>();
		services.AddTransient<GovernanceSanitizationExample>();
		services.AddTransient<EscalationApprovalsExample>();
		services.AddTransient<SkillsDiscoveryExample>();
		services.AddTransient<DriftDetectionExample>();
		services.AddTransient<LearningsLogExample>();
		services.AddTransient<ObservabilityBudgetExample>();
		services.AddTransient<MultiSourceRetrievalExample>();
		services.AddTransient<SandboxCapabilitiesExample>();
		services.AddTransient<PipelineBehaviorsExample>();
		services.AddTransient<SkillTrainingExample>();
		services.AddTransient<MagenticOrchestrationExample>();
		services.AddTransient<A2ASreToWorkspaceExample>();
		services.AddTransient<App>();
	}

	/// <summary>
	/// Opens the console session's service scope and resolves the <see cref="App"/> inside it.
	/// </summary>
	/// <param name="rootProvider">The console's root service provider.</param>
	/// <returns>The session scope, which the caller disposes when the session ends, and the
	/// <see cref="App"/> resolved from it.</returns>
	/// <remarks>
	/// <para>
	/// <see cref="App"/> injects every example, and some examples need scoped services (the knowledge-graph
	/// memory, for one). The root provider is built with <c>ValidateScopes</c>, so it refuses to hand out a
	/// scoped service, and resolving <see cref="App"/> from the root crashed the console at startup. One scope
	/// spans the whole session, so a scoped service lives as long as the menu does, as it did before scope
	/// validation was switched on. An example that holds an <see cref="IServiceProvider"/> receives this
	/// scope's provider, so its later lookups resolve inside the session too.
	/// </para>
	/// <para>
	/// If resolving <see cref="App"/> fails, the scope is disposed before the exception propagates.
	/// </para>
	/// </remarks>
	internal static async Task<(AsyncServiceScope Scope, App App)> OpenSessionAsync(IServiceProvider rootProvider)
	{
		var scope = rootProvider.CreateAsyncScope();
		try
		{
			return (scope, scope.ServiceProvider.GetRequiredService<App>());
		}
		catch
		{
			await scope.DisposeAsync();
			throw;
		}
	}
}
