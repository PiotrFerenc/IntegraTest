using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace IntegraTest;

/// <summary>Zarejestrowane żądanie wychodzące aplikacji.</summary>
public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Body, IReadOnlyDictionary<string, string> Headers);

/// <summary>Reguła stuba: dopasowanie metody i URL oraz odpowiedź.</summary>
public sealed class HttpStubRule
{
    internal HttpStubRule(HttpMethod? method, string pattern) { Method = method; Pattern = pattern; }

    internal HttpMethod? Method { get; }
    internal string Pattern { get; }
    internal Func<RecordedRequest, HttpResponseMessage> Responder { get; private set; } =
        _ => new HttpResponseMessage(HttpStatusCode.OK);

    /// <summary>Odpowiedź ze statusem i opcjonalną treścią tekstową.</summary>
    public void Returns(HttpStatusCode status = HttpStatusCode.OK, string? body = null, string contentType = "text/plain") =>
        Responder = _ => new HttpResponseMessage(status)
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, contentType)
        };

    /// <summary>Odpowiedź JSON (obiekt serializowany System.Text.Json).</summary>
    public void ReturnsJson<T>(T value, HttpStatusCode status = HttpStatusCode.OK) =>
        Responder = _ => new HttpResponseMessage(status) { Content = JsonContent.Create(value) };

    /// <summary>Dynamiczna odpowiedź zależna od żądania.</summary>
    public void Returns(Func<RecordedRequest, HttpResponseMessage> responder) => Responder = responder;

    /// <summary>Symuluje błąd sieci – klient dostanie wyjątek (HttpRequestException).</summary>
    public void Fails(Exception? exception = null) =>
        Responder = _ => throw exception ?? new HttpRequestException("Symulowany błąd sieci (IntegraTest).");

    internal bool Matches(HttpMethod method, Uri uri)
    {
        if (Method is not null && Method != method) return false;

        var wildcard = Pattern.EndsWith('*');
        var pattern = wildcard ? Pattern[..^1] : Pattern;
        var hasQuery = pattern.Contains('?');
        var actual = hasQuery ? uri.AbsoluteUri : uri.GetLeftPart(UriPartial.Path);

        if (wildcard) return actual.StartsWith(pattern, StringComparison.OrdinalIgnoreCase);
        return string.Equals(actual.TrimEnd('/'), pattern.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Stuby wychodzących żądań HTTP (jedna instancja na aplikację). Podmieniają handler WSZYSTKICH klientów z
/// <c>IHttpClientFactory</c>; niedopasowane żądanie rzuca wyjątek z listą zarejestrowanych reguł.
/// Wygrywa ostatnio dodana pasująca reguła. Wzorzec URL: pełny adres (bez query, chyba że wzorzec ją zawiera);
/// zakończony '*' = dopasowanie prefiksu.
/// </summary>
public sealed class HttpStubs
{
    private readonly List<HttpStubRule> _rules = new();
    private readonly List<RecordedRequest> _requests = new();
    private readonly object _gate = new();

    public HttpStubRule Get(string url) => Add(HttpMethod.Get, url);
    public HttpStubRule Post(string url) => Add(HttpMethod.Post, url);
    public HttpStubRule Put(string url) => Add(HttpMethod.Put, url);
    public HttpStubRule Patch(string url) => Add(HttpMethod.Patch, url);
    public HttpStubRule Delete(string url) => Add(HttpMethod.Delete, url);
    public HttpStubRule Any(string url) => Add(null, url);

    private HttpStubRule Add(HttpMethod? method, string url)
    {
        var rule = new HttpStubRule(method, url);
        lock (_gate) _rules.Add(rule);
        return rule;
    }

    /// <summary>Wszystkie żądania wysłane przez aplikację (kopia).</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    /// <summary>Żądania pasujące do metody i wzorca (jak w regułach).</summary>
    public IReadOnlyList<RecordedRequest> Calls(HttpMethod method, string urlPattern)
    {
        var probe = new HttpStubRule(method, urlPattern);
        return Requests.Where(r => probe.Matches(r.Method, r.Uri)).ToList();
    }

    internal HttpMessageHandler Handler => new StubHandler(this);

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var recorded = new RecordedRequest(request.Method, request.RequestUri!, body, headers);

        HttpStubRule? rule;
        lock (_gate)
        {
            _requests.Add(recorded);
            rule = _rules.LastOrDefault(r => r.Matches(request.Method, request.RequestUri!));
        }

        if (rule is null)
        {
            string known;
            lock (_gate) known = _rules.Count == 0 ? "(brak)" : string.Join(", ", _rules.Select(r => $"{r.Method?.Method ?? "ANY"} {r.Pattern}"));
            throw new InvalidOperationException(
                $"IntegraTest: brak stuba HTTP dla {request.Method} {request.RequestUri}. Zarejestrowane: {known}");
        }

        var response = rule.Responder(recorded);
        response.RequestMessage = request;
        return response;
    }

    private sealed class StubHandler(HttpStubs owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            owner.HandleAsync(request, ct);

        // IHttpClientFactory może zwolnić handler po wygaśnięciu – stub musi przeżyć aplikację.
        protected override void Dispose(bool disposing) { }
    }
}
