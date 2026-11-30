using Application.AI.Common.Interfaces.AI;
using Application.AI.Common.Services.AI;
using Domain.Common.Config;
using Domain.Common.Config.AI.Conversations;
using Infrastructure.AI.Conversations;
using Infrastructure.AI.Extensions;
using Infrastructure.AI.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Application.AI.Common.Extensions;
using Application.AI.Common.Interfaces.Compliance;
using Application.AI.Common.Services.Compliance;
using Domain.Common.Compliance;

namespace Infrastructure.AI;

public static partial class DependencyInjection
{
    /// <summary>
    /// Registers the durable conversation transcript store, backed by whichever provider
    /// <see cref="ConversationsConfig.Provider"/> selects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This lives in Infrastructure rather than in a host's own composition because the transcript
    /// store is shared: the interactive AgentHub host and the Execution API both read and write the
    /// same conversations. While the registration belonged to <c>Presentation.AgentHub</c> the
    /// harness had the capability exactly once, reachable only from its interactive entry point.
    /// </para>
    /// <para>
    /// <strong>Singleton is load-bearing for the file-backed provider.</strong>
    /// <see cref="FileSystemConversationStore"/> serialises all of its file I/O behind one
    /// <see cref="SemaphoreSlim"/>; a scoped or transient registration would hand out several stores
    /// with several semaphores and lose that serialisation.
    /// <see cref="EfCoreConversationStore"/> holds no such state — it takes a context factory and
    /// creates a short-lived context per operation — but is registered the same way so the lifetime
    /// does not change under the host when the provider does.
    /// </para>
    /// </remarks>
    private static void RegisterConversationStore(IServiceCollection services, AppConfig appConfig)
    {
        // Hand the config section straight through rather than copying its properties across. The
        // source and target are the same type, so a property-by-property projection would only add a
        // place to forget: a setting added to ConversationsConfig later would silently keep its
        // default with every test still green. Same idiom as the ModelRouting/KnowledgeBridge
        // registrations in DependencyInjection.cs.
        services.AddSingleton(Options.Create(appConfig.AI.Conversations));

        // Both stores stamp CreatedAt/UpdatedAt from this, so a host that supplies its own clock is
        // obeyed whichever provider is live. Keeps Infrastructure.AI standalone-safe: composed hosts
        // already register TimeProvider.System through the planner registration and
        // Application.Common, and TryAdd lets whichever ran first win rather than fighting over it.
        services.TryAddSingleton(TimeProvider.System);

        // Registered for both providers, and unconditionally rather than only when the ceiling is off.
        // Deciding here which message applies would put the condition in one file and the wording in
        // another, and the two would drift; the disclosure reads the configuration itself and says what
        // it finds. Both trackers fall silent below a positive ceiling, which is how the budget shipped
        // switched off and stayed unnoticed (issues #256, #279).
        services.AddHostedService<ConversationBudgetStartupDisclosure>();

        // Both providers' stores and budget trackers erase one person's data (#900); forwarded through the interface
        // so erasure reaches whichever pair the branch below registers.
        services.AddPersonalDataEraser<IConversationStore>(ErasureStage.Conversations);
        services.AddPersonalDataEraser<IConversationBudgetTracker>(ErasureStage.AfterConversations);
        services.AddPersonalDataExporter<IConversationStore>();

        // Conversations nobody has used for the configured period are deleted with what belongs to them (#901). The
        // idle-conversation source is forwarded from whichever store the branch below registers; a replacement store that
        // cannot list idle conversations forwards null, and then nothing expires. The sweep is registered unconditionally
        // and reads its switch live, like the budget sweep. The holder keeps a closing scope from disposing the store.
        services.AddScoped<IIdleConversationSource>(sp => sp.GetService<IConversationStore>() is IIdleConversationSource source
            ? new ForwardedIdleConversationSource(source)
            : null!);
        services.AddScoped<IConversationExpiry, ConversationExpiry>();
        services.AddHostedService<ConversationRetentionService>();

        if (appConfig.AI.Conversations.Provider == ConversationStoreProvider.FileSystem)
        {
            services.AddSingleton<IConversationStore, FileSystemConversationStore>();

            // Matched to the store on purpose. The file-backed store is safe in one process, so a
            // lease that reaches only that far loses nothing; a durable lease paired with it would
            // serialise turns the store cannot survive anyway.
            services.AddSingleton<IConversationTurnLease, InProcessConversationTurnLease>();

            // Same reasoning a third time. A budget that reaches only this process is exactly as far
            // as this store's transcripts do, so nothing is under-enforced that was not already
            // single-host; and a durable budget here would need a database this provider never opens.
            services.AddSingleton<IConversationBudgetTracker, InProcessConversationBudgetTracker>();
            return;
        }

        RegisterConversationDbContext(services, appConfig.AI.Conversations);
        services.AddSingleton<IConversationStore, EfCoreConversationStore>();

        // Checked here as well as in the constructor, and the duplication is the point: this
        // registration runs at startup, whereas the constructor runs whenever the singleton is first
        // resolved — which, for a lease, is the first turn somebody tries to take. A misconfigured
        // expiry should stop the host coming up, not surface as a failed conversation later.
        SqliteConversationTurnLease.Validate(
            appConfig.AI.Conversations.TurnLease, nameof(appConfig));

        // Singleton for the same reason the store is: the lease's state is the conversation row, and
        // an instance holds only configuration, so nothing is gained by a shorter lifetime.
        services.AddSingleton<IConversationTurnLease, SqliteConversationTurnLease>();

        // The third member of the same choice. A conversation whose transcript is shared between hosts
        // but whose token ceiling is not lets each host enforce a private copy of one number, and the
        // conversation spends roughly twice it (issue #245).
        //
        // Registered by concrete type with the interface forwarding to it, rather than the usual
        // interface-to-implementation pair, so the retention sweep below and every budget caller share
        // one instance. Two registrations of the implementation would give two, each holding its own
        // schema initializer, and the resulting double schema check is the kind of thing that works
        // until it does not.
        services.AddSingleton<SqliteConversationBudgetTracker>();
        services.AddSingleton<IConversationBudgetTracker>(
            sp => sp.GetRequiredService<SqliteConversationBudgetTracker>());

        // Nothing removes a budget row when a conversation is deleted — the interactive callers never
        // release, because a turn ending is not a conversation ending — so before this the table only
        // grew. Registered unconditionally rather than behind the retention switch: the switch is read
        // live on every tick, so a host can turn the sweep on without restarting, and a service that
        // exists but declines to act is easier to explain than one that silently was never created
        // (issue #253).
        services.AddHostedService<ConversationBudgetRetentionService>();
    }

