using System.Net;

namespace LiveTranslator.Core.Http;

public static class TranslatorHttpClient
{
    /// <summary>
    /// One long-lived client shared by every provider so TCP/TLS connections are pooled and reused.
    /// Credentials and vendor headers are always set on the <see cref="HttpRequestMessage"/>, never on
    /// the client, so concurrent requests to different vendors cannot clobber each other's credentials.
    /// </summary>
    /// <param name="proxy">Empty = system proxy, "none"/"direct" = no proxy, otherwise a proxy URL.</param>
    public static HttpClient Create(string? proxy = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            // No Accept-Encoding: a compressed token stream can be held back by a CDN, proxy or the
            // decompressor until a whole block fills, so the answer arrives in one burst at the end.
            // The payloads are a few hundred bytes; compression saves nothing worth that risk.
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            MaxConnectionsPerServer = 16,
        };

        if (!TryParseProxy(proxy, out var direct, out var proxyUri))
            throw new FormatException($"代理地址无效: {proxy}");
        if (direct)
        {
            handler.UseProxy = false;
        }
        else if (proxyUri is not null)
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler)
        {
            // Each provider enforces its own deadline; a global timeout would cut long streams short.
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        // The one header that is safe on the shared client: static and identical for every vendor.
        // Google's free endpoint answers HTTP/2 requests that carry no User-Agent with a 429 "Sorry"
        // page (bot detection); a profile's extra headers can still override it per request.
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return client;
    }

    /// <summary>
    /// Reads the proxy setting. An address without a scheme ("localhost:7890") is an HTTP proxy; .NET
    /// would take "localhost" for the scheme and then fail every request.
    /// </summary>
    /// <param name="direct">Connect without any proxy.</param>
    /// <param name="address">The proxy to use; null together with <paramref name="direct"/> false means the system proxy.</param>
    /// <returns>False when the setting is not a usable proxy address.</returns>
    public static bool TryParseProxy(string? proxy, out bool direct, out Uri? address)
    {
        var p = proxy?.Trim() ?? "";
        address = null;
        direct = p.Equals("none", StringComparison.OrdinalIgnoreCase) || p.Equals("direct", StringComparison.OrdinalIgnoreCase);
        if (direct || p.Length == 0)
            return true;
        if (!p.Contains("://", StringComparison.Ordinal))
            p = "http://" + p;
        return Uri.TryCreate(p, UriKind.Absolute, out address) &&
               address.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5" && address.Host.Length > 0;
    }

    public static string UserAgent { get; } =
        $"LiveTranslator/{typeof(TranslatorHttpClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"} (+https://github.com/STAR-0925/Live-Translator)";
}
