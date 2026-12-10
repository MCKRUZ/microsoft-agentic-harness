using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Presentation.Common.Extensions;
using Presentation.Common.Startup;
using Xunit;

namespace Presentation.Common.Tests.Extensions;

/// <summary>
/// Proves that every AppConfig section with a FluentValidation config validator fails fast at
/// startup when the bound values are invalid, and that default (omitted) sections keep passing
/// so existing hosts boot unchanged.
/// </summary>
/// <remarks>
/// Regression guard for the Wave-2 audit finding "config validators are inert machinery":
/// the validators existed and were unit-tested, but nothing wired them into the options
/// pipeline, so invalid appsettings values started up silently. These tests exercise the
/// wiring itself — <c>RegisterConfigSections</c> → <see cref="IAsyncStartupValidator"/> — not the
/// individual validator rules (those have their own unit tests).
/// </remarks>
public class ConfigValidationStartupTests
{
    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        services.RegisterConfigSections(config);
        return services.BuildServiceProvider();
    }

    /// <summary>
    /// One obviously-invalid probe per validated config section. Each row violates an
    /// unconditional (or trivially armed) rule of the section's validator.
    /// </summary>
    public static TheoryData<string, Dictionary<string, string?>> InvalidSectionValues => new()
    {
        {
            "ContentSafetyConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:ContentSafety:Provider"] = "AzureAIContentSafety" }
        },
        {
            "AuditPseudonymKey",
            new Dictionary<string, string?> { ["AppConfig:AI:Audit:PseudonymKey"] = "too-short" }
        },
        {
            "PiiFilteringConfig",
            new Dictionary<string, string?> { ["AppConfig:Observability:PiiFiltering:HmacKey"] = "too-short" }
        },
        {
            "ResilienceConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:Resilience:Retry:BackoffType"] = "Bogus" }
        },
        {
            "DriftDetectionConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:DriftDetection:EwmaLambda"] = "0" }
        },
        {
            "LearningsConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:Learnings:FeedbackAlpha"] = "0" }
        },
        {
            "EscalationConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:Governance:Escalation:DefaultTimeoutAction"] = "NotAnAction" }
        },
        {
            // Enabled and EnablePromptInjectionDetection are independent (#386) — this combination is
            // valid now, so the probe uses an unconditional enum-sanity rule instead, mirroring the
            // other rows in this table.
            "GovernanceConfig",
            // A non-numeric string fails at config-binding time (InvalidOperationException, not
            // OptionsValidationException) — the enum converter only accepts a defined name or any
            // numeric value. "99" binds successfully to the undefined (ThreatLevel)99 and reaches
            // the validator's IsInEnum() rule, matching this table's other enum-sanity probes.
            new Dictionary<string, string?> { ["AppConfig:AI:Governance:McpToolBlockThreshold"] = "99" }
        },
        {
            "WorkMemoryConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:WorkMemory:StoreProvider"] = "not_a_provider" }
        },
        {
            "SkillEvidenceConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:SkillEvidence:TaskGistMaxChars"] = "0" }
        },
        {
            "HarmonicMemoryConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:HarmonicMemory:BatchAtSessionFlush"] = "true" }
        },
        {
            "LearningsRecallConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:LearningsRecall:MaxResults"] = "0" }
        },
        {
            "GitOpsConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:GitOps:Enabled"] = "true",
                ["AppConfig:AI:GitOps:ActiveController"] = "not-a-controller",
            }
        },
        {
            "IacConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Iac:Enabled"] = "true",
                ["AppConfig:AI:Iac:BlockingSeverity"] = "NotASeverity",
            }
        },
        {
            "DataClassificationConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Governance:DataClassification:Mode"] = "Audit",
                ["AppConfig:AI:Governance:DataClassification:ResultCacheTtl"] = "-00:05:00",
            }
        },
        {
            "ContentCaptureConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Telemetry:ContentCapture:Enabled"] = "true",
                ["AppConfig:AI:Telemetry:ContentCapture:RedactionCategories:0"] = "NotACategory",
            }
        },
        {
            // TokenBudget must be > 0 once the composer is enabled.
            "PromptCompositionConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:ContextManagement:PromptComposition:Enabled"] = "true",
                ["AppConfig:AI:ContextManagement:PromptComposition:TokenBudget"] = "0",
            }
        },
        {
            // A zero StreamReservationTtl sweeps every SSE reservation before the caller connects —
            // unconditional, so it fails startup regardless of whether the subsystem is enabled.
            "BundleExecutionConfig",
            new Dictionary<string, string?> { ["AppConfig:AI:BundleExecution:StreamReservationTtl"] = "00:00:00" }
        },
        {
            // Logs OTel export enabled with a MinExportLevel that is not a real LogLevel —
            // the rule is armed by OtelExportEnabled, so the host must refuse to start.
            "LogsConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:Observability:Logs:OtelExportEnabled"] = "true",
                ["AppConfig:Observability:Logs:MinExportLevel"] = "NotALevel",
            }
        },
        {
            // An enabled graph database naming a provider with no registered
            // IGraphDatabaseBackend used to compose cleanly and throw on first resolution
            // (the GraphRag DI landmine) — it must now refuse to start.
            "RagConfig",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Rag:GraphDatabase:Enabled"] = "true",
                ["AppConfig:AI:Rag:GraphDatabase:Provider"] = "neo4j",
            }
        },
        {
            // An Azure AI Search index whose endpoint was lost would make every erasure clear a placeholder and read
            // complete while the chunks stay in the real index (#1012); the host must refuse to start instead.
            "RagConfig (Azure AI Search without an endpoint)",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Rag:VectorStore:Provider"] = "azure_ai_search",
                ["AppConfig:AI:Rag:VectorStore:Endpoint"] = "",
            }
        },
        {
            // An endpoint with the provider left at the FAISS default: the index at it would never be searched or erased.
            "RagConfig (an endpoint without Azure AI Search)",
            new Dictionary<string, string?> { ["AppConfig:AI:Rag:VectorStore:Endpoint"] = "https://svc.search.windows.net" }
        },
        {
            // The audit archive is read as part of each audit chain (#416); one that is an audit log's own folder
            // would read the live files twice.
            "AIConfig (Audit.ArchivePath)",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Governance:AuditStoragePath"] = "data/audit",
                ["AppConfig:AI:Audit:ArchivePath"] = "data/audit",
            }
        },
        {
            // Corpus-graph indexing on ingest writes through IGraphRagService, which exists
            // only alongside the graph database backend — enabling one without the other
            // would silently skip the stage on every ingest.
            "RagConfig (IndexOnIngest)",
            new Dictionary<string, string?>
            {
                ["AppConfig:AI:Rag:GraphDatabase:Enabled"] = "false",
                ["AppConfig:AI:Rag:GraphRag:IndexOnIngest"] = "true",
            }
        },
    };

    [Theory]
    [MemberData(nameof(InvalidSectionValues))]
    public async Task RegisterConfigSections_InvalidSectionValue_FailsStartupValidation(
        string sectionLabel, Dictionary<string, string?> invalidSettings)
    {
        using var provider = BuildProvider(invalidSettings);

        // ValidateOnStart registers the IAsyncStartupValidator that hosts run at boot.
        // If this resolves to null, config validation is not wired at startup at all
        // (the original audit finding).
        var startupValidator = provider.GetService<IAsyncStartupValidator>();
        startupValidator.Should().NotBeNull(
            $"config validation for {sectionLabel} must be wired into startup via ValidateOnStart");

        var act = () => startupValidator!.ValidateAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OptionsValidationException>(
            $"an invalid {sectionLabel} value must fail host startup instead of passing silently");
    }

    [Fact]
    public void RegisterConfigSections_BindsTheAISectionOnce_SoItsListsHoldEachConfiguredItemOnce()
    {
        // Validating the AI section (#416) must not bind it a second time into the same options instance; the
        // AppConfig options, bound once, are the control.
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["AppConfig:AI:Telemetry:ContentCapture:RedactionCategories:0"] = "Email",
        });

        var viaAi = provider.GetRequiredService<IOptions<Domain.Common.Config.AI.AIConfig>>().Value;
        var viaApp = provider.GetRequiredService<IOptions<Domain.Common.Config.AppConfig>>().Value.AI;

        viaAi.Telemetry.ContentCapture.RedactionCategories.Should().Equal(viaApp.Telemetry.ContentCapture.RedactionCategories);
    }

    [Fact]
    public async Task RegisterConfigSections_EmptyConfiguration_PassesStartupValidation()
    {
        // Hosts omit most validated sections entirely (FoundryHost, MCPServer, …) — the
        // config-class defaults must satisfy every validator or wiring validation would
        // break currently-valid hosts.
        using var provider = BuildProvider([]);

        var startupValidator = provider.GetService<IAsyncStartupValidator>();
        startupValidator.Should().NotBeNull(
            "config validation must be wired into startup via ValidateOnStart");

        var act = () => startupValidator!.ValidateAsync(CancellationToken.None);
        await act.Should().NotThrowAsync(
            "default config values must pass validation so hosts without these sections keep booting");
    }

    [Fact]
    public async Task RegisterConfigSections_CurrentHostSectionShape_PassesStartupValidation()
    {
        // Mirrors the values every host appsettings.json actually ships today
        // (AgentHub/ConsoleUI/EvalRunner/FoundryHost) — wiring validation must not
        // reject the existing, valid configuration.
        using var provider = BuildProvider(new Dictionary<string, string?>
        {
            ["AppConfig:AI:Resilience:Enabled"] = "false",
            ["AppConfig:AI:Resilience:FallbackChain:0:ClientType"] = "AzureOpenAI",
            ["AppConfig:AI:Resilience:FallbackChain:0:DeploymentId"] = "gpt-4o",
            ["AppConfig:AI:DriftDetection:Enabled"] = "true",
            ["AppConfig:AI:DriftDetection:EwmaLambda"] = "0.2",
            ["AppConfig:AI:Learnings:Enabled"] = "true",
            ["AppConfig:AI:Learnings:FeedbackAlpha"] = "0.25",
            ["AppConfig:AI:Governance:Escalation:Enabled"] = "true",
            ["AppConfig:AI:Governance:Escalation:DefaultTimeoutAction"] = "DenyAndEscalate",
            ["AppConfig:AI:Governance:Escalation:PriorityLevels:Blocking:TimeoutSeconds"] = "300",
            ["AppConfig:AI:Governance:DataClassification:Mode"] = "Off",
        });

        var startupValidator = provider.GetService<IAsyncStartupValidator>();
        startupValidator.Should().NotBeNull();

        var act = () => startupValidator!.ValidateAsync(CancellationToken.None);
        await act.Should().NotThrowAsync("the configuration every host ships today is valid and must keep booting");
    }

    [Fact]
    public async Task Host_WithInvalidConfigValue_FailsFastOnStart()
    {
        // Representative end-to-end proof at the real host level: a web-style IHost runs
        // IAsyncStartupValidator inside StartAsync, so an invalid value aborts boot.
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppConfig:AI:DriftDetection:EwmaLambda"] = "0",
        });
        builder.Services.RegisterConfigSections(builder.Configuration);

        using var host = builder.Build();

        var act = () => host.StartAsync();
        await act.Should().ThrowAsync<OptionsValidationException>(
            "an IHost-based composition root must refuse to start on invalid config");
    }

    [Fact]
    public async Task StartupRegistrationSmokeCheck_WithInvalidConfigValue_ThrowsOptionsValidation()
    {
        // Console-style hosts (ConsoleUI, EvalRunner, FoundryHost) compose a bare
        // ServiceCollection and start hosted services manually — no IHost means the
        // native IAsyncStartupValidator hook never runs. StartupRegistrationSmokeCheck is
        // the hosted service every host runs, so it must trigger startup options
        // validation for those hosts.
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppConfig:AI:Learnings:FeedbackAlpha"] = "0",
            })
            .Build();
        services.RegisterConfigSections(config);
        await using var provider = services.BuildServiceProvider();

        var smokeCheck = new StartupRegistrationSmokeCheck(
            provider, NullLogger<StartupRegistrationSmokeCheck>.Instance);

        var act = () => smokeCheck.StartAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OptionsValidationException>(
            "console hosts rely on the smoke check to run startup options validation");
    }
}
