using System.Net;
using System.Runtime.CompilerServices;

using LiveTranslator.Core.Http;
using LiveTranslator.Core.Models;
using LiveTranslator.Core.Pipeline;
using LiveTranslator.Core.Providers;
using LiveTranslator.Core.Settings;

namespace LiveTranslator.Core.Tests;

/// <summary>What the engine does while a service is overloaded, limits the rate or fails.</summary>
public sealed class RetryTests : IAsyncDisposable
{
    private readonly List<EntrySnapshot> _entries = [];
    private readonly List<string> _errors = [];
    private TranslationEngine? _engine;

    private TranslationEngine Create(ITranslationProvider provider, bool partials = false)
    {
        _engine = new TranslationEngine(Config(provider, partials));
        _engine.EntryChanged += s => { lock (_entries) _entries.Add(s); };
        _engine.Error += m => { lock (_errors) _errors.Add(m); };
        return _engine;
    }

    private static EngineConfig Config(ITranslationProvider provider, bool partials) =>
        new(provider, "scope", Languages.Get("zh-CN"), "SYS",
            new PipelineOptions { PartialTranslation = partials, PartialIntervalMs = 10, PartialMinChars = 1 });

    private EntrySnapshot? Last()
    {
        lock (_entries)
            return _entries.LastOrDefault();
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is not null)
            await _engine.DisposeAsync();
    }

    /// <summary>Fails the first <paramref name="failures"/> requests, optionally after some output, then echoes.</summary>
    private static FakeProvider Failing(int failures, ProviderException error, string outputBefore = "")
    {
        int calls = 0;
        return new FakeProvider((r, ct) => Script(Interlocked.Increment(ref calls), r, ct));

        async IAsyncEnumerable<string> Script(int call, TranslationRequest r, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (call <= failures)
            {
                if (outputBefore.Length > 0)
                    yield return outputBefore;
                throw error;
            }
            await foreach (var chunk in FakeProvider.EchoAsync(r.Text, 0, 0, ct))
                yield return chunk;
        }
    }

    [Fact]
    public async Task Finished_sentence_is_asked_for_again_after_a_transient_failure()
    {
        var provider = Failing(1, new ProviderException("busy", HttpStatusCode.ServiceUnavailable));

        Create(provider).TranslateText("Hello world.");
        await TestData.WaitUntil(() => Last()?.Status == EntryStatus.Done);

        Assert.Equal("T(Hello world. )", Last()!.Translation);
        Assert.Equal(2, provider.CallCount);
        Assert.Empty(_errors); // it worked in the end: nothing to report
    }

    [Fact]
    public async Task Retries_end_and_the_error_is_shown()
    {
        var provider = Failing(int.MaxValue, new ProviderException("busy", HttpStatusCode.ServiceUnavailable));

        Create(provider).TranslateText("Hello world.");
        await TestData.WaitUntil(() => Last()?.Status == EntryStatus.Error, timeoutMs: 6000);

        Assert.Equal(3, provider.CallCount);
        Assert.Equal("busy", Last()!.Error);
    }

    public static TheoryData<ProviderException, string> NotRetried => new()
    {
        { new ProviderException("bad key", HttpStatusCode.Unauthorized), "" },
        { new ProviderException("come back later", HttpStatusCode.TooManyRequests) { RetryAfter = TimeSpan.FromMinutes(1) }, "" },
        { new ProviderException("cut off", inner: new IOException()), "half an ans" }, // starting over would replace visible text
    };

    [Theory]
    [MemberData(nameof(NotRetried), DisableDiscoveryEnumeration = true)]
    public async Task Failure_that_a_retry_cannot_help_is_reported_at_once(ProviderException error, string outputBefore)
    {
        var provider = Failing(1, error, outputBefore);

        Create(provider).TranslateText("Hello world.");
        await TestData.WaitUntil(() => Last()?.Status == EntryStatus.Error);
        await Task.Delay(700); // longer than the first retry delay

        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task Rate_limited_service_is_not_sent_every_word()
    {
        var provider = Failing(int.MaxValue, new ProviderException("slow down", HttpStatusCode.TooManyRequests));
        var engine = Create(provider, partials: true);

        var text = "we are talking";
        for (int i = 0; i < 30; i++)
        {
            engine.Submit(text += " word" + (char)('a' + i % 26));
            await Task.Delay(100);
        }

        // Pauses of 1 s, 2 s, ...: about two rounds in 3 s, instead of 30 requests.
        Assert.InRange(provider.CallCount, 1, 8);
    }

    [Fact]
    public async Task Speculation_resumes_after_the_pause()
    {
        var provider = Failing(1, new ProviderException("slow down", HttpStatusCode.TooManyRequests));
        var engine = Create(provider, partials: true);

        engine.Submit("we are talking");
        await TestData.WaitUntil(() => provider.CallCount == 1);
        engine.Submit("we are talking about");

        await TestData.WaitUntil(() => provider.CallCount == 2, because: "the text is sent without waiting for another word");
    }

    [Fact]
    public async Task Switching_the_service_ends_the_pause()
    {
        var failing = Failing(int.MaxValue, new ProviderException("slow down", HttpStatusCode.TooManyRequests) { RetryAfter = TimeSpan.FromSeconds(20) });
        var engine = Create(failing, partials: true);
        engine.Submit("we are talking");
        await TestData.WaitUntil(() => { lock (_errors) return failing.CallCount == 1; });
        await Task.Delay(100);

        var working = FakeProvider.Echo();
        engine.UpdateConfig(Config(working, partials: true));
        engine.Submit("we are talking about");

        await TestData.WaitUntil(() => working.CallCount > 0);
    }

    [Fact]
    public async Task Thoughts_without_an_opening_tag_are_removed()
    {
        var provider = new FakeProvider((_, _) => Think());

        Create(provider).TranslateText("Hello.");
        await TestData.WaitUntil(() => Last()?.Status == EntryStatus.Done);

        Assert.Equal("你好。", Last()!.Translation);

        static async IAsyncEnumerable<string> Think()
        {
            await Task.Yield();
            yield return "用户想翻译问候语。";
            yield return "</think>\n\n你好";
            yield return "。";
        }
    }
}

