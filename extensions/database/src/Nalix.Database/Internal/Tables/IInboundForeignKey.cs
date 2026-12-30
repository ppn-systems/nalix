// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Transactions;

namespace Nalix.Database.Internal.Tables;

internal interface IInboundForeignKey<in TPrincipalKey>
{
    bool IsRestrict { get; }

    void EnforceOnPrincipalDelete(TPrincipalKey principalKey, UndoLog undoLog, ChangeLog changeLog, int depth);
}
