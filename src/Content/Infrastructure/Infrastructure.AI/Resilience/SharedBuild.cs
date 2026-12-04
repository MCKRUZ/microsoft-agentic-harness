namespace Infrastructure.AI.Resilience;

/// <summary>
/// Builds a value once and shares it. Callers at the same time share one build, a success is kept, and a failure is
/// replaced by the next call's build.
/// </summary>
/// <remarks>
/// A <see cref="Lazy{T}"/> holding a task cannot do this: an asynchronous build's error is stored in the task, so the
/// <see cref="Lazy{T}"/> keeps the failed task.
/// </remarks>
/// <typeparam name="T">The type of value that is built.</typeparam>
/// <param name="build">
/// Builds the value. It gets no caller's token, because the other callers still need the result when one cancels.
/// </param>
internal sealed class SharedBuild<T>(Func<Task<T>> build)
{
    private readonly Lock _lock = new();
    private Task<T>? _current;

    /// <summary>Returns the built value, starting a build if there is none or the last one failed.</summary>
    /// <param name="cancellationToken">Stops this caller's wait. It does not stop the build.</param>
    /// <returns>The shared value, or the error the build failed with, as the same exception object.</returns>
    public Task<T> GetAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<T>? started = null;
        Task<T> current;

        lock (_lock)
        {
            if (_current is null or { IsFaulted: true })
            {
                // Without this option, the callers waiting for the result would run inside SetResult.
                started = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                _current = started.Task;
            }

            current = _current;
        }

        // Outside the lock, because a build can do a lot of work before its first await.
        if (started is not null)
            _ = RunAsync(started);

        return current.WaitAsync(cancellationToken);
    }

    private async Task RunAsync(TaskCompletionSource<T> result)
    {
        try
        {
            result.SetResult(await build());
        }
        catch (Exception ex)
        {
            // SetException is used for a cancellation too, so that callers get the original exception object.
            result.SetException(ex);

            // Reading it marks it as observed, because every caller may have stopped waiting.
            _ = result.Task.Exception;
        }
    }
}