public class ServiceErrorTests
{
    private static OpenAICompatibleProvider Provider(Func<HttpResponseMessage> respond) =>
        new(TestData.Profile(ProviderProtocol.OpenAI, "https://api.deepseek.com"), new HttpClient(new FakeHandler(_ => respond())));

    [Fact]
    public async Task Rate_limit_reports_how_long_to_wait()
    {
        var provider = Provider(() =>
        {
            var response = FakeHandler.Text("slow down", "text/plain", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return response;
        });

        var ex = await Assert.ThrowsAsync<ProviderException>(() => TestData.Collect(provider.TranslateStreamAsync(TestData.Request())));

        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
        Assert.True(ex.IsTransient);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public void Transient_failures_are_told_by_status(HttpStatusCode status, bool transient) =>
        Assert.Equal(transient, new ProviderException("x", status).IsTransient);

    [Fact]
    public void Lost_connection_is_transient_but_a_timeout_is_not()
    {
        Assert.True(new ProviderException("x", inner: new HttpRequestException()).IsTransient);
        Assert.False(new ProviderException("x", inner: new TaskCanceledException()).IsTransient);
    }

    [Theory]
    [InlineData("<!doctype html><html></html>")]
    [InlineData("[]")]
    [InlineData("""{"data":[1]}""")]
    public async Task Model_list_of_an_unexpected_shape_is_a_provider_error(string body)
    {
        var provider = Provider(() => FakeHandler.Text(body, "application/json"));

        await Assert.ThrowsAsync<ProviderException>(() => provider.ListModelsAsync());
    }

    [Fact]
    public async Task Model_list_request_can_be_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(() => FakeHandler.Text("{}", "application/json")).ListModelsAsync(cts.Token));
    }

    [Fact]
    public async Task End_marker_may_be_followed_by_a_space()
    {
        const string Body = "data: {\"choices\":[{\"delta\":{\"content\":\"好\"}}]}\n\ndata: [DONE] \n\n";

        Assert.Equal(["好"], await TestData.Collect(Provider(() => FakeHandler.Text(Body, "text/event-stream")).TranslateStreamAsync(TestData.Request())));
    }
}

public class ProxySettingTests
{
    [Theory]
    [InlineData("localhost:7890", "http://localhost:7890/")]
    [InlineData(" 127.0.0.1:7890 ", "http://127.0.0.1:7890/")]
    [InlineData("http://127.0.0.1:7890", "http://127.0.0.1:7890/")]
    [InlineData("socks5://127.0.0.1:1080", "socks5://127.0.0.1:1080/")]
    public void Address_is_understood(string setting, string expected)
    {
        Assert.True(TranslatorHttpClient.TryParseProxy(setting, out var direct, out var address));
        Assert.False(direct);
        Assert.Equal(new Uri(expected), address);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("none", true)]
    [InlineData("Direct", true)]
    public void System_proxy_and_direct_connection_have_no_address(string? setting, bool expectDirect)
    {
        Assert.True(TranslatorHttpClient.TryParseProxy(setting, out var direct, out var address));
        Assert.Equal(expectDirect, direct);
        Assert.Null(address);
    }

    [Theory]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("http://")]
    [InlineData("localhost:port")]
    public void Unusable_address_is_rejected(string setting)
    {
        Assert.False(TranslatorHttpClient.TryParseProxy(setting, out _, out _));
        Assert.Throws<FormatException>(() => TranslatorHttpClient.Create(setting));
    }
}

public sealed class HistoryLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lt-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Logging_survives_a_write_that_is_denied()
    {
        // A directory in the file's place: opening it is denied, as in a folder without write access.
        var blockers = new[] { DateTime.Now, DateTime.Now.AddDays(1) }.Select(d => Path.Combine(_dir, d.ToString("yyyy-MM-dd") + ".tsv")).ToArray();
        foreach (var path in blockers)
            Directory.CreateDirectory(path);
        var errors = new List<Exception>();
        var log = new HistoryLog(_dir, ex => { lock (errors) errors.Add(ex); });

        log.Append("one", "一");
        log.Append("two", "二");
        await TestData.WaitUntil(() => { lock (errors) return errors.Count > 0; });
        await Task.Delay(100);
        lock (errors)
            Assert.IsType<UnauthorizedAccessException>(Assert.Single(errors)); // not one message per sentence
        foreach (var path in blockers)
            Directory.Delete(path);
        log.Append("three", "三");
        await log.DisposeAsync();

        Assert.EndsWith("\tthree\t三\n", File.ReadAllText(Assert.Single(Directory.GetFiles(_dir))));
    }
}
