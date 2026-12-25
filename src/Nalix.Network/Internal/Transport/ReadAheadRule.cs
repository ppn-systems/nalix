// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Network.Internal.Transport;

/// <summary>
/// Decides when a stream looks for more bytes than a read asks for. A read that filled its memory suggests that more are
/// there. A look is a system call: when it finds nothing to take, as with messages that come one at a time, the next full
/// reads go without one: 1, then 3, 7 and so on up to 63. For the one reader of a stream. A mutable struct: keep it in a
/// field that is not read-only.
/// </summary>
internal struct ReadAheadRule
{
    private const int MostSkipped = 63;

    private bool _moreExpected;
    private byte _missedLooks;
    private byte _looksToSkip;

    /// <summary>Gets whether the next read should look.</summary>
    public readonly bool ShouldLook => _moreExpected;

    /// <summary>Notes a read that completed without waiting.</summary>
    public void NoteRead(int count, int asked)
    {
        bool filled = count != 0 && count == asked;
        if (filled && _looksToSkip > 0)
        {
            _looksToSkip--;
            filled = false;
        }

        _moreExpected = filled;
    }

    /// <summary>Notes a read that had to wait, so nothing was there.</summary>
    public void NoteWait() => _moreExpected = false;

    /// <summary>Notes what a look found. The read that follows decides anew.</summary>
    public void NoteLook(bool found)
    {
        _moreExpected = false;
        _missedLooks = found ? (byte)0 : (byte)Math.Min((_missedLooks * 2) + 1, MostSkipped);
        _looksToSkip = _missedLooks;
    }
}
