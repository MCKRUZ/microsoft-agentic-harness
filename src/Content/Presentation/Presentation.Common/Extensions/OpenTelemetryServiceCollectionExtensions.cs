using Application.AI.Common.Interfaces.Telemetry;
using Application.Common.Interfaces.Telemetry;
using Domain.AI.Telemetry.Redaction;
using Domain.Common.Config;
using Domain.Common.Config.Observability;
using Application.Common.Services.Telemetry;
using Domain.Common.Telemetry;
using Infrastructure.Observability.Processors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Instrumentation.Http;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using System.Diagnostics;
using System.Reflection;

namespace Presentation.Common.Extensions;

/// <summary>
/// Extension methods for configuring OpenTelemetry tracing and metrics pipelines.
/// Supports both web (ASP.NET Core) and desktop (console/worker) application modes
/// with a shared resource builder and <see cref="ITelemetryConfigurator"/> extensibility.
/// </summary>
/// <remarks>
/// <para>
/// This class registers the core OTel pipeline: resource attributes, the harness's own
/// <see cref="AppInstrument"/> source/meter, ASP.NET Core and HTTP client instrumentation,
/// and Prometheus metrics export. Domain-specific sources (AI SDKs, MCP, etc.) are added
/// by <see cref="ITelemetryConfigurator"/> implementations discovered from DI.
/// </para>
/// <para>
/// <strong>Must be called after all project dependencies are registered</strong> so that
/// <c>ITelemetryConfigurator</c> instances (e.g., <c>AiTelemetryConfigurator</c>,
/// <c>ObservabilityTelemetryConfigurator</c>) are available for pipeline composition.
/// </para>
/// </remarks>
public static class OpenTelemetryServiceCollectionExtensions
{
    /// <summary>
    /// Configures the OpenTelemetry pipeline for the application. Enables Semantic Kernel,
    /// Azure SDK, and GenAI content recording via AppContext switches, applies the host's
    /// baggage-egress policy (see <see cref="ObservabilityConfig.PropagateBaggage"/>), then
    /// delegates to either <see cref="AddWebTelemetry"/> or <see cref="AddDesktopTelemetry"/>
    /// based on whether the entry assembly appears in
    /// <c>appConfig.Observability.WebTelemetryProjects</c>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="appConfig">
    /// Application configuration providing resource attributes and the web/desktop project list.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddOpenTelemetry(
        this IServiceCollection services,
        AppConfig appConfig)
    {
        // Enable Semantic Kernel and Azure SDK telemetry
        AppContext.SetSwitch("Microsoft.SemanticKernel.Experimental.GenAI.EnableOTelDiagnostics", true);
        AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

        // Sensitive telemetry (GenAI prompt/completion content) is opt-in via config.
        // When false, only non-sensitive metadata (model, token counts) is captured.
        AppContext.SetSwitch(
            "Microsoft.SemanticKernel.Experimental.GenAI.EnableOTelDiagnosticsSensitive",
            appConfig.Observability.EnableSensitiveTelemetry);

        // Baggage egress policy (#738). Named and applied here — once, unconditionally, for both
        // host shapes — rather than as a side effect of enabling one exporter. A propagator that
        // also carries Baggage would serialise whatever this process's baggage holds (identity
        // attribution, once an agent turn is underway) onto every outbound request and accept it
        // from every inbound one. Trace-context-only is the default; a host that has a deliberate,
        // reviewed reason to use cross-process baggage sets PropagateBaggage to opt back in.
        //
        // Both branches set explicitly, rather than treating "true" as merely skipping the
        // suppression below. Measured directly: the untouched default before ANY host code runs is
        // NoopTextMapPropagator, which propagates nothing at all — not baggage, not even trace
        // context. Nothing else in this codebase, or in the hosting integration this method builds
        // on, ever establishes the standard composite propagator; only this method does. So "just
        // don't suppress it" would have left a host that opted IN to baggage propagation with no
        // propagation whatsoever unless something upstream happened to have already set one — an
        // ambient-state dependency, not a policy.
        Sdk.SetDefaultTextMapPropagator(appConfig.Observability.PropagateBaggage
            ? new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()])
            : new TraceContextPropagator());

        // This process has a SECOND, independent baggage store — System.Diagnostics.Activity.Baggage,
        // governed by DistributedContextPropagator.Current, not by anything OpenTelemetry owns. It is
        // the one this harness actually writes identity into (AgUiRunHandler, ConversationOrchestrator,
        // ExecuteAgentTurnCommandHandler, AgentExecutionContextFactory all call Activity.AddBaggage).
        // Setting only the OTel propagator above left that leak fully open regardless of this flag's
        // value — no OTel component ever touches DistributedContextPropagator. Same policy, same flag,
        // the store this harness's own identity attribution actually rides.
        DistributedContextPropagator.Current = appConfig.Observability.PropagateBaggage
            ? DistributedContextPropagator.CreateDefaultPropagator()
            : new BaggageSuppressingDistributedContextPropagator();

        // Setting the static property above is NOT sufficient on a web host. ASP.NET Core's own
        // hosting bootstrap (GenericWebHostBuilder, inside WebApplication.CreateBuilder — which runs
        // BEFORE this method, since AddOpenTelemetry is called on builder.Services afterwards) already
        // captured whatever DistributedContextPropagator.Current was AT THAT EARLIER MOMENT into its
        // own DI container as a singleton (confirmed against the pinned ASP.NET Core source:
        // GenericWebHostBuilder.cs calls services.TryAddSingleton(DistributedContextPropagator.Current)).
        // Its request pipeline (HostingApplicationDiagnostics) takes that DI-resolved instance as a
        // CONSTRUCTOR parameter and uses it to extract baggage from every INBOUND request — it never
        // re-reads the static property per request. So the assignment above only affects OUTBOUND
        // HttpClient calls (SocketsHttpHandler reads Current lazily when a handler is built); a host's
        // stale, pre-swap propagator stayed wired for inbound header parsing regardless of this flag's
        // value, and BaggageEgressStartupValidator's Current-only check passed while that stayed true.
        // Found by CI's independent correctness-review and security-review gates, both citing the same
        // root cause. Replacing the DI registration explicitly closes the inbound gap for every host
        // whose ASP.NET Core container is built FROM the IServiceCollection this method configures — a
        // desktop host has no pre-existing registration to replace, so this is a harmless no-op there.
        // Presentation.FoundryHost is the one exception: AgentHost.CreateBuilder builds its OWN,
        // separate DI container that never sees this services collection at all, so this line cannot
        // reach it — see the matching, explicit Replace() call in that host's own Program.cs, added for
        // the same reason and found by the same code-review round.
        //
        // The explicit <DistributedContextPropagator> type argument is load-bearing, not decoration:
        // ServiceDescriptor.Singleton(TService instance) infers TService from the ARGUMENT
        // EXPRESSION'S STATIC TYPE, which is this abstract base type only because
        // DistributedContextPropagator.Current is declared as one. A security review measured the
        // failure mode directly: rewriting this as `var p = new BaggageSuppressingDistributedContextPropagator(); services.Replace(ServiceDescriptor.Singleton(p));`
        // — a completely natural-looking edit — infers the DERIVED type instead, so Replace matches
        // nothing, silently degrades into Add, and leaves ASP.NET Core's original, baggage-carrying
        // propagator as the first (and still resolved) registration. Pinning the type argument removes
        // that fragility regardless of how the instance is later constructed.
        services.Replace(
            ServiceDescriptor.Singleton<DistributedContextPropagator>(DistributedContextPropagator.Current));

        // Register the shared resource builder as a singleton for consistent attributes
        var resourceBuilder = CreateResourceBuilder(appConfig);
        services.AddSingleton(resourceBuilder);

        var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name ?? "UnknownService";
        var isWebProject = appConfig.Observability.IsWebTelemetryHost(entryAssemblyName);

        if (isWebProject)
            services.AddWebTelemetry(appConfig);
        else
            services.AddDesktopTelemetry(appConfig);

        // Logs signal — bridges ILogger records into OTel so they reach the same
        // backend as traces/metrics (closing the gap where app logs never left the
        // local console/file sinks). Wired identically for both host shapes via the
        // hosting integration's ILogger bridge, and OFF by default.
        services.AddLogsSignal(appConfig);

        return services;
    }

    /// <summary>
    /// Configures OpenTelemetry for ASP.NET Core web applications with tracing and metrics
    /// pipelines that include HTTP, ASP.NET Core instrumentation, Prometheus export,
    /// and all registered <see cref="ITelemetryConfigurator"/> extensions.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="IDeferredTracerProviderBuilder"/> and <see cref="IDeferredMeterProviderBuilder"/>
    /// to defer configurator resolution until the real <see cref="IServiceProvider"/> is built,
    /// avoiding the <c>BuildServiceProvider()</c> anti-pattern that creates duplicate singletons.
    /// </remarks>
    /// <remarks>
    /// <c>internal</c> rather than <c>private</c> so
    /// <c>OpenTelemetryTracingExceptionRedactionTests</c> can call it directly to verify the redaction
    /// wiring against real DI-resolved options — <see cref="AddOpenTelemetry"/>'s own web/desktop
    /// branch keys off <see cref="System.Reflection.Assembly.GetEntryAssembly"/>, which is the test
    /// host in a test process, not a project named in <c>Observability:WebTelemetryProjects</c>, so
    /// that entry point never reaches this method from a test.
    /// </remarks>
    internal static IServiceCollection AddWebTelemetry(this IServiceCollection services, AppConfig appConfig)
    {
        // PostConfigure, not Configure: this template is meant to be cloned and extended, and a
        // consumer's own AddAspNetCoreInstrumentation(o => ...)/AddHttpClientInstrumentation(o => ...)
        // call elsewhere in their composition root would otherwise be free to run after this Configure
        // and silently flip RecordException back on or replace EnrichWithException, undoing the
        // redaction with no signal that it happened. PostConfigure always runs after every Configure
        // delegate for these options, regardless of registration order, closing that gap structurally
        // instead of relying on this method running last.
        services.AddOptions<AspNetCoreTraceInstrumentationOptions>()
            .PostConfigure<IContentRedactionFilter>((options, filter) =>
            {
                options.RecordException = false;
                options.EnrichWithException = BuildRedactingExceptionEnricher(filter);
            });

        services.AddOptions<HttpClientTraceInstrumentationOptions>()
            .PostConfigure<IContentRedactionFilter>((options, filter) =>
            {
                options.RecordException = false;
                options.EnrichWithException = BuildRedactingExceptionEnricher(filter);
            });

        services.AddOpenTelemetry()
            // Agent 365 trace export. No-op unless Observability:Exporters:Agent365:Enabled is set,
            // and narrowed to that single target so it cannot duplicate the exporters and
            // instrumentation the ITelemetryConfigurator chain below already registers.
            .AddAgent365Exporter(appConfig)
            .WithTracing(builder =>
            {
                // Base instrumentation + exporters configured pre-build
                ConfigureTracerProviderBuilder(builder, appConfig);

                // Defer configurator resolution to the real service provider
                ((IDeferredTracerProviderBuilder)builder).Configure((sp, deferredBuilder) =>
                {
                    var configurators = sp.GetServices<ITelemetryConfigurator>()
                        .OrderBy(c => c.Order);

                    foreach (var configurator in configurators)
                        configurator.ConfigureTracing(deferredBuilder);
                });
            })
            .WithMetrics(builder =>
            {
                // Base instrumentation + exporters configured pre-build
                ConfigureMeterProviderBuilder(builder, appConfig);

                // Defer configurator resolution to the real service provider
                ((IDeferredMeterProviderBuilder)builder).Configure((sp, deferredBuilder) =>
                {
                    var configurators = sp.GetServices<ITelemetryConfigurator>()
                        .OrderBy(c => c.Order);

                    foreach (var configurator in configurators)
                        configurator.ConfigureMetrics(deferredBuilder);
                });
            });

        return services;
    }

    /// <summary>
    /// Builds the exception-enrichment callback shared by ASP.NET Core and HttpClient trace
    /// instrumentation. Redacts the exception's message and full <see cref="Exception.ToString"/>
    /// text through <paramref name="filter"/> before either reaches the span — as the
    /// <c>exception.type</c> / <c>exception.message</c> tags this callback sets directly on the
    /// activity, and as the "exception" span event this callback constructs itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <strong>Why this callback creates the span event itself instead of scrubbing the one the
    /// instrumentation library creates.</strong> Confirmed against the .NET runtime source:
    /// <see cref="ActivityEvent"/> is an immutable <see langword="readonly struct"/> — its tags are
    /// copied into a private linked list at construction, with no public API to mutate an event
    /// already added to <see cref="Activity.Events"/>, and <see cref="Activity.Events"/> itself has
    /// no setter. A processor running after the span ends (the span-side sibling of
    /// <see cref="LogRecordRedactionProcessor"/>) cannot scrub that event's tags after the fact — so
    /// both instrumentation options this callback is registered on have <c>RecordException</c> set to
    /// <see langword="false"/> (see <see cref="AddWebTelemetry"/>), suppressing the library's own
    /// unredacted <c>Activity.AddException</c> call, and this callback calls it instead with content
    /// that is already safe.
    /// </para>
    /// <para>
    /// Passes an explicit <see cref="TagList"/> to <see cref="Activity.AddException"/> carrying both
    /// the short redacted message and the full redacted detail — confirmed against the runtime's
    /// <c>Activity.AddException</c> source: it only fills a tag from the exception's own (raw)
    /// <see cref="Exception.Message"/> / <see cref="Exception.ToString"/> when that tag is not already
    /// present in the list it's given, so pre-populating both here means none of the framework's own
    /// unredacted population ever runs. The full <see cref="Exception.ToString"/> text (not just
    /// <see cref="Exception.Message"/>) is what gets redacted for <c>exception.stacktrace</c> — it
    /// recursively includes every <see cref="Exception.InnerException"/>'s own message, so a secret
    /// nested in a wrapped exception's inner message is still caught even when the outer message is
    /// clean, matching <see cref="LogRecordRedactionProcessor"/>'s <c>RedactException</c> — identical
    /// reasoning on the log side.
    /// </para>
    /// </remarks>
    internal static Action<Activity, Exception> BuildRedactingExceptionEnricher(IContentRedactionFilter filter) =>
        (activity, exception) =>
        {
            var redactedMessage = filter.Redact(exception.Message, RedactionCategories.All);
            var redactedDetail = filter.Redact(exception.ToString(), RedactionCategories.All);

            activity.SetTag("exception.type", exception.GetType().FullName);
            activity.SetTag("exception.message", redactedMessage);

            var eventTags = new TagList
            {
                { "exception.message", redactedMessage },
                { "exception.stacktrace", redactedDetail }
            };
            activity.AddException(new RedactedSpanException(redactedMessage), in eventTags);
        };

    /// <summary>
    /// Configures OpenTelemetry for desktop/console applications by creating
    /// standalone <see cref="TracerProvider"/> and <see cref="MeterProvider"/>
    /// singletons with the harness source and meter, HTTP client instrumentation,
    /// the OTLP exporters (when <c>Observability:Exporters:Otlp:Enabled</c>), and every
    /// registered <see cref="ITelemetryConfigurator"/>. ASP.NET Core instrumentation and
    /// the Prometheus scrape endpoint are web-only.
    /// </summary>
    /// <remarks>
    /// The OTLP exporters come from the same helpers the web path uses, so both host shapes
    /// read <c>Exporters:Otlp</c> identically. Without them a console host's spans and
    /// metrics were built and then discarded in-process, with nothing reporting it.
    /// Pending data is flushed at exit, when the container is disposed, within the time
    /// <see cref="Telemetry.DesktopTelemetryShutdown"/> allows, so a slow or absent
    /// collector cannot hold the process.
    /// </remarks>
    private static IServiceCollection AddDesktopTelemetry(this IServiceCollection services, AppConfig appConfig)
    {
        var otlpConfig = appConfig.Observability.Exporters.Otlp;

        services.AddSingleton(sp =>
        {
            var resourceBuilder = sp.GetRequiredService<ResourceBuilder>();
            var configurators = sp.GetServices<ITelemetryConfigurator>()
                .OrderBy(c => c.Order)
                .ToList();

            var builder = Sdk.CreateTracerProviderBuilder()
                .SetResourceBuilder(resourceBuilder)
                .AddSource(AppInstrument.Source.Name)
                .SetSampler(new AlwaysOnSampler())
                .AddHttpClientInstrumentation()
                .AddHarnessOtlpExporter(otlpConfig);

            foreach (var configurator in configurators)
                configurator.ConfigureTracing(builder);

            return builder.Build()!;
        });

        services.AddSingleton(sp =>
        {
            var resourceBuilder = sp.GetRequiredService<ResourceBuilder>();
            var configurators = sp.GetServices<ITelemetryConfigurator>()
                .OrderBy(c => c.Order)
                .ToList();

            var builder = Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(resourceBuilder)
                .AddMeter(AppInstrument.Meter.Name)
                .AddRuntimeInstrumentation()
                .AddHttpClientInstrumentation()
                .AddHarnessOtlpExporter(otlpConfig);

            foreach (var configurator in configurators)
                configurator.ConfigureMetrics(builder);

            return builder.Build()!;
        });

        // The TracerProvider/MeterProvider singletons above are lazy: their factories run
        // only on first resolution, and nothing in a console/worker host resolves them, so
        // the OTel SDK would never be built and all telemetry would be silently dropped.
        // This hosted service forces both to materialize at host start by resolving the
        // shutdown guard, which caps their flush when the container is disposed at exit.
        services.AddSingleton<Telemetry.DesktopTelemetryShutdown>();
        services.AddHostedService<Telemetry.DesktopTelemetryHostedService>();

        return services;
    }

    /// <summary>
    /// Wires the OpenTelemetry logs signal — the <c>ILogger</c> → OTel bridge — when
    /// <c>Observability:Logs:OtelExportEnabled</c> is set. No-op (and zero pipeline
    /// registration) when the flag is off, so hosts boot byte-identically by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Uses <c>AddOpenTelemetry().WithLogging(...)</c> rather than a standalone
    /// <see cref="LoggerProvider"/>: the logs signal must originate from the host's
    /// <c>ILoggerFactory</c>, and <c>WithLogging</c> registers the bridging
    /// <c>ILoggerProvider</c> (aliased "OpenTelemetry") into DI where the standard
    /// factory picks it up — so it works uniformly for both the web host and the
    /// bare-<c>ServiceCollection</c> console hosts. This differs from the standalone
    /// tracer/meter providers, which are built manually because nothing resolves them
    /// on the console path; the logs bridge self-materializes on first log.
    /// </para>
    /// <para>
    /// <see cref="LogsConfig.MinExportLevel"/> is applied as a provider-scoped filter,
    /// so it caps what OTel <em>exports</em> without touching the local sinks' levels.
    /// </para>
    /// </remarks>
    private static IServiceCollection AddLogsSignal(this IServiceCollection services, AppConfig appConfig)
    {
        var logsConfig = appConfig.Observability.Logs;
        if (!logsConfig.OtelExportEnabled)
            return services;

        services.AddOpenTelemetry().WithLogging(
            configureBuilder: builder => ConfigureLoggerProviderBuilder(builder, appConfig),
            // Populate FormattedMessage so the rendered text (and any PII in it) is
            // present for the redactor to scrub and for exporters to ship.
            configureOptions: options => options.IncludeFormattedMessage = true);

        // The exit guard logs only after its flush is over, when this pipeline is shut down or out of
        // time, so the record would not be sent; letting it through only adds a first-use cost to the
        // exit (0.2 to 0.45 s measured). The rule takes the guard's whole category (and, since rules
        // match by prefix, any type nested in it) out of this provider only; the console and the
        // other local sinks still get it.
        services.AddLogging(logging => logging.AddFilter<OpenTelemetryLoggerProvider>(
            typeof(Telemetry.DesktopTelemetryShutdown).FullName, LogLevel.None));

        // Cap OTel export at MinExportLevel independent of the console/file/JSONL sinks,
        // which keep their own levels. Targets the bridge provider by its concrete type.
        if (Enum.TryParse<LogLevel>(logsConfig.MinExportLevel, ignoreCase: true, out var minLevel))
        {
            services.AddLogging(logging =>
                logging.AddFilter<OpenTelemetryLoggerProvider>(category: null, minLevel));
        }

        return services;
    }

    /// <summary>
    /// Configures the OTel logger pipeline: PII redaction first, then the OTLP logs
    /// exporter, then the shared resource attributes (resolved at build time so logs
    /// correlate with traces/metrics in the backend).
    /// </summary>
    private static void ConfigureLoggerProviderBuilder(LoggerProviderBuilder builder, AppConfig appConfig)
    {
        var logsConfig = appConfig.Observability.Logs;

        // Redaction is registered FIRST — ahead of the exporter — so PII is scrubbed
        // before the batch exporter snapshots the pooled record. The DI factory defers
        // construction to build time, resolving the shared content redactor.
        if (logsConfig.RedactionEnabled)
        {
            builder.AddProcessor(sp => new LogRecordRedactionProcessor(
                sp.GetRequiredService<IContentRedactionFilter>(),
                logsConfig,
                sp.GetRequiredService<ILoggerFactory>()
                    .CreateLogger<LogRecordRedactionProcessor>()));
        }

        // OTLP logs exporter — same endpoint/options as traces/metrics. Added after
        // redaction so the scrub runs first in the OnEnd chain.
        builder.AddHarnessOtlpExporter(appConfig.Observability.Exporters.Otlp);

        // Resolve the ResourceBuilder singleton at provider-build time so logs carry the
        // same service.name/version resource attributes as the other signals.
        ((IDeferredLoggerProviderBuilder)builder).Configure((sp, b) =>
            b.SetResourceBuilder(sp.GetRequiredService<ResourceBuilder>()));
    }

    /// <summary>
    /// Configures the base tracer provider with the harness activity source,
    /// always-on sampling, and ASP.NET Core + HTTP client instrumentation.
    /// The <see cref="ResourceBuilder"/> is resolved from DI via
    /// <c>TracerProviderBuilderExtensions.ConfigureResource</c>.
    /// </summary>
    /// <remarks>
    /// Deliberately plain text rather than a <c>cref</c>. Adding the Microsoft OpenTelemetry distro
    /// package put a second set of tracer-provider builder extensions in scope, after which neither
    /// the short nor the fully-qualified <c>cref</c> to <c>ConfigureResource</c> resolves and the
    /// documentation build fails with CS1574. The referenced method is unchanged; only the ability to
    /// link to it is.
    /// </remarks>
    private static void ConfigureTracerProviderBuilder(TracerProviderBuilder builder, AppConfig appConfig)
    {
        builder
            .AddSource(AppInstrument.Source.Name)
            .SetSampler(new AlwaysOnSampler())
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddHarnessOtlpExporter(appConfig.Observability.Exporters.Otlp);

        // Resolve the ResourceBuilder singleton at provider-build time
        ((IDeferredTracerProviderBuilder)builder).Configure((sp, b) =>
            b.SetResourceBuilder(sp.GetRequiredService<ResourceBuilder>()));
    }

    /// <summary>
    /// Configures the base meter provider with the harness meter, ASP.NET Core
    /// hosting, Kestrel and rate-limiting meters (the last reports 429s and open stream permits),
    /// runtime instrumentation, and Prometheus export.
    /// The <see cref="ResourceBuilder"/> is resolved from DI via deferred configuration.
    /// </summary>
    private static void ConfigureMeterProviderBuilder(MeterProviderBuilder builder, AppConfig appConfig)
    {
        builder
            .AddMeter(AppInstrument.Meter.Name)
            .AddMeter("Microsoft.AspNetCore.Hosting")
            .AddMeter("Microsoft.AspNetCore.Server.Kestrel")
            .AddMeter("Microsoft.AspNetCore.RateLimiting")
            .SetExemplarFilter(ExemplarFilterType.TraceBased)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddPrometheusExporter()
            .AddHarnessOtlpExporter(appConfig.Observability.Exporters.Otlp);

        // Resolve the ResourceBuilder singleton at provider-build time
        ((IDeferredMeterProviderBuilder)builder).Configure((sp, b) =>
            b.SetResourceBuilder(sp.GetRequiredService<ResourceBuilder>()));
    }

    /// <summary>
    /// Adds the OTLP trace exporter when <paramref name="otlpConfig"/> is enabled. Shared by the
    /// web and standalone pipelines so a host's exporter never depends on which shape it takes.
    /// Must run before the provider is built, because <c>AddOtlpExporter</c> registers services.
    /// </summary>
    private static TracerProviderBuilder AddHarnessOtlpExporter(
        this TracerProviderBuilder builder, OtlpExporterConfig otlpConfig) =>
        otlpConfig.Enabled
            ? builder.AddOtlpExporter("otlp-traces", options => ConfigureOtlpOptions(options, otlpConfig))
            : builder;

    /// <summary>
    /// Adds the OTLP metrics exporter when <paramref name="otlpConfig"/> is enabled. The metrics
    /// counterpart of the trace overload, shared by both pipelines for the same reason.
    /// </summary>
    private static MeterProviderBuilder AddHarnessOtlpExporter(
        this MeterProviderBuilder builder, OtlpExporterConfig otlpConfig) =>
        otlpConfig.Enabled
            ? builder.AddOtlpExporter("otlp-metrics", options => ConfigureOtlpOptions(options, otlpConfig))
            : builder;

    /// <summary>
    /// Adds the OTLP logs exporter when <paramref name="otlpConfig"/> is enabled, so all three
    /// signals read <c>Exporters:Otlp</c> through the same <see cref="ConfigureOtlpOptions"/>.
    /// </summary>
    private static LoggerProviderBuilder AddHarnessOtlpExporter(
        this LoggerProviderBuilder builder, OtlpExporterConfig otlpConfig) =>
        otlpConfig.Enabled
            ? builder.AddOtlpExporter("otlp-logs", options => ConfigureOtlpOptions(options, otlpConfig))
            : builder;

    private static void ConfigureOtlpOptions(OtlpExporterOptions options, OtlpExporterConfig config)
    {
        options.Endpoint = new Uri(config.Endpoint);
        options.Protocol = OtlpExportProtocol.Grpc;
        options.TimeoutMilliseconds = (int)config.Timeout.TotalMilliseconds;

        if (config.Headers.Count > 0)
        {
            options.Headers = string.Join(",",
                config.Headers.Select(h => $"{h.Key}={h.Value}"));
        }
    }

    /// <summary>
    /// Creates the shared <see cref="ResourceBuilder"/> with service identity attributes
    /// derived from the entry assembly and application configuration.
    /// </summary>
    /// <param name="appConfig">Application configuration for name and version.</param>
    /// <returns>A configured resource builder.</returns>
    private static ResourceBuilder CreateResourceBuilder(AppConfig appConfig)
    {
        var entryAssembly = Assembly.GetEntryAssembly();
        var serviceName = entryAssembly?.GetName().Name ?? "UnknownService";
        var serviceVersion = appConfig.Common.ApplicationVersion;

        return ResourceBuilder.CreateDefault()
            .AddService(
                serviceName: serviceName,
                serviceVersion: serviceVersion,
                serviceInstanceId: Environment.MachineName)
            .AddAttributes(new Dictionary<string, object>
            {
                ["app"] = appConfig.Common.ApplicationName,
                ["app.version"] = serviceVersion,
                ["app.namespace"] = entryAssembly?.GetName().Name ?? "Unknown"
            });
    }
}
