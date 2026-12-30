using System.Net;
using System.Net.Http.Headers;

namespace LocationConsole.Tests;

/// <summary>タイル配信元の代わり。受けた要求を記録し、用意した応答を返す。</summary>
internal sealed class FakeTileServer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    private readonly List<HttpRequestMessage> _requests = [];

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;

    public Task Gate { get; set; } = Task.CompletedTask;

    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    public static HttpResponseMessage Image(byte[] bytes, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        configure?.Invoke(response);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (_requests)
            _requests.Add(request);
        await Gate.WaitAsync(ct);
        return Respond(request);
    }
}
