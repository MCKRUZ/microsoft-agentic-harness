using System.Collections.Concurrent;
using Application.AI.Common.Interfaces;
using Application.AI.Common.Interfaces.Governance;
using Application.AI.Common.Interfaces.KnowledgeGraph;
using Application.AI.Common.Interfaces.SkillEvidence;
using Application.AI.Common.Interfaces.Telemetry;
using Application.AI.Common.MediatRBehaviors;
using Application.Core.CQRS.Agents.ExecuteAgentTurn;
using Domain.AI.Governance;
using Domain.AI.SkillEvidence;
using Domain.AI.Skills;
using Domain.AI.Telemetry.Redaction;
using Domain.Common;
using Domain.Common.Config;
using Domain.Common.Config.AI;
using Domain.Common.Config.AI.SkillEvidence;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Application.AI.Common.Tests.MediatRBehaviors;

/// <summary>
/// Tests for <see cref="SkillEvidenceCaptureBehavior{TRequest, TResponse}"/>: off unless enabled and the
/// tenant opted in, the stored gist is redacted before it is shortened, a host that cannot redact stores
/// nothing, and text no scanner checked is never vouched for.
/// </summary>
public sealed class SkillEvidenceCaptureBehaviorTests
{
    private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
    private const string Tenant = "tenant-a";

