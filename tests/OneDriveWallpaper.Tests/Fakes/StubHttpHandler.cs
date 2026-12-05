// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using System.Text;

namespace OneDriveWallpaper.Tests.Fakes;

public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization);

/// <summary>Records requests and answers from a queue of canned responders (last one repeats).</summary>
public sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responders = new();
    private Func<HttpRequestMessage, HttpResponseMessage>? _last;

    public List<RecordedRequest> Requests { get; } = [];

    public StubHttpHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responders.Enqueue(responder);
        return this;
    }

    public StubHttpHandler EnqueueJson(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Enqueue(_ => Json(json, status));

    public StubHttpHandler EnqueueBytes(byte[] bytes) =>
        Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
        if (_responders.Count > 0)
        {
            _last = _responders.Dequeue();
        }

        if (_last is null)
        {
            throw new InvalidOperationException("No stub response queued.");
        }

        return Task.FromResult(_last(request));
    }
}
