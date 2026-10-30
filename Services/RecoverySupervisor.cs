namespace PodBridge.Services;

/// <summary>Independent, bounded recovery lanes. An unavailable inventory cannot stall BLE recovery.</summary>
public sealed class RecoverySupervisor
{
    private int _busy;
    public async Task RunOnceAsync(Func<CancellationToken, Task> scanner, Func<CancellationToken, Task> inventory,
        TimeSpan deadline, CancellationToken lifetime, Action<string> report)
    {
        if (lifetime.IsCancellationRequested || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        try { await Task.WhenAll(Attempt("scanner", scanner), Attempt("inventory", inventory)); }
        finally { Volatile.Write(ref _busy, 0); }

        async Task Attempt(string lane, Func<CancellationToken, Task> operation)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            bounded.CancelAfter(deadline);
            try { await operation(bounded.Token).WaitAsync(bounded.Token); }
            catch (OperationCanceledException) { if (!lifetime.IsCancellationRequested) report("recovery-timeout " + lane); }
            catch (Exception error) { report("recovery-error " + lane + " " + error.GetType().Name); }
        }
    }
}
