// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

public sealed class ObservableExtensionsTests
{
    public ObservableExtensionsTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public void AsObservable_AfterDisconnectError_DeliversNoFurtherNotifications()
    {
        RaisableFakeSession session = new();
        RecordingObserver observer = new();
        using IDisposable sub = session.AsObservable<Control>().Subscribe(observer);

        session.RaiseDisconnect(new InvalidOperationException("first"));
        session.RaiseMessage();
        session.RaiseDisconnect(new InvalidOperationException("second"));

        Assert.Equal(0, observer.NextCount);
        Assert.Equal(1, observer.ErrorCount);
        Assert.Equal("first", observer.LastError?.Message);
    }

    [Fact]
    public void AsObservable_WhenOnNextThrows_DeliversOneErrorAndStops()
    {
        RaisableFakeSession session = new();
        RecordingObserver observer = new() { ThrowOnNext = true };
        using IDisposable sub = session.AsObservable<Control>().Subscribe(observer);

        session.RaiseMessage();
        session.RaiseMessage();

        Assert.Equal(1, observer.NextCount);
        Assert.Equal(1, observer.ErrorCount);
    }

    [Fact]
    public void AsObservable_AfterDisconnect_LeavesNoDisconnectHandler()
    {
        RaisableFakeSession session = new();
        int baseline = session.DisconnectHandlerCount;
        using IDisposable sub = session.AsObservable<Control>().Subscribe(new RecordingObserver());

        session.RaiseDisconnect(new InvalidOperationException("gone"));

        Assert.Equal(baseline, session.DisconnectHandlerCount);
    }

    [Fact]
    public void AsObservable_AfterGracefulDisconnect_CompletesOnceAndStops()
    {
        RaisableFakeSession session = new();
        RecordingObserver observer = new();
        using IDisposable sub = session.AsObservable<Control>().Subscribe(observer);

        session.RaiseDisconnect(null!);
        session.RaiseMessage();
        session.RaiseDisconnect(null!);

        Assert.Equal(0, observer.NextCount);
        Assert.Equal(0, observer.ErrorCount);
        Assert.Equal(1, observer.CompletedCount);
    }

    [Fact]
    public void AsObservable_AfterDispose_DeliversNothingAndLeavesNoDisconnectHandler()
    {
        RaisableFakeSession session = new();
        int baseline = session.DisconnectHandlerCount;
        RecordingObserver observer = new();
        IDisposable sub = session.AsObservable<Control>().Subscribe(observer);

        sub.Dispose();
        session.RaiseMessage();
        session.RaiseDisconnect(new InvalidOperationException("gone"));

        Assert.Equal(0, observer.NextCount);
        Assert.Equal(0, observer.ErrorCount);
        Assert.Equal(baseline, session.DisconnectHandlerCount);
    }

    private sealed class RecordingObserver : IObserver<Control>
    {
        public bool ThrowOnNext { get; init; }
        public int NextCount { get; private set; }
        public int ErrorCount { get; private set; }
        public Exception? LastError { get; private set; }
        public int CompletedCount { get; private set; }

        public void OnNext(Control value)
        {
            NextCount++;

            if (ThrowOnNext)
            {
                throw new InvalidOperationException("observer failed");
            }
        }

        public void OnError(Exception error)
        {
            ErrorCount++;
            LastError = error;
        }

        public void OnCompleted() => CompletedCount++;
    }
}
