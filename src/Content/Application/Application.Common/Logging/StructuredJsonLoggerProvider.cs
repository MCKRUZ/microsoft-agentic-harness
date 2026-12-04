using System.Collections.Concurrent;
using System.Text.Json;
using Application.Common.Interfaces.Common;
using Application.Common.Interfaces.Compliance;
using Domain.Common.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Domain.Common.Compliance;

namespace Application.Common.Logging;

/// <summary>
/// An <see cref="ILoggerProvider"/> that writes log entries as JSONL (one JSON object
/// per line) to a run-based output file. Enables machine-parseable log analysis for
/// agent session debugging, token accounting, and tool usage auditing.
/// </summary>
/// <remarks>
/// Follows the same run lifecycle pattern as <see cref="FileLoggerProvider"/>:
/// <see cref="StartNewRun"/> opens a <c>structured.jsonl</c> file,
/// <see cref="CompleteRun"/> flushes and closes it.
/// A background thread drains a bounded queue (capacity 1000).
/// </remarks>
[PersonalDataStore(
    "JSONL log entries with scope properties in {Logging:LogsBasePath}/{runId}/structured.jsonl. A run is deleted once nothing has written to it for Logging:Retention (30 days by default), except the run in progress; runs from before the run marker existed are never swept, and a run another process is writing is protected only by its age. Only written once a run is started (StartNewRun), which nothing in production calls today.",
    PersonalDataCategories.Identifiers | PersonalDataCategories.ConversationContent | PersonalDataCategories.ToolInputsAndOutputs | PersonalDataCategories.PeopleNames | PersonalDataCategories.NetworkTargets | PersonalDataCategories.DiagnosticText,
    PersonalDataKey.Unkeyed,
    RetentionBasis.Configured,
    ErasureSupport.NotSupported,
    ExportSupport.NotSupported)]
public sealed class StructuredJsonLoggerProvider : ILoggerProvider, IStoreRetentionPeriod
{
    private readonly ConcurrentDictionary<string, StructuredJsonLogger> _loggers = new();
    private readonly BlockingCollection<string> _messageQueue = new(1000);
    private readonly IOptionsMonitor<LoggingConfig> _config;
    private readonly IExternalScopeProvider? _scopeProvider;
    private readonly IOwnerOnlyDirectoryCreator _directoryCreator;
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private StreamWriter? _writer;
    private string? _currentRunRoot;
    private Thread? _backgroundThread;
    private CancellationTokenSource? _cts;

    /// <summary>Gets whether a run is currently active and accepting log entries.</summary>
    public bool IsRunActive => _writer is not null;

    /// <inheritdoc />
    /// <remarks>A period below the sweep's floor is refused by the sweep, so it is reported as no period at all.</remarks>
    public TimeSpan? CurrentRetentionPeriod =>
        _config.CurrentValue.Retention is { Enabled: true } retention
        && retention.RetainFor >= RetentionPeriodConfig.MinimumRetainFor
            ? retention.RetainFor
            : null;

    /// <summary>
    /// Initializes a new instance of the <see cref="StructuredJsonLoggerProvider"/> class.
    /// </summary>
    /// <param name="config">Application configuration for resolving log paths.</param>
    /// <param name="directoryCreator">
    /// Creates the per-run log directory with owner-only permissions on POSIX (#672).
    /// </param>
    /// <param name="scopeProvider">Optional scope provider for agent context extraction.</param>
    public StructuredJsonLoggerProvider(
        IOptionsMonitor<LoggingConfig> config,
        IOwnerOnlyDirectoryCreator directoryCreator,
        IExternalScopeProvider? scopeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(directoryCreator);
        _config = config;
        _directoryCreator = directoryCreator;
        _scopeProvider = scopeProvider;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new StructuredJsonLogger(name, this, _scopeProvider));

    /// <summary>
    /// Starts a new JSONL logging run, creating the output file.
    /// </summary>
    /// <param name="runId">Unique identifier for this run.</param>
    /// <param name="phase">Optional phase name for subdirectory organization.</param>
    public void StartNewRun(string runId, string? phase = null)
    {
        // Stop the previous run's drain thread BEFORE taking the lock — see StopDrainThread.
        StopDrainThread();

        lock (_lock)
        {
            AbandonRacingDrainThread();
            // Drain anything the previous run left queued into the previous run's file. The queue is
            // shared across runs, so entries left behind here would otherwise be written into the NEXT
            // run's file and be attributed to the wrong run.
            FlushPendingMessages();
            CloseWriter();

            var basePath = _config.CurrentValue.LogsBasePath;
            if (string.IsNullOrWhiteSpace(basePath))
                return;

            var (runRoot, runPath) = LogRunFolder.Resolve(basePath, runId, phase);

            // Live before any file exists, so the retention sweep cannot delete the folder while it is being opened.
            LogRunFolder.BeginRun(runRoot);
            try
            {
                _directoryCreator.Create(runPath);
                LogRunFolder.WriteMarker(runRoot, runId);

                _writer = new StreamWriter(
                    Path.Combine(runPath, LogRunFolder.StructuredFileName), append: false);
            }
            catch
            {
                LogRunFolder.EndRun(runRoot);
                throw;
            }

            _currentRunRoot = runRoot;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _backgroundThread = new Thread(() => ProcessMessageQueue(token))
            {
                IsBackground = true,
                Name = $"JsonLogger-{runId}"
            };
            _backgroundThread.Start();
        }
    }

