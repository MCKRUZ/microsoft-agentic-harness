using Domain.Common.Config;
using Domain.Common.Config.Cache;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Presentation.FoundryHost;
using Tests.Common;
using Xunit;

namespace Presentation.FoundryHost.Tests;

/// <summary>
/// FoundryHost serves no erasure or export endpoint, because Foundry routes only its protocol endpoints to the container
/// and each call reaches one session's sandbox (#1003). What it does instead is say so at startup, and name every store it
/// was bound with that deleting a Foundry session does not reach: those that record the caller Foundry verified as owner
/// (#1008), and, in a warning, those that key nothing by person.
/// </summary>
public sealed class FoundryHostErasureTests
{
    private static AppConfig Standalone() => new()
    {
        AI = { Rag = { VectorStore = { Provider = "faiss" } } },
    };

    [Fact]
    public void Describe_Standalone_SaysHowToEraseAndExport_AndWarnsOfNothing()
    {
        var notices = FoundryHostErasure.Describe(Standalone());

        notices.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
        notices[0].Message.Should().Contain("no erasure or export endpoint").And.Contain("deleting the Foundry session")
            .And.Contain("session files API").And.Contain(FoundryHostErasure.GuideAnchor);
    }

    public static TheoryData<string, Action<AppConfig>> OwnedSharedStores => new()
    {
        { "GraphProvider = neo4j", c => c.AI.Rag.GraphRag.GraphProvider = "neo4j" },
        { "GraphProvider = postgresql", c => c.AI.Rag.GraphRag.GraphProvider = "postgresql" },
        { "Provider = azure_ai_search", c =>
            {
                c.AI.Rag.VectorStore.Provider = "azure_ai_search";
                c.AI.Rag.VectorStore.Endpoint = "https://search.example";
            }
        },
    };

    [Theory]
    [MemberData(nameof(OwnedSharedStores))]
    public void Describe_ASharedStoreThatRecordsItsOwner_SaysTheFoundryUserIdReachesIt(string named, Action<AppConfig> share)
    {
        // #1008: each request runs as the caller Foundry verified, so these stores record an owner an erasure can name.
        var config = Standalone();
        share(config);

        var notices = FoundryHostErasure.Describe(config);

        notices.Should().NotContain(n => n.Level == LogLevel.Warning);
        notices.Should().ContainSingle(n => n.Message.Contains(named)).Which.Message.Should()
            .Contain("shared by every session").And.Contain("x-agent-user-id")
            .And.Contain("sent to a host bound to the same store").And.Contain("carry no owner")
            .And.Contain(FoundryHostErasure.GuideAnchor);
    }

    public static TheoryData<string, Action<AppConfig>> UnownedSharedStores => new()
    {
        { "Redis", c => c.Cache.CacheType = CacheType.RedisCache },
        { "observability database", c => c.Observability.PostgresConnectionString = "Host=db;Database=obs" },
        // Fails closed: a provider the template does not ship may never write an owner, so it is not promised one.
        { "Provider = qdrant", c => c.AI.Rag.VectorStore.Provider = "qdrant" },
        { "GraphProvider = arangodb", c => c.AI.Rag.GraphRag.GraphProvider = "arangodb" },
        { "GraphDatabase:Provider = neo4j", c => c.AI.Rag.GraphDatabase.Provider = "neo4j" },
        // Without the compliance decorator, edges are written with no owner, so owner erasure leaves them.
        { "ComplianceEnabled is off", c =>
            {
                c.AI.Rag.GraphRag.GraphProvider = "neo4j";
                c.AI.Rag.GraphRag.ComplianceEnabled = false;
            }
        },
    };

