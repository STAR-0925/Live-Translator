using System.Diagnostics;

using LiveTranslator.Core.Pipeline;

namespace LiveTranslator.Core.Tests;

public class PollingThreadTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static TimeSpan Unexpected(Exception ex) => throw new InvalidOperationException("no error expected", ex);

    [Fact]
    public async Task Stop_interrupts_a_step_that_is_waiting()
    {
        // Pausing while the reader waits for Live Captions to start used to freeze the window until it had.
        using var waiting = new ManualResetEventSlim();
        var poller = new PollingThread("test", ct =>
        {
            waiting.Set();
            ct.WaitHandle.WaitOne(Long);
            ct.ThrowIfCancellationRequested();
            return Soon;
        }, Unexpected);
        poller.Start();
        await TestData.WaitUntil(() => waiting.IsSet);

        var sw = Stopwatch.StartNew();
        Assert.True(poller.Stop(Long));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Stop_interrupts_the_pause_between_steps()
    {
        int steps = 0;
        var poller = new PollingThread("test", _ => { Interlocked.Increment(ref steps); return Long; }, Unexpected);
        poller.Start();
        await TestData.WaitUntil(() => Volatile.Read(ref steps) == 1);

        var sw = Stopwatch.StartNew();
        Assert.True(poller.Stop(Long));

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Any_exception_is_reported_and_the_step_tried_again()
    {
        // Unhandled on a thread of its own, each of these would end the process.
        Exception[] failures = [new TimeoutException(), new UnauthorizedAccessException(), new OperationCanceledException(), new Exception("other")];
        var reported = new List<Exception>();
        int steps = 0;
        var poller = new PollingThread("test", _ =>
        {
            var step = Interlocked.Increment(ref steps);
            return step <= failures.Length ? throw failures[step - 1] : Soon;
        }, ex => { reported.Add(ex); return Soon; });

        poller.Start();
        await TestData.WaitUntil(() => Volatile.Read(ref steps) > failures.Length + 2);
        Assert.True(poller.Stop(Long));

        Assert.Equal(failures, reported);
    }

    [Fact]
    public async Task Restart_never_runs_two_steps_at_once_even_if_the_old_one_ignored_the_stop()
    {
        using var release = new ManualResetEventSlim();
        int steps = 0, running = 0, most = 0;
        var poller = new PollingThread("test", _ =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            if (Interlocked.Increment(ref steps) == 1)
                release.Wait(Long);
            Interlocked.Decrement(ref running);
            return Soon;
        }, Unexpected);
        poller.Start();
        await TestData.WaitUntil(() => Volatile.Read(ref steps) == 1);

        Assert.False(poller.Stop(TimeSpan.FromMilliseconds(20))); // the caller is not held up
        poller.Start();
        poller.Start(); // already running: no second thread
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref steps));
        release.Set();
        await TestData.WaitUntil(() => Volatile.Read(ref steps) > 5);
        Assert.True(poller.Stop(Long));
        var after = steps;
        await Task.Delay(30);

        Assert.Equal(1, most);
        Assert.Equal(after, steps);
    }
}
