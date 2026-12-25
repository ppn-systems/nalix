// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal.Events;

namespace Nalix.Observability.Tests.Internal.Events;

/// <summary>
/// Verifies which parts of a text <see cref="AddressText"/> hides.
/// </summary>
public sealed class AddressTextTests
{
    [Theory]
    [InlineData("from 203.0.113.7 now", "from <address> now")]
    [InlineData("ep=203.0.113.7:5000", "ep=<address>")]
    [InlineData("peer is 10.0.0.1.", "peer is <address>.")]
    [InlineData("seen ...10.0.0.1: closed", "seen ...<address>: closed")]
    [InlineData("address=2001:db8::1 ban-count=1", "address=<address> ban-count=1")]
    [InlineData("ep=[2001:db8::1]:5000 current=2", "ep=<address> current=2")]
    [InlineData("ep=[fe80::1%3]:80", "ep=<address>")]
    [InlineData("from ::1: reset", "from <address>: reset")]
    [InlineData("peer fe80::1%eth0.", "peer <address>.")]
    [InlineData("mapped ::ffff:10.0.0.1 and [::ffff:10.0.0.1]:443", "mapped <address> and <address>")]
    [InlineData("full 2001:db8:0:0:0:0:0:1", "full <address>")]
    [InlineData("10.1.2.3,10.1.2.4:9 -> ::1", "<address>,<address> -> <address>")]
    [InlineData("ep:2001:db8::2", "ep:<address>")]
    [InlineData("version 14.4.5 at 12:30:45", "version 14.4.5 at 12:30:45")]
    [InlineData("NW.ConnectionGuard:TryAccept Type::Add Node::Start", "NW.ConnectionGuard:TryAccept Type::Add Node::Start")]
    [InlineData("not 1.2.3.4.5 nor 300.1.1.1 nor aa:bb:cc:dd:ee:ff", "not 1.2.3.4.5 nor 300.1.1.1 nor aa:bb:cc:dd:ee:ff")]
    [InlineData("source:2001:db8::1", "source:<address>")]
    [InlineData("remote:fe80::1", "remote:<address>")]
    [InlineData("peer-address:::1", "peer-address:<address>")]
    [InlineData("source:[2001:db8::1]:5000 closed", "source:<address> closed")]
    [InlineData("Type::Add Node::Start Type::Dead a:b", "Type::Add Node::Start Type::Dead a:b")]
    [InlineData("nothing here", "nothing here")]
    public void Hide_WithText_ReplacesEveryAddressAndNothingElse(string text, string expected)
        => Assert.Equal(expected, AddressText.Hide(text));
}
