namespace Application.Common.Logging;

/// <summary>
/// Owns the background thread a log provider uses to drain its message queue: starting it, and stopping it without
/// ever freeing anything a thread that outlived its stop still uses.
/// </summary>
/// <remarks>
/// <para>
/// A drain thread is stopped by cancelling its token and joining it for a bounded time. A thread can outlive that
/// join: blocked on a slow disk, on a pipe client that stopped reading, or starved of CPU. Disposing its token source
/// or its provider's queue under it makes its next touch throw on a dedicated thread, which kills the process. So the
/// token source is disposed only after a successful join, and <see cref="ThreadOutlivedStop"/> tells the provider not
/// to dispose its queue. An outliving thread is a background thread and exits on its own once it sees cancellation;
/// what it holds is left to it and the GC.
/// </para>
/// <para>
/// Each thread captures its own token when it starts, so it never reads the token source after a later
/// <see cref="Start"/> or <see cref="Stop"/> has replaced or freed it.
/// </para>
/// </remarks>
internal sealed class LogDrainThread
{
    private static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(2);

    private readonly object _gate;
    private Thread? _thread;
    private CancellationTokenSource? _cts;
    private volatile bool _threadOutlivedStop;

    /// <summary>Initializes a new instance of the <see cref="LogDrainThread"/> class.</summary>
    /// <param name="gate">
    /// The provider's own lock: the one it holds while starting a run. <see cref="Stop"/> takes it to find the
    /// running thread, so a stop that races a run start waits for that start to finish and then joins the new thread,
    /// instead of missing it. Pass a fresh object when the provider has no such lock.
    /// </param>
    internal LogDrainThread(object gate)
    {
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
    }

    /// <summary>
    /// Gets whether any thread this instance started was left running: it outlived its join, or was abandoned. The
    /// provider must then leave its queue undisposed, because that thread may still read it.
    /// </summary>
    internal bool ThreadOutlivedStop => _threadOutlivedStop;

    /// <summary>Starts a drain thread that runs <paramref name="drain"/> with its own cancellation token.</summary>
    /// <param name="name">The thread name, shown in debuggers and dumps.</param>
    /// <param name="drain">The drain loop. It returns once its token is cancelled.</param>
    /// <remarks>Call <see cref="Abandon"/> or <see cref="Stop"/> first if a thread may already be running.</remarks>
    internal void Start(string name, Action<CancellationToken> drain)
    {
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var thread = new Thread(() => drain(token)) { IsBackground = true, Name = name };

        // Started inside the lock: a Stop that finds this thread must never find it unstarted, because joining an
        // unstarted thread throws.
        lock (_gate)
        {
            _cts = cts;
            _thread = thread;
            thread.Start();
        }
    }

    /// <summary>
    /// Cancels the running thread without waiting for it, and stops tracking it.
    /// </summary>
    /// <remarks>
    /// For a caller that holds a lock the thread needs to finish, so it cannot be joined. The provider takes its lock,
    /// then a concurrent run start can begin a thread between this caller's <see cref="Stop"/> and its lock; this
    /// cancels that thread so it is never left running with nothing to stop it. It counts as a thread that outlived
    /// its stop.
    /// </remarks>
    internal void Abandon()
    {
        lock (_gate)
        {
            if (_thread is null)
                return;

            _cts?.Cancel();
            _cts = null;
            _thread = null;
            _threadOutlivedStop = true;
        }
    }

    /// <summary>
    /// Cancels the running thread and waits a bounded time for it to finish. Disposes its token source only if it did.
    /// </summary>
    /// <remarks>
    /// <b>Call this without holding any lock the drain loop takes.</b> A loop that has already dequeued an entry still
    /// takes the provider's lock to write it, so joining it while holding that lock deadlocks the two until the
    /// timeout, and the entry is lost when the writers close.
    /// </remarks>
    internal void Stop()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            thread = _thread;
            cts = _cts;
            _thread = null;
            _cts = null;
            cts?.Cancel();
        }

        if (thread is not null && !thread.Join(JoinTimeout))
        {
            _threadOutlivedStop = true;
            return;
        }

        cts?.Dispose();
    }
}
