using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Presentation.ExecutionApi.LoadTarget;

// SCRATCH ONLY: prints EF connection/transaction/command durations to find where submit time goes.
internal sealed class EfTimingProbe : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
{
    public static void Install() => DiagnosticListener.AllListeners.Subscribe(new EfTimingProbe());
    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.EntityFrameworkCore") listener.Subscribe(this);
    }
    public void OnNext(KeyValuePair<string, object?> e)
    {
        var ms = e.Value switch
        {
            TransactionEndEventData t => t.Duration.TotalMilliseconds,
            ConnectionEndEventData c => c.Duration.TotalMilliseconds,
            CommandExecutedEventData x => x.Duration.TotalMilliseconds,
            _ => -1
        };
        if (ms >= 0) Console.Out.WriteLine($"EFT {e.Key[(e.Key.LastIndexOf('.') + 1)..]} {ms:F1}");
    }
    public void OnCompleted() { }
    public void OnError(Exception error) { }
}
