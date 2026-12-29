// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Hosting;
using NSubstitute;

namespace Nalix.Database.Hosting.Tests;

[Collection(TestCollections.Host)]
public sealed class DatabaseApplicationBuilderExtensionsTests
{
    [Fact]
    public void UseDatabase_WhenBuilderIsNull_ThrowsArgumentNullException()
    {
        INetworkApplicationBuilder? builder = null;

        Assert.Throws<ArgumentNullException>(() => builder!.UseDatabase());
    }

    [Fact]
    public void UseDatabase_WhenCalledTwice_RegistersListenerOnce()
    {
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();

        _ = builder.UseDatabase();
        _ = builder.UseDatabase();

        _ = builder.Received(1).AddListener(Arg.Any<Func<IListener>>());
    }
}
