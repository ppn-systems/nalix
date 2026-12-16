// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Network.Internal.WebSockets;
using Nalix.Network.Listeners.Web;
using Xunit;

namespace Nalix.Network.Tests.Internal.WebSockets;

public sealed class HttpRouteTableTests
{
    [Theory]
    [InlineData("/a//", "/a//")]
    [InlineData("/a//", "/a")]
    [InlineData("/a", "/a//")]
    [InlineData("/a/", "/a")]
    public void TryMatch_RouteRegisteredWithTrailingSlashes_MatchesRequestPath(string routePath, string requestPath)
    {
        HttpRouteTable table = new();
        table.Register(HttpMethodType.Get, routePath, static (in HttpRequestView _, ref HttpResponseWriter _) => { });

        bool found = table.TryMatch("GET"u8, Encoding.ASCII.GetBytes(requestPath), out HttpRouteEntry entry, out bool isPreflight, out bool methodNotAllowed);

        Assert.True(found);
        Assert.NotNull(entry.Handler);
        Assert.False(isPreflight);
        Assert.False(methodNotAllowed);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    public void TryMatch_RootRegisteredWithSlashes_MatchesRoot(string routePath)
    {
        HttpRouteTable table = new();
        table.RegisterStatic(HttpMethodType.Get, routePath, "x"u8);

        bool found = table.TryMatch("GET"u8, "/"u8, out HttpRouteEntry entry, out _, out _);

        Assert.True(found);
        Assert.NotNull(entry.StaticResponseBytes);
    }
}
