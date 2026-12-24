// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Internal.Sessions;

namespace Nalix.Runtime.Sessions;

/// <summary>
/// Saves a session from a handler whose own exchange (handshake, resume, rekey, cipher update) has already been
/// committed on the server.
/// </summary>
/// <remarks>
/// Session persistence is best-effort (the close-time observer ignores failures too). When the store fails at one of
/// these points, the connection state has already changed, so letting the exception escape would only withhold the
/// reply: the client then sees a failed exchange the server considers done, and cannot retry it on this connection.
/// </remarks>
internal static class SessionSaving
{
    public static ValueTask SaveIgnoringFailureAsync(ISessionService service, IConnection connection, string source)
    {
        ValueTask save;
        try
        {
            save = SessionLedger.SaveAsync(service, connection);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            REPORT(source, ex);
            return default;
        }

        return save.IsCompletedSuccessfully ? default : AWAIT_SAVE_ASYNC(save, source);

        static async ValueTask AWAIT_SAVE_ASYNC(ValueTask save, string source)
        {
            try
            {
                await save.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                REPORT(source, ex);
            }
        }
    }

    private static void REPORT(string source, Exception ex)
    {
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog(source, "session-save-failed", ex));
        }
    }
}
