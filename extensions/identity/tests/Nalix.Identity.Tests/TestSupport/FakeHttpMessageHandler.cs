// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Text;

namespace Nalix.Identity.Tests.TestSupport;

internal sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder = responder;
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public List<Uri> RequestedUris { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        _ = Interlocked.Increment(ref _callCount);
        if (request.RequestUri is not null)
        {
            this.RequestedUris.Add(request.RequestUri);
        }

        string? body = request.Content is not null
            ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : null;

        return _responder(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
