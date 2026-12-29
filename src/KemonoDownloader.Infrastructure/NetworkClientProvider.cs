using System.Net;
using System.Net.Http.Headers;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

public sealed class NetworkClientProvider(ISettingsStore settingsStore) : INetworkClientProvider
{
    private HttpClient? _client;

    private readonly object _gate = new();

    public HttpClient Client
    {
        get { lock (_gate) return _client ??= CreateClient(); }
    }

    public void Rebuild()
    {
        HttpClient? oldClient;
        lock (_gate)
        {
            oldClient = _client;
            _client = CreateClient();
        }
        oldClient?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    private sealed class RedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var domain = request.Headers.Referrer?.Host ?? request.RequestUri!.Host;
            for (var hop = 0; ; hop++)
            {
                var response = await base.SendAsync(request, token);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                    return response;
                response.Dispose();
                if (hop >= 5) throw new HttpRequestException("重定向次数过多。");
                var next = new Uri(request.RequestUri!, location);
                KemonoRules.ValidateSource(next, domain);
                request.RequestUri = next;
            }
        }
    }

    private HttpClient CreateClient()
    {
        var proxy = settingsStore.Current.Proxy;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false,
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(30)
        };

        if (proxy.Type is ProxyType.Http or ProxyType.Https)
        {
            handler.Proxy = new WebProxy(proxy.ToUri()!)
            {
                Credentials = string.IsNullOrEmpty(proxy.Username) ? null : new NetworkCredential(proxy.Username, proxy.Password)
            };
            handler.UseProxy = true;
        }
        else if (proxy.Type == ProxyType.Socks5)
        {
            var socks = new Socks5Proxy(proxy);
            handler.UseProxy = false;
            handler.ConnectCallback = socks.ConnectAsync;
        }

        var client = new HttpClient(new RedirectHandler(handler)) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh-CN"));
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("zh", 0.9));
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("en", 0.8));
        return client;
    }
}
