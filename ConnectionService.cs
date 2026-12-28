namespace AetherGui;

// Called on the UI thread; the loop owns both cancellation sources until it unwinds.
internal sealed class ConnectionService
{
    private CancellationTokenSource? _session;
    private CancellationTokenSource? _attempt;
    private bool _nextRequested;

    public bool IsRunning => _session is not null;
    public CancellationToken? AttemptToken => _attempt?.Token;
    // Set by the connect callback to run this preset again right away (network change, new scan, ...).
    public Preset? Retry { get; set; }

    public void Disconnect() => _session?.Cancel();

    public void Next()
    {
        if (_session is null) return;
        _nextRequested = true;
        _attempt?.Cancel();
    }

    // Auto tries the current ranked list once per cycle; a manual choice repeats until Next.
    // The steps in first run once before that; the caller empties the queue when one of them connects.
    // beforeTry runs ahead of every try with the current choice and may refill that queue.
    public async Task RunAsync(int chosen, Func<Preset, CancellationToken, Task> connect,
        Func<CancellationToken, Task<bool>> prepare,
        Func<IEnumerable<Preset>> autoOrder, Action<int> onNext, Queue<Func<CancellationToken, Task>>? first = null,
        Func<int, CancellationToken, Task>? beforeTry = null)
    {
        if (IsRunning) throw new InvalidOperationException("Connection loop already running.");
        using var session = new CancellationTokenSource();
        _session = session;
        var ct = session.Token;
        try
        {
            if (!await prepare(ct)) return;
            var untried = new Queue<Preset>();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _attempt = attempt;
                try
                {
                    if (_nextRequested) attempt.Cancel();
                    if (beforeTry is not null) await beforeTry(chosen, attempt.Token);
                    var step = first is { Count: > 0 } ? first.Dequeue() : null;
                    if (step is not null) await step(attempt.Token);
                    else
                    {
                        if (untried.Count == 0)
                            untried = new Queue<Preset>(chosen < 0 ? autoOrder() : [Aether.Presets[chosen]]);
                        await connect(untried.Dequeue(), attempt.Token);
                    }
                    if (Retry is { } retry) untried = new Queue<Preset>([retry, .. untried]);
                    if (step is null) await Task.Delay(1000, attempt.Token);
                }
                catch (OperationCanceledException) when (_nextRequested && !ct.IsCancellationRequested)
                {
                    if (chosen >= 0) chosen = Aether.NextPresetIndex(chosen);
                    onNext(chosen);
                }
                finally
                {
                    _attempt = null;
                    _nextRequested = false;
                    Retry = null;
                    attempt.Cancel(); // end any auxiliary work before starting another preset
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            session.Cancel(); // also closes the session-owned proxy listener after an unexpected failure
            _nextRequested = false;
            _session = null;
        }
    }
}
