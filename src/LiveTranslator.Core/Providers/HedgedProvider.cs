using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace LiveTranslator.Core.Providers;

/// <summary>
/// Hedged request: if the primary provider has not produced its first token within the delay
/// (or fails, or answers without any text), the backup is started too, and whichever streams first
/// wins; the loser is cancelled.
/// Cuts tail latency caused by a slow or overloaded endpoint without doubling normal cost.
/// </summary>
public sealed class HedgedProvider : ITranslationProvider
{
    private readonly ITranslationProvider _primary;
    private readonly ITranslationProvider _backup;
    private readonly TimeSpan _delay;

    public HedgedProvider(ITranslationProvider primary, ITranslationProvider backup, TimeSpan delay)
    {
        _primary = primary;
        _backup = backup;
        _delay = delay;
    }

    public string Name => $"{_primary.Name} ⇄ {_backup.Name}";

    public async IAsyncEnumerable<string> TranslateStreamAsync(
        TranslationRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<Item>(new UnboundedChannelOptions { SingleReader = true });
        var sources = new[] { CancellationTokenSource.CreateLinkedTokenSource(ct), CancellationTokenSource.CreateLinkedTokenSource(ct) };
        var traces = new[] { new RequestTrace(request.Trace), new RequestTrace(request.Trace) };
        var pumps = new List<Task> { Task.Run(() => PumpAsync(_primary, 0, request with { Trace = traces[0] }, channel.Writer, sources[0].Token)) };
        var errors = new Exception?[2];
        var empty = new bool[2];
        var backupStarted = false;
        var winner = -1;
        var delayTask = Task.Delay(_delay, ct);

        try
        {
            while (true)
            {
                var readTask = channel.Reader.ReadAsync(ct).AsTask();
                if (!backupStarted && winner < 0 &&
                    await Task.WhenAny(readTask, delayTask).ConfigureAwait(false) == delayTask &&
                    !readTask.IsCompleted && !ct.IsCancellationRequested)
                {
                    StartBackup();
                }
                var item = await readTask.ConfigureAwait(false);

                switch (item.Kind)
                {
                    case ItemKind.Chunk:
                        if (winner < 0)
                        {
                            winner = item.Source;
                            sources[1 - winner].Cancel();
                        }
                        if (item.Source == winner)
                            yield return item.Text!;
                        break;

                    case ItemKind.Done:
                        if (item.Source == winner)
                        {
                            request.Trace?.SetFinishReason(traces[winner].FinishReason);
                            yield break;
                        }
                        // Without any text it is no answer (e.g. the token budget went into thinking): the other one may do better.
                        empty[item.Source] = true;
                        if (winner < 0 && GiveUp())
                            yield break;
                        break;

                    case ItemKind.Error:
                        errors[item.Source] = item.Error;
                        if (item.Source == winner)
                            ExceptionDispatchInfo.Throw(item.Error!);
                        if (winner < 0 && GiveUp())
                            yield break;
                        break;
                }
            }
        }
        finally
        {
            sources[0].Cancel();
            sources[1].Cancel();
            // Dispose only after the pumps observed cancellation, so they never touch a disposed source.
            _ = Task.WhenAll(pumps).ContinueWith(_ =>
            {
                sources[0].Dispose();
                sources[1].Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        // One copy ended without an answer: start or await the other. Once both have, the outcome is the
        // primary's: its error, or true to end with an empty answer.
        bool GiveUp()
        {
            if (!backupStarted)
            {
                StartBackup();
                return false;
            }
            if (!(empty[0] || errors[0] is not null) || !(empty[1] || errors[1] is not null))
                return false;
            if (errors[0] is { } error)
                ExceptionDispatchInfo.Throw(error);
            request.Trace?.SetFinishReason(traces[0].FinishReason);
            return true;
        }

        void StartBackup()
        {
            backupStarted = true;
            pumps.Add(Task.Run(() => PumpAsync(_backup, 1, request with { Trace = traces[1] }, channel.Writer, sources[1].Token)));
        }
    }

    private static async Task PumpAsync(
        ITranslationProvider provider, int source, TranslationRequest request, ChannelWriter<Item> writer, CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in provider.TranslateStreamAsync(request, ct).ConfigureAwait(false))
                writer.TryWrite(new Item(source, ItemKind.Chunk, chunk, null));
            writer.TryWrite(new Item(source, ItemKind.Done, null, null));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            writer.TryWrite(new Item(source, ItemKind.Error, null, ex));
        }
    }

    public Task WarmUpAsync(int connections = 1, CancellationToken ct = default) =>
        Task.WhenAll(_primary.WarmUpAsync(connections, ct), _backup.WarmUpAsync(connections, ct));

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) => _primary.ListModelsAsync(ct);

    private enum ItemKind { Chunk, Done, Error }

    private sealed record Item(int Source, ItemKind Kind, string? Text, Exception? Error);
}
