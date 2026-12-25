namespace LiveTranslator.Core.Pipeline;

/// <summary>
/// Runs a step over and over on a dedicated thread until stopped. Two guarantees matter to a UI that
/// owns one: <see cref="Stop"/> cancels a step that is waiting instead of waiting for it, and an
/// exception from a step is reported and retried — on a bare thread it would end the process.
/// </summary>
public sealed class PollingThread
{
    private readonly string _name;
    private readonly Func<CancellationToken, TimeSpan> _step;
    private readonly Func<Exception, TimeSpan> _onError;
    private readonly object _gate = new();     // guards _run; never held while a step runs
    private readonly object _stepGate = new(); // a step that outlived Stop() finishes before the next run starts
    private (Thread Thread, CancellationTokenSource Cts)? _run;

    /// <param name="step">One round of work; returns how long to wait before the next. Long waits must observe the token.</param>
    /// <param name="onError">Handles an exception from the step; returns how long to wait before trying again.</param>
    public PollingThread(string name, Func<CancellationToken, TimeSpan> step, Func<Exception, TimeSpan> onError)
    {
        _name = name;
        _step = step;
        _onError = onError;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_run is not null)
                return;
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            // New threads are MTA by default, which UI Automation clients need.
            var thread = new Thread(() => Loop(token)) { IsBackground = true, Name = _name, Priority = ThreadPriority.AboveNormal };
            _run = (thread, cts);
            thread.Start();
        }
    }

    /// <summary>Cancels the current step and waits for the thread to end, but no longer than <paramref name="timeout"/>.</summary>
    /// <returns>False when the step ignored the cancellation and is still running.</returns>
    public bool Stop(TimeSpan timeout)
    {
        (Thread Thread, CancellationTokenSource Cts) run;
        lock (_gate)
        {
            if (_run is not { } current)
                return true;
            run = current;
            _run = null;
        }
        run.Cts.Cancel();
        if (!run.Thread.Join(timeout))
            return false; // the source stays undisposed: the thread still uses its token
        run.Cts.Dispose();
        return true;
    }

    private void Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan delay;
            lock (_stepGate)
            {
                if (ct.IsCancellationRequested)
                    return;
                try
                {
                    delay = _step(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                        return;
                    delay = _onError(ex);
                }
            }
            ct.WaitHandle.WaitOne(delay);
        }
    }
}
