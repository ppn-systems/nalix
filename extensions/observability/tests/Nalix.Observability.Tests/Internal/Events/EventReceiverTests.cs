// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections;
using Microsoft.Extensions.Logging;
using Nalix.Observability.Internal.Events;

namespace Nalix.Observability.Tests.Internal.Events;

/// <summary>
/// Verifies how <see cref="EventReceiver"/> takes an event into the memory.
/// </summary>
public sealed class EventReceiverTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Log_WhileTheTextOfAnExceptionIsBeingRead_KeepsOtherEvents()
    {
        EventMemory memory = new();
        EventReceiver receiver = new(memory);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        Task slow = Task.Factory.StartNew(
            () => Log(receiver, "slow", new WaitingException(entered, release)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(entered.Wait(s_timeout));

            await Task.Run(() => Log(receiver, "quick", new InvalidOperationException("now"))).WaitAsync(s_timeout);

            Assert.Equal("quick", Assert.Single(memory.Take().Recent).Message);
        }
        finally
        {
            release.Set();
            await slow;
        }
    }

    [Fact]
    public void Log_WithAnAddress_KeepsItInTheMemoryButNotInTheReport()
    {
        EventMemory memory = new();

        Log(new EventReceiver(memory), "lost 203.0.113.7:5000", null);

        Assert.Equal("lost 203.0.113.7:5000", Assert.Single(memory.Take().Recent).Message);
        Assert.DoesNotContain("203.0.113.7", new EventReport(memory).GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void Log_WhenTheStateCannotBeRead_ThrowsNothingAndKeepsTheNextEvent()
    {
        EventMemory memory = new();
        EventReceiver receiver = new(memory);

        receiver.Log(LogLevel.Error, default, new UnreadableState(), null, static (_, _) => "");
        Log(receiver, "next", null);

        Assert.Equal("next", Assert.Single(memory.Take().Recent).Message);
    }

    // The state of the events the diagnostic channel forwards.
    private static void Log(EventReceiver receiver, string message, Exception? exception)
        => receiver.Log<IReadOnlyList<KeyValuePair<string, object?>>>(
            LogLevel.Error, default, [new("Tag", "Test"), new("Message", message)], exception, static (_, _) => "");

    private sealed class WaitingException(ManualResetEventSlim entered, ManualResetEventSlim release) : Exception
    {
        public override string Message
        {
            get
            {
                entered.Set();
                _ = release.Wait(TimeSpan.FromSeconds(30));
                return "late";
            }
        }
    }

    private sealed class UnreadableState : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => throw new InvalidOperationException("no count");

        public KeyValuePair<string, object?> this[int index] => throw new InvalidOperationException("no item");

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => throw new InvalidOperationException("no items");

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
    }
}
