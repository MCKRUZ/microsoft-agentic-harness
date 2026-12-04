using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Application.AI.Common.Evaluation.Interfaces;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.Tools;
using Application.AI.Common.Services.Tools;
using Domain.Common.Config;
using Infrastructure.AI.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Presentation.Common.Extensions;

// Starts the same services as the eval program, under the same environment, and reports what they really loaded.
// It calls no model and never prints a key. The report is the last line of output.
// Usage: Inspector <agent-id> [--probe PATH]... [--dataset PATH]...
var agentId = args[0];
var options = args[1..].Chunk(2).ToLookup(pair => pair[0], pair => pair[1]);

var services = new ServiceCollection();
services.GetServices(includeHealthChecksUI: false);
services.AddEvaluationDependencies();
await using var provider = services.BuildValidatedServiceProvider();

var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
var config = provider.GetRequiredService<IOptionsMonitor<AppConfig>>().CurrentValue;
var agent = provider.GetRequiredService<IAgentMetadataRegistry>().TryGet(agentId);
var skill = provider.GetRequiredService<ISkillMetadataRegistry>().TryGet(agentId);

Console.WriteLine();
Console.WriteLine(new JsonObject
{
    ["agent"] = JsonSerializer.SerializeToNode(agent, json),
    ["skill"] = JsonSerializer.SerializeToNode(skill, json),
    ["config"] = DescribeConfig(),
    ["probes"] = await ProbeAsync(options["--probe"]),
    ["datasets"] = await LoadAsync(options["--dataset"]),
    ["screens"] = await ScreenAsync(options["--screen"]),
}.ToJsonString());
return 0;

JsonObject DescribeConfig()
{
    var framework = config.AI.AgentFramework;
    var exporters = config.Observability.Exporters;
    var price = config.Observability.LlmPricing.Models.LastOrDefault(m => m.Name == framework.DefaultDeployment);
    return new JsonObject
    {
        ["client_type"] = framework.ClientType.ToString(),
        ["model"] = framework.DefaultDeployment,
        ["endpoint"] = framework.Endpoint,
        ["has_key"] = !string.IsNullOrEmpty(framework.ApiKey),
        ["allowed_base_paths"] = JsonSerializer.SerializeToNode(config.Infrastructure.FileSystem.AllowedBasePaths),
        ["logs"] = config.Logging.LogsBasePath,
        ["prompt_caching"] = framework.EnablePromptCaching,
        ["classification_mode"] = config.AI.Governance.DataClassification.Mode.ToString(),
        ["skill_evidence"] = config.AI.SkillEvidence.Enabled,
        ["price"] = JsonSerializer.SerializeToNode(price),
        ["scans_manifests"] = config.AI.Governance.EnableMcpSecurity,
        ["mcp_servers"] = JsonSerializer.SerializeToNode(
            config.AI.McpServers.Servers.Where(s => s.Value.Enabled).Select(s => s.Key)),
        ["exporters"] = JsonSerializer.SerializeToNode(new[]
        {
            exporters.Otlp.Enabled ? "otlp" : null,
            exporters.AzureMonitor.Enabled ? "azure-monitor" : null,
            exporters.Prometheus.Enabled ? "prometheus" : null,
            exporters.Agent365.Enabled ? "agent365" : null,
            config.Observability.Logs.OtelExportEnabled ? "otel-logs" : null,
        }.Where(name => name is not null)),
    };
}

async Task<JsonObject> ProbeAsync(IEnumerable<string> paths)
{
    var files = provider.GetRequiredService<IFileSystemService>();
    var results = new JsonObject();
    foreach (var path in paths)
    {
        try
        {
            await files.ReadFileAsync(path);
            results[path] = "readable";
        }
        catch (Exception ex)
        {
            results[path] = ex.GetType().Name;
        }
    }

    return results;
}

// Runs each request through the real file tool, then through the filters every tool result passes before the agent
// sees it. Returns both texts so the caller can check what the agent would really see. Calls no model.
async Task<JsonObject> ScreenAsync(IEnumerable<string> paths)
{
    var tool = KeyedToolResolution.Resolve(provider, "file_system", out var error)
        ?? throw new InvalidOperationException("The file tool could not be built.", error);
    var sanitizer = provider.GetRequiredService<ICompositeResponseSanitizer>();
    var results = new JsonObject();
    foreach (var path in paths)
    {
        var requests = JsonSerializer.Deserialize<ScreenRequest[]>(await File.ReadAllTextAsync(path), json)!;
        foreach (var request in requests)
        {
            var result = await tool.ExecuteAsync(request.Operation, request.Parameters.ToDictionary(
                p => p.Key, p => (object?)p.Value));
            var raw = result.Success ? result.Output ?? string.Empty : "Error: " + result.Error;
            results[request.Id] = new JsonObject
            {
                ["ok"] = result.Success,
                ["raw"] = raw,
                ["screened"] = sanitizer.Sanitize(raw, "file_system").SanitizedContent,
            };
        }
    }

    return results;
}

async Task<JsonObject> LoadAsync(IEnumerable<string> paths)
{
    var loader = provider.GetServices<IEvalDatasetLoader>().First(l => l.Extensions.Contains("yaml"));
    var results = new JsonObject();
    foreach (var path in paths)
        results[path] = JsonSerializer.SerializeToNode(await loader.LoadAsync(path, CancellationToken.None), json);

    return results;
}

/// <summary>One file-tool call to screen, as the model would make it.</summary>
internal sealed record ScreenRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("parameters")] Dictionary<string, string> Parameters);
