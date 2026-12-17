using System.Net;
using System.Net.Http.Headers;

namespace AlbionProfit.Tests;

internal sealed record RecordedRequest(string Url, string? AcceptEncoding, string? UserAgent);

/// <summary>Deterministic HTTP fake. Records what the client sent and replays scripted responses.</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    private readonly object _gate = new();
    private readonly List<RecordedRequest> _requests = [];

    public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    public StubHttpHandler(string json) : this(_ => Json(json)) { }

    public StubHttpHandler(params HttpResponseMessage[] responses)
    {
        var index = 0;
        _responder = _ => responses[Math.Min(index++, responses.Length - 1)];
    }

    public IReadOnlyList<RecordedRequest> Requests
    {
        get { lock (_gate) return _requests.ToArray(); }
    }

    public static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    public static HttpResponseMessage Error(HttpStatusCode code) => new(code) { Content = new StringContent("") };

    public static HttpResponseMessage RateLimited(int resetSeconds)
    {
        var response = Error(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("RateLimit-Reset", resetSeconds.ToString());
        return response;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _requests.Add(new RecordedRequest(
                request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Accept-Encoding", out var encodings) ? string.Join(",", encodings) : null,
                request.Headers.UserAgent.ToString()));
        }
        return Task.FromResult(_responder(request));
    }
}

/// <summary>Holds the first response open so concurrent on-demand callers must coalesce.</summary>
internal sealed class GatedHttpHandler : HttpMessageHandler
{
    private readonly Task<HttpResponseMessage> _response;

    public GatedHttpHandler(Task<HttpResponseMessage> response) => _response = response;

    public int Count { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Count++;
        return _response;
    }
}
