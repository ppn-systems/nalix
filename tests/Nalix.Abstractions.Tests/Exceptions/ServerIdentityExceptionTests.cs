// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;

namespace Nalix.Abstractions.Tests.Exceptions;

public sealed class ServerIdentityExceptionTests
{
    [Fact]
    public void Constructor_WithoutMessage_DescribesTheFailure()
    {
        ServerIdentityException error = new();

        Assert.Contains("identity", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_WithInnerException_IsCaughtAsNetworkExceptionAndKeepsTheCause()
    {
        InvalidOperationException cause = new("cause");

        NetworkException error = Assert.IsAssignableFrom<NetworkException>(new ServerIdentityException("proof", cause));

        Assert.Equal("proof", error.Message);
        Assert.Same(cause, error.InnerException);
    }
}
