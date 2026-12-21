using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace AudioNovelify.ImageStudio.Tests;

/// <summary>
/// Fake HttpMessageHandler with a queue of scripted responses. No real network ever.
/// </summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responder = new();
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string> RequestBodies { get; } = new();

    public FakeHttpHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder.Enqueue(responder);
        return this;
    }

    public FakeHttpHandler EnqueueJson(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        return Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }

    public FakeHttpHandler EnqueueBytes(byte[] bytes, string contentType = "image/png", HttpStatusCode status = HttpStatusCode.OK)
    {
        return Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } },
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        RequestBodies.Add(request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken));

        if (_responder.Count == 0)
            throw new InvalidOperationException("FakeHttpHandler: no scripted response left for request: " + request.RequestUri);

        var responder = _responder.Dequeue();
        return responder(request);
    }
}