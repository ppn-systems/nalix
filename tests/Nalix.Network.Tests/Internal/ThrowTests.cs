// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal;
using Xunit;

namespace Nalix.Network.Tests.Internal;

/// <summary>
/// A task keeps the stack trace an exception object already has and appends to it, so a failure that is handed on must
/// have an exception of its own.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class ThrowTests
{
    private const int Failures = 50;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(SocketError.Shutdown)]
    [InlineData(SocketError.MessageSize)]
    [InlineData(SocketError.OperationAborted)]
    [InlineData(SocketError.ConnectionAborted)]
    [InlineData(SocketError.ConnectionReset)]
    [InlineData(SocketError.ProtocolNotSupported)]
    [InlineData(SocketError.TimedOut)]
    public void GetSocketError_WhenCalledTwice_ReturnsTwoExceptionsWithTheSameCodeAndMessage(SocketError error)
    {
        SocketException first = Throw.GetSocketError(error);
        SocketException second = Throw.GetSocketError(error);

        _ = second.Should().NotBeSameAs(first);
        _ = second.SocketErrorCode.Should().Be(error);
        _ = second.Message.Should().Be(new SocketException((int)error).Message);
    }

    [Fact]
    public void GetSendFailed_WhenCalledTwice_ReturnsTwoNetworkExceptionsWithTheSameMessage()
    {
        NetworkException first = Throw.GetSendFailed();
        NetworkException second = Throw.GetSendFailed();

        _ = second.Should().NotBeSameAs(first);
        _ = second.Message.Should().Be("The socket closed while sending.");
        _ = second.InnerException.Should().BeNull();
    }

    [Fact]
    public void GetMessageSize_WhenCalledTwice_SharesNeitherTheExceptionNorItsCause()
    {
        NetworkException first = Throw.GetMessageSize();
        NetworkException second = Throw.GetMessageSize();

        _ = second.Should().NotBeSameAs(first);
        _ = second.Message.Should().Be("Message size exceeded.");
        _ = second.InnerException.Should().NotBeSameAs(first.InnerException);
        _ = second.InnerException.Should().BeAssignableTo<SocketException>()
            .Which.SocketErrorCode.Should().Be(SocketError.MessageSize);
    }

    [Fact]
    public async Task GetPooledContextDisposed_WhenHandedToTasks_KeepsEachTraceShort()
    {
        List<Exception> failures = [];
        List<int> frames = [];

        for (int i = 0; i < Failures; i++)
        {
            Exception failure = (await Record.ExceptionAsync(
                async () => await ValueTask.FromException(Throw.GetPooledContextDisposed())))!;
            failures.Add(failure);
            frames.Add(new StackTrace(failure).FrameCount);
        }

        _ = failures.Should().OnlyHaveUniqueItems();
        _ = frames[^1].Should().BeLessThanOrEqualTo(frames[0]);
        ObjectDisposedException disposed = failures[0].Should().BeAssignableTo<ObjectDisposedException>().Subject;
        _ = disposed.ObjectName.Should().Be("PooledSocketReceiveContext");
        _ = disposed.Message.Should().Be(new ObjectDisposedException("PooledSocketReceiveContext").Message);
    }

    [Fact]
    public async Task SendAsync_WhenSendsKeepFailing_HandsOnANewExceptionWithAShortTrace()
    {
        using Socket listener = Listen();
        List<Exception> failures = [];
        List<int> frames = [];

        for (int i = 0; i < Failures; i++)
        {
            (Socket server, Socket client) = Pair(listener);
            using Socket peer = client;
            using Connection connection = new(server, new OpCode());

            // The socket goes away under the connection, so the write fails with no sign of an ordinary close.
            server.Dispose();

            Exception failure = (await Record.ExceptionAsync(
                async () => await connection.Transport.SendAsync(new byte[] { 1, 2, 3 }).AsTask().WaitAsync(s_deadline)))!;
            failures.Add(failure);
            frames.Add(new StackTrace(failure).FrameCount);
        }

        _ = frames[^1].Should().BeLessThanOrEqualTo(frames[0]);
        _ = failures.Should().AllBeAssignableTo<NetworkException>().And.OnlyHaveUniqueItems();
        _ = failures[^1].Message.Should().Be("The socket closed while sending.");
    }

    [Fact]
    public async Task Dispose_WhenReceivesArePendingOneAfterAnother_EndsEachWithAnExceptionOfItsOwn()
    {
        using Socket listener = Listen();
        AsyncLocal<ConcurrentQueue<SocketException>?> raised = new();
        List<SocketException> failures = [];
        List<int> frames = [];

        // The receive loop catches the failure itself, so it is read where it is raised. The async local limits this
        // to the receive loops started below, whatever other tests raise meanwhile.
        void Collect(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is SocketException failure)
            {
                raised.Value?.Enqueue(failure);
            }
        }

        AppDomain.CurrentDomain.FirstChanceException += Collect;
        try
        {
            // The shutdown that a disposal starts with can end the receive with no data before the close aborts it, which
            // raises nothing. Such a connection says nothing about failures, so it takes another one.
            Stopwatch elapsed = Stopwatch.StartNew();
            while (failures.Count < Failures && elapsed.Elapsed < s_deadline)
            {
                (Socket server, Socket client) = Pair(listener);
                using Socket peer = client;
                using Connection connection = new(server, new OpCode());
                ConcurrentQueue<SocketException> mine = new();
                raised.Value = mine;

                ((IConnection)connection).Transport.BeginReceive();
                Task loop = ((IConnection.ISocketTransport)connection).ReceiveLoopTask!;
                connection.Dispose();
                await loop.WaitAsync(s_deadline);

                if (mine.TryPeek(out SocketException? failure))
                {
                    failures.Add(failure);
                    frames.Add(new StackTrace(failure).FrameCount);
                }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= Collect;
        }

        _ = failures.Should().HaveCount(Failures, "a disposal ends the pending receive with a failure").And.OnlyHaveUniqueItems();
        _ = frames[^1].Should().BeLessThanOrEqualTo(frames[0]);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("reset")]
    [InlineData("dispose")]
    public async Task ReceiveLoop_WhenAConnectionEndsOrdinarily_LogsNoExceptionAndNoWarning(string end)
    {
        using Socket listener = Listen();
        (Socket server, Socket client) = Pair(listener);
        using Socket peer = client;
        using Connection connection = new(server, new OpCode());

        AsyncLocal<bool> mine = new() { Value = true };
        ConcurrentQueue<string> unwanted = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new Observer(entry =>
        {
            if (mine.Value
                && entry.Value is DiagnosticLog log
                && (log.Exception is not null
                    || (entry.Key != DiagnosticsEvents.Internal.Trace && entry.Key != DiagnosticsEvents.Internal.Debug)))
            {
                unwanted.Enqueue($"{entry.Key}: {log.Message}");
            }
        }));

        ((IConnection)connection).Transport.BeginReceive();
        Task loop = ((IConnection.ISocketTransport)connection).ReceiveLoopTask!;

        switch (end)
        {
            case "close":
                client.Shutdown(SocketShutdown.Send);
                break;
            case "reset":
                client.LingerState = new LingerOption(true, 0);
                client.Close();
                break;
            default:
                connection.Dispose();
                break;
        }

        await loop.WaitAsync(s_deadline);
        connection.Dispose();

        _ = unwanted.Should().BeEmpty();
    }

    private static Socket Listen()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        return listener;
    }

    private static (Socket Server, Socket Client) Pair(Socket listener)
    {
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        return (listener.Accept(), client);
    }

    private sealed class OpCode : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    private sealed class Observer(Action<KeyValuePair<string, object?>> next) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value) => next(value);
    }
}
