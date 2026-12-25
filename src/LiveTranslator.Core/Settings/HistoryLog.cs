using System.Text;
using System.Threading.Channels;

namespace LiveTranslator.Core.Settings;

/// <summary>
/// Appends finished translations to a daily TSV file without blocking the caller. A line that cannot
/// be written is dropped: logging must never disturb translation, nor stop because of one bad write.
/// </summary>
public sealed class HistoryLog : IAsyncDisposable
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(2);

    private readonly Channel<(DateTime At, string Source, string Translation)> _queue =
        Channel.CreateUnbounded<(DateTime, string, string)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Action<Exception>? _onError;
    private readonly Task _writer;

    /// <param name="directory">Created on the first write.</param>
    /// <param name="onError">Called on a background thread when writing starts to fail; once until it works again.</param>
    public HistoryLog(string directory, Action<Exception>? onError = null)
    {
        Directory = directory;
        _onError = onError;
        _writer = Task.Run(WriteLoopAsync);
    }

    public string Directory { get; }

    public void Append(string source, string translation) => _queue.Writer.TryWrite((DateTime.Now, source, translation));

    private async Task WriteLoopAsync()
    {
        var failing = false;
        await foreach (var (at, source, translation) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                var path = Path.Combine(Directory, at.ToString("yyyy-MM-dd") + ".tsv");
                await File.AppendAllTextAsync(path, $"{at:HH:mm:ss}\t{Clean(source)}\t{Clean(translation)}\n", Encoding.UTF8).ConfigureAwait(false);
                failing = false;
            }
            catch (Exception ex)
            {
                if (!failing)
                    _onError?.Invoke(ex);
                failing = true;
            }
        }
    }

    private static string Clean(string s) => s.Replace('\t', ' ').Replace('\n', ' ').Replace("\r", "");

    /// <summary>Writes what is still queued, but does not hold up the exit for a slow disk.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await Task.WhenAny(_writer, Task.Delay(FlushTimeout)).ConfigureAwait(false);
    }
}
