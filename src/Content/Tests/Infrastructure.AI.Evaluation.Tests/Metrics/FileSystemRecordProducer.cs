using System.Reflection;
using System.Text.Json;
using Application.AI.Common.Helpers;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Models.Conversations;
using Application.AI.Common.Services;
using Application.AI.Common.Services.Tools;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.MetaHarness;
using Infrastructure.AI.Governance;
using Infrastructure.AI.Security;
using Infrastructure.AI.Telemetry.Redaction;
using Infrastructure.AI.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Infrastructure.AI.Evaluation.Tests.Metrics;

/// <summary>
/// Produces <see cref="ToolExchange"/>s by running the real <c>file_system</c> tool through the real converter and
/// transcript extractor, so metric tests use the shape the turn handler really captures. <see cref="Saved"/> gives the
/// saved record for the same call, made with the real filters, including the damage they do.
/// </summary>
internal sealed class FileSystemRecordProducer : IDisposable
{
    private static readonly Type GovernedType = typeof(AIToolConverter).Assembly
        .GetType("Application.AI.Common.Services.Tools.GovernedAIFunction", throwOnError: true)!;

    private static readonly MethodInfo UnwrapMethod =
        GovernedType
            .GetMethod("Unwrap", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("GovernedAIFunction.Unwrap moved; update this producer to match.");

    private readonly AIFunction _function;

    /// <summary>Creates a sandbox holding one module and a tool confined to it.</summary>
    /// <param name="moreBaseFolders">
    /// Folders beside <see cref="Root"/>, by name, that the tool may also use. They come after it, as a host adds its
    /// logs folder after the configured ones.
    /// </param>
    public FileSystemRecordProducer(params string[] moreBaseFolders)
    {
        Parent = Directory.CreateTempSubdirectory("grounded-answer-").FullName;
        Root = Path.Combine(Parent, "root");
        Directory.CreateDirectory(Path.Combine(Root, "src", "Orders"));
        File.WriteAllText(Path.Combine(Root, "src", "Orders", "OrderLimits.cs"),
            "public static class OrderLimits\n{\n    public const int MaxItems = 417; // it's <fixed>\n}\n");
        File.WriteAllText(Path.Combine(Root, "src", "Orders", "Other.cs"), "public class Other { }\n");
        File.WriteAllText(Path.Combine(Parent, "outside.txt"), "secret");

        var bases = moreBaseFolders.Select(name => Directory.CreateDirectory(Path.Combine(Parent, name)).FullName);
        Service = new FileSystemService(NullLogger<FileSystemService>.Instance, [Root, .. bases]);
        _function = (AIFunction)new AIToolConverter(NullLogger<AIToolConverter>.Instance).Convert(
            new FileSystemTool(Service))!;
    }

    /// <summary>The file service the tool uses, for a metric that must resolve paths as the tool does.</summary>
    public FileSystemService Service { get; }

    /// <summary>The real treatment for saved records, with the real filters.</summary>
    public ToolCallReplayTreatment Treatment { get; } = CreateTreatment();

    /// <summary>The folder that contains both the sandbox and one file outside it.</summary>
    public string Parent { get; }

    /// <summary>The only folder the tool may touch.</summary>
    public string Root { get; }

    /// <summary>Wraps the real tool as the harness does for an agent, so a turn's filters run on its results.</summary>
    public AIFunction CreateGovernedFunction() =>
        (AIFunction)GovernedType.GetConstructors().Single().Invoke([_function, null, null, null, null, false]);

    /// <summary>The real filters for what a tool returns to the agent.</summary>
    public static ICompositeResponseSanitizer CreateSanitizer() => new ServiceCollection()
        .AddLogging()
        .AddGovernanceDependencies(new GovernanceConfig())
        .BuildServiceProvider()
        .GetRequiredService<ICompositeResponseSanitizer>();

    /// <summary>Runs one call and returns it as captured at the given position in the turn.</summary>
    public async Task<ToolExchange> CallAsync(int ordinal, string operation, object? parameters = null)
    {
        var arguments = new Dictionary<string, object?> { ["operation"] = JsonSerializer.SerializeToElement(operation) };
        if (parameters is not null)
            arguments["parametersJson"] = JsonSerializer.SerializeToElement(parameters);

        var raw = await _function.InvokeAsync(new AIFunctionArguments(arguments));
        return Record(ordinal, arguments, UnwrapMethod.Invoke(null, [raw]));
    }

    /// <summary>Records a call whose result is supplied, for outcomes the tool itself cannot produce.</summary>
    public static ToolExchange Record(
        int ordinal, Dictionary<string, object?> arguments, object? result, string toolName = FileSystemTool.ToolName)
    {
        var callId = $"call_{ordinal}";
        ChatMessage[] messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent(callId, toolName, arguments)]),
            new(ChatRole.Tool, [new FunctionResultContent(callId, result)])
        ];

        return ToolCallTranscriptExtractor.Extract(messages, NullLogger.Instance).Single() with { RoundOrdinal = ordinal };
    }

    /// <summary>The record the turn handler would save for a captured call.</summary>
    public ToolCallRecord Saved(ToolExchange exchange) => new(
        exchange.ToolName,
        exchange.ArgsJson is null ? null : Treatment.Treat(exchange.ArgsJson, exchange.ToolName),
        exchange.HasResult
            ? Treatment.Treat(exchange.ResultText ?? string.Empty, exchange.ToolName)
            : Treatment.NoResultPlaceholder,
        DurationMs: 0,
        CallId: exchange.CallId,
        RoundOrdinal: exchange.RoundOrdinal);

    /// <summary>Deletes the temporary folder this instance created.</summary>
    public void Dispose() => Directory.Delete(Parent, recursive: true);

    private static ToolCallReplayTreatment CreateTreatment()
    {
        var config = new AppConfig();

        return new ToolCallReplayTreatment(
            CreateSanitizer(), new DefaultContentRedactionFilter(),
            new PatternSecretRedactor(new MetaHarnessConfig().SecretsRedactionPatterns),
            Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == config),
            NullLogger<ToolCallReplayTreatment>.Instance);
    }
}