    /// <summary>
    /// Registers the SQLite-backed <see cref="ConversationDbContext"/> and its schema initializer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Registered only for the SQLite provider. Nothing outside this store resolves the context, so
    /// the conditional cannot leave another service with an unsatisfiable dependency under
    /// <c>ValidateOnBuild</c>.
    /// </para>
    /// <para>
    /// <see cref="SchemaInitializer{TContext}"/> both creates these tables and reconciles a database
    /// that predates a later column or index. That second step is not idle here: these tables shipped
    /// one release ago, so a consumer already has a <c>conversations.db</c> built from the original
    /// model, and <c>EnsureCreated</c> alone would never give it anything added since.
    /// </para>
    /// <para>
    /// It also leaves the database in write-ahead-log mode, which is what lets one host read a
    /// transcript while another appends to it — under the default rollback journal a writer locks the
    /// whole database and the other host waits out its busy timeout. EF Core's SQLite creator sets
    /// that itself, so nothing here has to; <c>EfCoreConversationStoreTests.Database_IsInWalMode</c>
    /// is the guard that says so out loud, because the multi-host promise depends on it and a
    /// provider change could take it away silently.
    /// </para>
    /// <para>
    /// No <c>SqliteVersionInterceptor</c>: these entities carry no version column deliberately —
    /// see <see cref="Persistence.Entities.ConversationEntity"/> for why a concurrency token would be
    /// a regression here rather than a safeguard.
    /// </para>
    /// </remarks>
    private static void RegisterConversationDbContext(IServiceCollection services, ConversationsConfig config)
    {
        // Checked before combining. A blank value combines to the base directory itself, whose parent
        // is a perfectly good directory name — so the root guard below would pass it through and
        // SQLite would be handed a directory as its DataSource, failing at first use instead of here.
        if (string.IsNullOrWhiteSpace(config.DatabasePath))
        {
            throw new ArgumentException(
                "AppConfig:AI:Conversations:DatabasePath must be set when the Sqlite provider is "
                + "selected.",
                nameof(config));
        }

        var databasePath = Path.Combine(AppContext.BaseDirectory, config.DatabasePath);

        // Deliberately NOT containment-checked the way GovernanceStatePaths checks the
        // governance-state database. That one holds approval verdicts and must stay inside the
        // application directory; this one is meant to be shareable, and two hosts continuing each
        // other's conversations can only do that through a path outside either host's own output
        // directory. Constraining it here would forbid the arrangement the provider exists for.
        var directory = Path.GetDirectoryName(databasePath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ArgumentException(
                "AppConfig:AI:Conversations:DatabasePath must name a file in a directory, not a "
                + "filesystem root.",
                nameof(config));
        }

        // NOT owner-only (#660 considered this, reverted after review): the remark above documents
        // that this path is deliberately shared across hosts that continue each other's
        // conversations, and nothing in config guarantees those hosts run under the same service
        // account. Locking this to 0700 would silently break that arrangement for any deployment
        // where they don't -- tightening it needs an explicit same-account deployment guarantee
        // first, tracked separately rather than assumed here.
        Directory.CreateDirectory(directory);

        services.AddDbContextFactory<ConversationDbContext>(options => options
            .UseSqliteWithSecureDelete($"DataSource={databasePath}"));

        services.AddSingleton<SchemaInitializer<ConversationDbContext>>();
    }
}