    [Theory]
    [MemberData(nameof(UnownedSharedStores))]
    public void Describe_ASharedStoreThatKeysNothingByPerson_IsNamedInAWarning(string named, Action<AppConfig> share)
    {
        var config = Standalone();
        share(config);

        var notices = FoundryHostErasure.Describe(config);
        var warnings = notices.Where(n => n.Level == LogLevel.Warning).ToList();

        warnings.Should().ContainSingle().Which.Message.Should().Contain(named)
            .And.Contain("no owner").And.Contain("cannot be erased or copied for one person");
        notices.Should().NotContain(n => n.Level != LogLevel.Warning && n.Message.Contains("x-agent-user-id"),
            "a store that may never record an owner must not also be promised that erasure reaches it");
    }

    [Fact]
    public void Describe_TheShippedStandaloneContainer_AsTheBootstrapBindsIt_WarnsOfNothing()
    {
        // Driven through the real bootstrap overrides with no promotion variables, so the notice is checked against what a
        // standalone container actually binds, not a hand-written configuration.
        var overrides = FoundryHostBootstrap.BuildConfigOverrides(name => name == "HOME" ? "/home/agent" : null);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(overrides.ToDictionary(o => o.Key.Replace("__", ":"), o => (string?)o.Value))
            .Build()
            .GetSection("AppConfig").Get<AppConfig>()!;

        FoundryHostErasure.Describe(config).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public void Describe_AnUnconfiguredAzureIndex_IsNotNamed()
    {
        // With no endpoint the index has never held anything, so it holds nobody's data to warn about.
        var config = Standalone();
        config.AI.Rag.VectorStore.Provider = "azure_ai_search";

        FoundryHostErasure.Describe(config).Should().ContainSingle();
    }

    [Fact]
    public void Describe_TheEmbeddedGraphDatabaseOrADisabledOne_IsNotNamed()
    {
        var config = Standalone();
        config.AI.Rag.GraphDatabase.Provider = "kuzu";
        FoundryHostErasure.Describe(config).Should().ContainSingle();

        config.AI.Rag.GraphDatabase.Provider = "neo4j";
        config.AI.Rag.GraphDatabase.Enabled = false;
        FoundryHostErasure.Describe(config).Should().ContainSingle();
    }

    [Fact]
    public void Main_LogsTheErasureNotice_FromTheBoundConfiguration()
    {
        // The notice is only worth anything if Program says it, after the configuration is bound.
        var code = SourceScan.StripCommentsAndStrings(File.ReadAllText(
            RepoRoot.Combine("src", "Content", "Presentation", "Presentation.FoundryHost", "Program.cs")));

        var describe = code.IndexOf("FoundryHostErasure.Describe(", StringComparison.Ordinal);
        var build = code.IndexOf(".BuildValidatedServiceProvider(", StringComparison.Ordinal);
        describe.Should().BeGreaterThan(build, "the notice reads the configuration the host bound");
        code[describe..].Should().MatchRegex(@"^FoundryHostErasure\.Describe\([^;]*\)\)\s*startupLog\.Log\(level,");
    }

    [Fact]
    public void Main_KeepsConversationStateInTheSessionsHome_WhereDeletingTheSessionReachesIt()
    {
        // The notice says deleting the session erases the conversation state. That holds only while Program hands the
        // Responses handler a store rooted in $HOME: with none, the framework's default keeps it in a project-wide
        // store that session deletion does not reach.
        var code = SourceScan.StripCommentsAndStrings(File.ReadAllText(
            RepoRoot.Combine("src", "Content", "Presentation", "Presentation.FoundryHost", "Program.cs")));

        code.Should().MatchRegex(@"services\.AddFileAgentSessionStore\(FoundryHostBootstrap\.ResolveSessionStoreRoot\(")
            .And.MatchRegex(@"var\s+sessionStore\s*=\s*provider\.GetRequiredService<FileAgentSessionStore>\(\);")
            .And.MatchRegex(@"\.AddFoundryResponses\(\s*agent,\s*sessionStore,");
        code.Should().NotContain("AddFoundryAgentSessionStore", "a store registered elsewhere would replace this one");
    }
}