    private readonly AppConfig _appConfig = new();
    private readonly ConcurrentQueue<SkillTurnEvidence> _saved = new();
    private readonly Mock<ISkillEvidenceStore> _store = new();
    private readonly Mock<ISkillMetadataRegistry> _registry = new();
    private IContentRedactionFilter? _redactor = new MarkerRedactor();
    private IPromptInjectionScanner? _scanner = new FixedScanner(isInjection: false);
    private string? _tenantId = Tenant;
    private Exception? _tenantLookupFailure;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));

    public SkillEvidenceCaptureBehaviorTests()
    {
        _appConfig.AI.SkillEvidence.Enabled = true;
        _appConfig.AI.SkillEvidence.ContributingTenants = [Tenant];
        _store
            .Setup(s => s.SaveAsync(It.IsAny<SkillTurnEvidence>(), It.IsAny<CancellationToken>()))
            .Callback<SkillTurnEvidence, CancellationToken>((e, _) => _saved.Enqueue(e))
            .ReturnsAsync(Result.Success());
    }

    [Fact]
    public async Task Handle_Disabled_StoresNothing()
    {
        _appConfig.AI.SkillEvidence.Enabled = false;

        await RunTurnAsync(CreateResult(["researcher"]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_NonAgentTurnRequest_PassesThroughAndStoresNothing()
    {
        var behavior = CreateBehavior<NonAgentRequest, string>();

        var result = await behavior.Handle(new NonAgentRequest(), () => Task.FromResult("passthrough"), CancellationToken.None);

        result.Should().Be("passthrough");
        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_TurnNotMarkedAsUserTurn_StoresNothing()
    {
        // Evaluation, skill-training and test turns reach this behavior unmarked; they are not production use.
        await RunTurnAsync(CreateResult(["researcher"]), isUserTurn: false);

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_TurnNamesNoSkill_StoresNothing()
    {
        await RunTurnAsync(CreateResult([]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_TenantNotOptedIn_StoresNothing()
    {
        _tenantId = "tenant-b";

        await RunTurnAsync(CreateResult(["researcher"]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_OptedInTenantDifferentCase_StoresRecord()
    {
        _appConfig.AI.SkillEvidence.ContributingTenants = ["TENANT-A"];

        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_UntenantedTurnByDefault_StoresNothing()
    {
        _tenantId = null;

        await RunTurnAsync(CreateResult(["researcher"]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_UntenantedTurnWhenIncluded_StoresRecord()
    {
        _tenantId = null;
        _appConfig.AI.SkillEvidence.IncludeUntenantedTurns = true;

        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_OptedInTurn_RecordsSkillsToolsOutcomeAndTokens()
    {
        _registry.Setup(r => r.TryGet("researcher")).Returns(new SkillDefinition { Id = "researcher", Name = "Researcher", ContentHash = "hash-r" });
        // The model loads a skill by its display name, which here shares nothing with its id.
        _registry.Setup(r => r.TryGet("doc-drafting")).Returns(new SkillDefinition { Id = "doc-drafting", Name = "Writer", ContentHash = "hash-w" });
        var activity = new TurnSkillActivity
        {
            LoadedSkillNames = ["Writer"],
            ToolUses = [new SkillToolUse("search", ToolUseStatus.Threw, 0)],
            DeniedToolNames = ["delete_file"],
            Outcome = SkillEvidenceOutcome.Succeeded
        };

        await RunTurnAsync(CreateResult(["researcher", "doc-drafting"], activity) with { InputTokens = 120, OutputTokens = 30 });

        var saved = await WaitForSaveAsync();
        saved.Skills.Should().BeEquivalentTo(new[]
        {
            new SkillEvidenceSkill("researcher", "hash-r", SkillExposure.Declared),
            new SkillEvidenceSkill("doc-drafting", "hash-w", SkillExposure.LoadedOnDemand),
        });
        saved.ToolUses.Should().Equal(activity.ToolUses);
        saved.DeniedToolNames.Should().Equal("delete_file");
        saved.Outcome.Should().Be(SkillEvidenceOutcome.Succeeded);
        saved.InputTokens.Should().Be(120);
        saved.OutputTokens.Should().Be(30);
        saved.ConversationId.Should().Be("conv-1");
    }

    [Fact]
    public async Task Handle_SecretStraddlesTheGistBoundary_RedactsBeforeShortening()
    {
        // The cap lands inside the secret. Shortening first would leave "please use SECRET-123", which the
        // redactor's whole-value pattern no longer matches.
        _appConfig.AI.SkillEvidence.TaskGistMaxChars = 21;

        await RunTurnAsync(CreateResult(["researcher"]), userMessage: "please use SECRET-123456 for this");

        var saved = await WaitForSaveAsync();
        saved.TaskGist.Should().Be("please use [REDACTED]");
    }

    [Fact]
    public async Task Handle_Always_RedactsWithEveryCategory()
    {
        var redactor = new MarkerRedactor();
        _redactor = redactor;

        await RunTurnAsync(CreateResult(["researcher"]));

        await WaitForSaveAsync();
        redactor.LastCategories.Should().BeEquivalentTo(RedactionCategories.All);
    }

    [Fact]
    public async Task Handle_NoRedactionFilterRegistered_StoresNothing()
    {
        _redactor = null;

        await RunTurnAsync(CreateResult(["researcher"]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_NoScannerRegistered_MarksGistFlagged()
    {
        _scanner = null;

        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).TaskGistFlagged.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_ScannerThatInspectsNothing_MarksGistFlagged()
    {
        // With detection off at startup, hosts register a stand-in scanner that reports every input clean.
        // The detection setting below is on, as it would read after a reload, so only the scanner itself
        // can say nothing was checked.
        _scanner = new FixedScanner(isInjection: false, inspectsInput: false);

        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).TaskGistFlagged.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_OptedInTurn_ExpiresAfterTheRetentionPeriod()
    {
        _appConfig.AI.SkillEvidence.RetentionDays = 7;

        await RunTurnAsync(CreateResult(["researcher"]));

        var saved = await WaitForSaveAsync();
        saved.CreatedAt.Should().Be(_time.GetUtcNow());
        saved.ExpiresAt.Should().Be(_time.GetUtcNow().AddDays(7));
    }

    [Theory]
    [InlineData(SkillEvidenceConfig.MaxTaskGistChars + 1, 30)]
    [InlineData(0, 30)]
    [InlineData(280, -1)]
    [InlineData(280, 0)]
    [InlineData(280, SkillEvidenceConfig.MaxRetentionDays + 1)]
    public async Task Handle_LimitOutOfRangeAfterReload_StoresNothing(int gistMaxChars, int retentionDays)
    {
        // Startup validation cannot see a value reloaded while the host runs; the behavior refuses it.
        _appConfig.AI.SkillEvidence.TaskGistMaxChars = gistMaxChars;
        _appConfig.AI.SkillEvidence.RetentionDays = retentionDays;

        await RunTurnAsync(CreateResult(["researcher"]));

        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_ContributingTenantsNullAfterReload_ReturnsTheTurnAndStoresNothing()
    {
        // Startup validation rejects a null list but never sees a reload. The turn has already succeeded by the time
        // capture decides anything, so nothing in that decision may fail it.
        _appConfig.AI.SkillEvidence.ContributingTenants = null!;
        var result = CreateResult(["researcher"]);

        var returned = await RunTurnAsync(result);

        returned.Should().BeSameAs(result);
        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_SkillEvidenceSectionNullAfterReload_ReturnsTheTurnAndStoresNothing()
    {
        _appConfig.AI.SkillEvidence = null!;
        var result = CreateResult(["researcher"]);

        var returned = await RunTurnAsync(result);

        returned.Should().BeSameAs(result);
        await AssertNothingSavedAsync();
    }

    [Fact]
    public async Task Handle_DecidingWhetherToCaptureThrows_ReturnsTheTurnAndStoresNothing()
    {
        _tenantLookupFailure = new InvalidOperationException("scope unavailable");
        var result = CreateResult(["researcher"]);

        var returned = await RunTurnAsync(result);

        returned.Should().BeSameAs(result);
        await AssertNothingSavedAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void BuildTaskGist_CapNotPositive_Throws(int maxChars)
    {
        // A cap of zero once meant "keep the whole request"; it must never fall back to that.
        var build = () => SkillEvidenceCaptureBehavior<NonAgentRequest, string>.BuildTaskGist(
            "please use SECRET-123456", maxChars, new MarkerRedactor());

        build.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Handle_ScannerFlagsRequest_MarksGistFlagged()
    {
        _scanner = new FixedScanner(isInjection: true);

        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).TaskGistFlagged.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_ScannerFindsNothing_LeavesGistUnflagged()
    {
        await RunTurnAsync(CreateResult(["researcher"]));

        (await WaitForSaveAsync()).TaskGistFlagged.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_StoreThrows_ReturnsTheTurnResponse()
    {
        _store
            .Setup(s => s.SaveAsync(It.IsAny<SkillTurnEvidence>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store down"));
        var response = CreateResult(["researcher"]);

        var returned = await RunTurnAsync(response);

        returned.Should().BeSameAs(response);
    }

    private async Task<AgentTurnResult> RunTurnAsync(
        AgentTurnResult response, string userMessage = "find prior art", bool isUserTurn = true)
    {
        var behavior = CreateBehavior<ExecuteAgentTurnCommand, AgentTurnResult>();
        var command = new ExecuteAgentTurnCommand
        {
            AgentName = "test-agent",
            UserMessage = userMessage,
            ConversationId = "conv-1",
            TurnNumber = 1,
            IsUserTurn = isUserTurn
        };

        return await behavior.Handle(command, () => Task.FromResult(response), CancellationToken.None);
    }

    private static AgentTurnResult CreateResult(IReadOnlyList<string> skillIds, TurnSkillActivity? activity = null) =>
        new()
        {
            Success = true,
            Response = "done",
            UpdatedHistory = [],
            SkillIds = skillIds,
            SkillActivity = activity ?? TurnSkillActivity.Empty
        };

    private async Task<SkillTurnEvidence> WaitForSaveAsync()
    {
        var deadline = DateTime.UtcNow + SaveTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_saved.TryPeek(out var evidence))
                return evidence;
            await Task.Delay(10);
        }

        throw new TimeoutException("No skill evidence was saved.");
    }

    private async Task AssertNothingSavedAsync()
    {
        // Give a scheduled background write time to land before asserting it never did.
        await Task.Delay(200);
        _saved.Should().BeEmpty();
    }

    private SkillEvidenceCaptureBehavior<TRequest, TResponse> CreateBehavior<TRequest, TResponse>()
        where TRequest : notnull =>
        new(
            BuildScopeFactory(),
            BuildAmbientScope(),
            Mock.Of<IOptionsMonitor<AppConfig>>(m => m.CurrentValue == CurrentConfig()),
            _time,
            NullLogger<SkillEvidenceCaptureBehavior<TRequest, TResponse>>.Instance);

    // Governance settings are init-only, so the config the behavior reads is assembled here. Detection is
    // on, so no test passes merely because the setting says off.
    private AppConfig CurrentConfig() => new()
    {
        AI = new AIConfig
        {
            Governance = new GovernanceConfig { EnablePromptInjectionDetection = true },
            SkillEvidence = _appConfig.AI.SkillEvidence
        }
    };

    private IServiceScopeFactory BuildScopeFactory()
    {
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(ISkillEvidenceStore))).Returns(_store.Object);
        provider.Setup(p => p.GetService(typeof(ISkillMetadataRegistry))).Returns(_registry.Object);
        provider.Setup(p => p.GetService(typeof(IContentRedactionFilter))).Returns(() => _redactor);
        provider.Setup(p => p.GetService(typeof(IPromptInjectionScanner))).Returns(() => _scanner);

        var scope = new Mock<IServiceScope>();
        scope.SetupGet(s => s.ServiceProvider).Returns(provider.Object);

        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);
        return factory.Object;
    }

    private IAmbientRequestScope BuildAmbientScope()
    {
        var knowledgeScope = new Mock<IKnowledgeScope>();
        knowledgeScope.SetupGet(s => s.TenantId).Returns(() => _tenantLookupFailure is null ? _tenantId : throw _tenantLookupFailure);

        var requestServices = new Mock<IServiceProvider>();
        requestServices.Setup(p => p.GetService(typeof(IKnowledgeScope))).Returns(knowledgeScope.Object);

        var ambient = new Mock<IAmbientRequestScope>();
        ambient.SetupGet(a => a.Current).Returns(requestServices.Object);
        ambient.Setup(a => a.BeginScope(It.IsAny<IServiceProvider>())).Returns(Mock.Of<IDisposable>());
        return ambient.Object;
    }

    /// <summary>Redacts a whole-value secret pattern and records which categories it was asked for.</summary>
    private sealed class MarkerRedactor : IContentRedactionFilter
    {
        public IReadOnlyList<RedactionCategory> LastCategories { get; private set; } = [];

        public string Redact(string? content, IReadOnlyList<RedactionCategory> categories)
        {
            LastCategories = categories;
            return System.Text.RegularExpressions.Regex.Replace(content ?? string.Empty, @"SECRET-\d{6}", "[REDACTED]");
        }
    }

    private sealed class FixedScanner(bool isInjection, bool inspectsInput = true) : IPromptInjectionScanner
    {
        public bool InspectsInput => inspectsInput;

        public InjectionScanResult Scan(string input) =>
            isInjection
                ? new InjectionScanResult(true, InjectionType.DirectOverride, ThreatLevel.High)
                : InjectionScanResult.Clean();
    }

    private sealed record NonAgentRequest : IRequest<string>;
}
