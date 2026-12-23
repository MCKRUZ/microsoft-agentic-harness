using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Presentation.ExecutionApi.LoadTarget;

// SCRATCH ONLY, never committed: records every request and every EF connection/transaction/command with its
// request's trace id, so a slow submit can be broken down into where its time went.
internal sealed class TailProbe : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    private static readonly ConcurrentQueue<string> Lines = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly DateTime Origin = DateTime.UtcNow;

    public static void Install(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "tail-probe.csv");
        File.WriteAllText(path, $"origin_utc,{Origin:O}\nkind,end_ms,trace,duration_ms,thread,detail\n");
        var writer = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(500);
                var sb = new System.Text.StringBuilder();
                while (Lines.TryDequeue(out var line)) sb.Append(line).Append('\n');
                if (sb.Length > 0) File.AppendAllText(path, sb.ToString());
            }
        }) { IsBackground = true, Name = "tail-probe" };
        writer.Start();
        DiagnosticListener.AllListeners.Subscribe(new TailProbe());
    }


    // SCRATCH experiment B: checkpoint every database under the state root in the background, once a second,
    // so no request commit ever runs one. Pair with SCRATCH_PRAGMAS="PRAGMA wal_autocheckpoint = 0;".
    public static void StartBackgroundCheckpoints(string stateRoot)
    {
        if (Environment.GetEnvironmentVariable("SCRATCH_BG_CHECKPOINT") != "1") return;
        Console.WriteLine("SCRATCH background checkpoints on");
        new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(1000);
                foreach (var db in Directory.EnumerateFiles(stateRoot, "*.db", SearchOption.AllDirectories))
                {
                    if (!File.Exists(db + "-wal")) continue;
                    try
                    {
                        var started = Clock.Elapsed.TotalMilliseconds;
                        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False");
                        c.Open();
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
                        cmd.ExecuteNonQuery();
                        Add("ckpt", Clock.Elapsed.TotalMilliseconds, "-", Clock.Elapsed.TotalMilliseconds - started, Environment.CurrentManagedThreadId, Path.GetFileName(db));
                    }
                    catch (Exception ex) { Add("ckpt-err", Clock.Elapsed.TotalMilliseconds, "-", 0, 0, ex.GetType().Name); }
                }
            }
        }) { IsBackground = true, Name = "scratch-ckpt" }.Start();
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name is "Microsoft.EntityFrameworkCore" or "Microsoft.AspNetCore") listener.Subscribe(this);
    }

    public void OnNext(KeyValuePair<string, object?> e)
    {
        var trace = Activity.Current?.TraceId.ToString() ?? "-";
        var now = Clock.Elapsed.TotalMilliseconds;
        var thread = Environment.CurrentManagedThreadId;
        switch (e.Value)
        {
            case HttpContext http when e.Key == "Microsoft.AspNetCore.Hosting.HttpRequestIn.Stop":
                var duration = Activity.Current?.Duration.TotalMilliseconds ?? -1;
                Add("req", now, trace, duration, thread, $"{http.Request.Method} {http.Request.Path} {http.Response.StatusCode}");
                break;
            case TransactionEndEventData t:
                Add("tx", now, trace, t.Duration.TotalMilliseconds, thread, e.Key[(e.Key.LastIndexOf('.') + 1)..]);
                break;
            case ConnectionEndEventData c:
                Add("conn", now, trace, c.Duration.TotalMilliseconds, thread, e.Key[(e.Key.LastIndexOf('.') + 1)..]);
                break;
            case CommandExecutedEventData x:
                var text = x.Command.CommandText.Replace('\n', ' ').Replace('\r', ' ').Replace(',', ' ');
                Add("cmd", now, trace, x.Duration.TotalMilliseconds, thread, text.Length > 60 ? text[..60] : text);
                break;
        }
    }

    private static void Add(string kind, double now, string trace, double ms, int thread, string detail) =>
        Lines.Enqueue($"{kind},{now:F1},{trace},{ms:F1},{thread},{detail}");

    public void OnCompleted() { }
    public void OnError(Exception error) { }
}
