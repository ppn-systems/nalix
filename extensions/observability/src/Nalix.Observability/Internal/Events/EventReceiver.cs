// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.Extensions.Logging;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Observability.Internal.Events;

/// <summary>
/// The logger the diagnostic events are forwarded to: takes warnings and worse into an <see cref="EventMemory"/>.
/// </summary>
internal sealed class EventReceiver(EventMemory memory) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and <= LogLevel.Critical;

    // Runs on the thread that wrote the event: nothing may reach it.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Keeping an event must never disturb the code that reported it.")]
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!this.IsEnabled(logLevel))
        {
            return;
        }

        try
        {
            string source = "";
            string message = "";
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                for (int i = 0; i < values.Count; i++)
                {
                    (string key, object? value) = values[i];
                    if (key == "Tag")
                    {
                        source = value as string ?? "";
                    }
                    else if (key == "Message")
                    {
                        message = value as string ?? "";
                    }
                }
            }

            string? type = null;
            string? text = null;
            if (exception is not null)
            {
                type = exception.GetType().FullName ?? exception.GetType().Name;
                text = DESCRIBE(exception, type);
            }

            memory.Add(logLevel, source, message, type, text, DateTime.UtcNow);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // Nobody to tell: reporting it would come back here.
        }
    }

    // The message of an application's exception is its own code and may throw.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "The event is kept with the type alone.")]
    private static string DESCRIBE(Exception exception, string type)
    {
        try
        {
            return $"{type}: {exception.Message}";
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            return type;
        }
    }
}