    /// <summary>
    /// Completes the current JSONL run, flushing pending entries and closing the file.
    /// </summary>
    public void CompleteRun()
    {
        StopDrainThread();

        lock (_lock)
        {
            AbandonRacingDrainThread();
            FlushPendingMessages();
            CloseWriter();
        }
    }

    /// <summary>
    /// Serializes and enqueues a JSON entry for background writing.
    /// </summary>
    /// <param name="entry">The dictionary of key-value pairs to serialize.</param>
    internal void WriteJsonEntry(Dictionary<string, object?> entry)
    {
        var json = JsonSerializer.Serialize(entry, JsonOptions);
        _messageQueue.TryAdd(json);
    }

    private void ProcessMessageQueue(CancellationToken token)
    {
        try
        {
            foreach (var json in _messageQueue.GetConsumingEnumerable(token))
            {
                lock (_lock)
                {
                    try
                    {
                        _writer?.WriteLine(json);

                        if (_messageQueue.Count == 0)
                            _writer?.Flush();
                    }
                    catch (IOException) { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void FlushPendingMessages()
    {
        while (_messageQueue.TryTake(out var json))
        {
            try { _writer?.WriteLine(json); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Signals the drain thread to stop and waits for it to finish the entry it may already have
    /// dequeued.
    /// </summary>
    /// <remarks>
    /// <b>Must be called WITHOUT holding <c>_lock</c>.</b> <see cref="ProcessMessageQueue"/> takes an
    /// entry off the queue and then acquires <c>_lock</c> to write it, so joining that thread while
    /// holding the lock deadlocks the two until the timeout elapses — and the writer is disposed
    /// immediately afterwards, silently dropping the in-flight entry. Cancelling the token only
    /// unblocks the queue wait; a thread that has already dequeued still writes its entry first, which
    /// is exactly why the join has to happen out here where it can actually make progress.
    /// <para>
    /// The token source is disposed only if the join succeeds, and a timed-out join also stops
    /// <see cref="Dispose"/> from disposing the queue: a thread that outlives the join (blocked on a slow
    /// disk, or starved of CPU) would otherwise hit the freed objects, and an exception on a dedicated
    /// thread kills the process. It is a background thread and exits on its own once it sees
    /// cancellation, so the two are left to it and the GC.
    /// </para>
    /// </remarks>
    private void StopDrainThread()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            thread = _backgroundThread;
            _cts = null;
            _backgroundThread = null;
            cts?.Cancel();
        }

        if (thread is not null && !thread.Join(TimeSpan.FromSeconds(2)))
        {
            _drainThreadOutlivedJoin = true;
            return;
        }

        cts?.Dispose();
    }

    /// <summary>
    /// Cancels a drain thread that a concurrent <see cref="StartNewRun"/> started after this call's
    /// <see cref="StopDrainThread"/>, so that thread is never left running with nothing to stop it.
    /// </summary>
    /// <remarks>
    /// Callers hold <c>_lock</c>, so the thread cannot be joined here (it needs the lock to write). It is treated as one
    /// that outlived its join: its token source and the queue are left to it and the GC.
    /// </remarks>
    private void AbandonRacingDrainThread()
    {
        if (_backgroundThread is null)
            return;

        _cts?.Cancel();
        _cts = null;
        _backgroundThread = null;
        _drainThreadOutlivedJoin = true;
    }

    /// <summary>Disposes the current run's output file. Callers hold <c>_lock</c>.</summary>
    private void CloseWriter()
    {
        _writer?.Dispose();
        _writer = null;
        if (_currentRunRoot is not null)
            LogRunFolder.EndRun(_currentRunRoot);
        _currentRunRoot = null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Safe to call twice. The container disposes this instance once for each registration that resolved it (the
    /// <c>ILoggerProvider</c> one and the concrete one that forwards to it), and a second pass over a disposed queue throws.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        CompleteRun();

        // A drain thread from any run that outlived its join may still be reading the queue; see StopDrainThread.
        if (!_drainThreadOutlivedJoin)
            _messageQueue.Dispose();
    }

    private int _disposed;
    private volatile bool _drainThreadOutlivedJoin;
}
