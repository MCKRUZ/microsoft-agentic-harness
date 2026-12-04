using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using Domain.Common.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Application.Common.Logging;

/// <summary>
/// An <see cref="ILoggerProvider"/> that streams log entries to a named pipe server
/// for real-time consumption by external viewers. The server auto-reconnects when
/// clients disconnect and drops messages non-blocking when the queue is full.
/// </summary>
/// <remarks>
/// Connect from another terminal with:
/// <code>
/// # Windows (PowerShell)
/// Get-Content \\.\pipe\agentic-harness-logs -Wait
///
/// # Linux/macOS
/// cat /tmp/agentic-harness-logs
/// </code>
/// The pipe name is configurable via <c>LoggingConfig.PipeName</c>.
/// </remarks>
public sealed class NamedPipeLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, NamedPipeLogger> _loggers = new();
    private readonly BlockingCollection<string> _messageQueue = new(500);
    private readonly IOptionsMonitor<LoggingConfig> _config;
    private readonly IExternalScopeProvider? _scopeProvider;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _backgroundThread;

    /// <summary>
    /// Initializes a new instance of the <see cref="NamedPipeLoggerProvider"/> class.
    /// Starts the background pipe server thread immediately.
    /// </summary>
    /// <param name="config">Application configuration for pipe name resolution.</param>
    /// <param name="scopeProvider">Optional scope provider for agent context propagation.</param>
    public NamedPipeLoggerProvider(IOptionsMonitor<LoggingConfig> config, IExternalScopeProvider? scopeProvider = null)
    {
        _config = config;
        _scopeProvider = scopeProvider;
        var token = _cts.Token;
        _backgroundThread = new Thread(() => ProcessMessageQueue(token))
        {
            IsBackground = true,
            Name = "NamedPipeLogger"
        };
        _backgroundThread.Start();
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new NamedPipeLogger(name, this, _scopeProvider));

    /// <summary>
    /// Enqueues a message for streaming to connected pipe clients.
    /// Non-blocking; drops the message if the queue is full, or once the provider is disposed.
    /// </summary>
    /// <remarks>
    /// The host writes its last lines ("Hosting stopped") after the logger providers are disposed. Logging must never
    /// throw, so a message that arrives then is dropped; the check and the catch together cover a dispose that races it.
    /// </remarks>
    /// <param name="message">The formatted log message to stream.</param>
    internal void WriteMessage(string message)
    {
        if (_disposed)
            return;

        try
        {
            _messageQueue.TryAdd(message);
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check and the add.
        }
    }

    private static readonly UTF8Encoding PipeEncoding = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Pause before retrying after the pipe could not be created or connected. The pipe allows one server instance, so
    /// a second provider with the same name fails on every attempt; retrying at once would spin a core for good.
    /// </summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private void ProcessMessageQueue(CancellationToken token)
    {
        var pipeName = _config.CurrentValue.PipeName;

        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            StreamWriter? writer = null;
            string? pendingMessage = null;
            var backOff = false;

            try
            {
                pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.Out,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                pipe.WaitForConnectionAsync(token).Wait(token);
                writer = new StreamWriter(pipe, PipeEncoding)
                {
                    AutoFlush = true,
                    NewLine = "\n"
                };

                while (!token.IsCancellationRequested)
                {
                    var message = _messageQueue.Take(token);
                    pendingMessage = message;

                    try
                    {
                        writer.WriteLine(message);
                        pendingMessage = null;
                    }
                    catch (IOException)
                    {
                        // Broken pipe: preserve the unsent message so the next client sees it.
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        // Pipe closed mid-write.
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                // Pipe busy (another server holds the name) or client disconnect during connect/setup; loop back.
                backOff = true;
            }
            catch (Exception)
            {
                // Swallow to keep the thread alive; cannot log from the logger without recursion.
                backOff = true;
            }
            finally
            {
                // StreamWriter.Dispose flushes and can throw on a broken pipe — guard it.
                try { writer?.Dispose(); } catch { }
                try { pipe?.Dispose(); } catch { }

                // Requeue any message that was dequeued but never made it onto the wire.
                if (pendingMessage is not null && !token.IsCancellationRequested)
                    _messageQueue.TryAdd(pendingMessage);
            }

            // Wait with the pipe released; cancellation wakes the wait at once. A client that disconnects mid-write
            // leaves the inner loop by `break`, not a catch, so it reconnects without this pause.
            if (backOff)
                token.WaitHandle.WaitOne(RetryDelay);
        }
    }

    private volatile bool _disposed;

    /// <inheritdoc />
    /// <remarks>
    /// The token source and the queue are disposed only if the worker exits within the bounded join. A worker blocked
    /// in a write to a client that stopped reading can outlive it; freeing them under that worker would make its next
    /// touch throw on a dedicated thread and kill the process. It is a background thread and exits on its own once its
    /// write fails and it sees cancellation, so the two are left to it and the GC.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        if (!_backgroundThread.Join(TimeSpan.FromSeconds(2)))
            return;

        _cts.Dispose();
        _messageQueue.Dispose();
    }
}
