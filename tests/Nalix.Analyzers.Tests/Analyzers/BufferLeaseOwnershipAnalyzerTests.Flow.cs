// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed partial class BufferLeaseOwnershipAnalyzerTests
{
    // ── Flow-sensitive analysis ─────────────────────────────────────────────

    [Fact]
    public Task Analyze_DisposeOnOneBranchThenDisposeAfter_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M(bool early)
    {
        Lease lease = Lease.Rent();
        if (early)
        {
            lease.Dispose();
        }

        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_UseAfterReleaseOnOneBranch_ReportsNalix109() => AssertAsync("""
public sealed class C
{
    public int M(bool early)
    {
        Lease lease = Lease.Rent();
        if (early)
        {
            Api.Take(lease);
        }

        return lease.Length;
    }
}
""", "NALIX109");

    [Fact]
    public Task Analyze_DisposeInsideLoop_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M(int count)
    {
        Lease lease = Lease.Rent();
        for (int i = 0; i < count; i++)
        {
            lease.Dispose();
        }
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_DisposeThroughAliasThenOriginal_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Lease alias = lease;
        alias.Dispose();
        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_DisposeThenThrowingCallThenDisposeInCatch_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        try
        {
            lease.Dispose();
            Console.WriteLine();
        }
        catch (InvalidOperationException)
        {
            lease.Dispose();
        }
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_AliasOfBorrowedParameterDisposed_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease)
    {
        Lease alias = lease;
        alias.Dispose();
    }
}
""", "NALIX110");

    [Fact]
    public Task Analyze_LocalNeverReleased_ReportsNalix039() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Api.Peek(lease);
    }
}
""", "NALIX039");

    [Fact]
    public Task Analyze_LocalNotReleasedOnEarlyReturn_ReportsNalix039() => AssertAsync("""
public sealed class C
{
    public void M(bool skip)
    {
        Lease lease = Lease.Rent();
        if (skip)
        {
            return;
        }

        lease.Dispose();
    }
}
""", "NALIX039");

    [Fact]
    public Task Analyze_LocalOverwrittenWhileOwned_ReportsNalix039() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        lease = Lease.Rent();
        lease.Dispose();
    }
}
""", "NALIX039");

    [Fact]
    public Task Analyze_DisposeThroughAlias_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public int M()
    {
        Lease lease = Lease.Rent();
        Lease alias = lease;
        int length = lease.Length;
        alias.Dispose();
        return length;
    }
}
""");

    [Fact]
    public Task Analyze_DisposeInFinally_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease? lease = null;
        try
        {
            lease = Lease.Rent();
            Api.Peek(lease);
        }
        finally
        {
            lease?.Dispose();
        }
    }
}
""");

    [Fact]
    public Task Analyze_ReturnOrDisposeInCatch_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public Lease M()
    {
        Lease lease = Lease.Rent();
        try
        {
            Api.Peek(lease);
            return lease;
        }
        catch (InvalidOperationException)
        {
            lease.Dispose();
            throw;
        }
    }
}
""");

    [Fact]
    public Task Analyze_EarlyReturnInsideLockThenDisposeAfter_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    private readonly object _sync = new();

    public void M(bool early)
    {
        Lease lease = Lease.Rent();
        lock (_sync)
        {
            if (early)
            {
                lease.Dispose();
                return;
            }
        }

        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_RentAndDisposeInsideLoop_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(int count)
    {
        Lease? lease = null;
        for (int i = 0; i < count; i++)
        {
            lease?.Dispose();
            lease = Lease.Rent();
        }

        lease?.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_LeaseHandedToCollectionOutParameterOrCaller_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    private readonly System.Collections.Generic.List<Lease> _queue = new();

    public void Enqueue()
    {
        Lease lease = Lease.Rent();
        _queue.Add(lease);
    }

    public void Make(out Lease? result)
    {
        Lease lease = Lease.Rent();
        result = lease;
    }

    public Lease Make()
    {
        Lease lease = Lease.Rent();
        return lease;
    }
}
""");

    [Fact]
    public Task Analyze_ConditionalTransferMethodKeepsLeaseOnFailure_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    private Lease? _slot;

    public bool Offer(Lease lease)
    {
        if (_slot is not null)
        {
            return false;
        }

        _slot = lease;
        return true;
    }

    public void M()
    {
        Lease lease = Lease.Rent();
        if (!this.Offer(lease))
        {
            lease.Dispose();
        }
    }

    public void Clear() => _slot?.Dispose();
}
""");

    // ── Flow-sensitive analysis: language constructs ────────────────────────

    [Fact]
    public Task Analyze_AsyncMethodDisposesAfterAwaitOnEveryPath_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public async System.Threading.Tasks.Task M(bool wait)
    {
        Lease lease = Lease.Rent();
        try
        {
            if (wait)
            {
                await System.Threading.Tasks.Task.Yield();
            }

            Api.Peek(lease);
        }
        finally
        {
            lease.Dispose();
        }
    }
}
""");

    [Fact]
    public Task Analyze_AsyncMethodUsesLeaseAfterAwaitedRelease_ReportsNalix109() => AssertAsync("""
public sealed class C
{
    public async System.Threading.Tasks.Task<int> M()
    {
        Lease lease = Lease.Rent();
        lease.Dispose();
        await System.Threading.Tasks.Task.Yield();
        return lease.Length;
    }
}
""", "NALIX109");

    [Fact]
    public Task Analyze_SwitchReleasesInOneSectionThenReleasesAfter_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M(int kind)
    {
        Lease lease = Lease.Rent();
        switch (kind)
        {
            case 0:
                Api.Take(lease);
                break;
            case 1:
                Api.Peek(lease);
                break;
            default:
                break;
        }

        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_SwitchReleasesInEverySection_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(int kind)
    {
        Lease lease = Lease.Rent();
        switch (kind)
        {
            case 0:
                Api.Take(lease);
                break;
            default:
                lease.Dispose();
                break;
        }
    }
}
""");

    [Fact]
    public Task Analyze_NestedFinallyBlocksReleaseOnce_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    private readonly object _sync = new();

    public int M(bool early)
    {
        Lease lease = Lease.Rent();
        try
        {
            lock (_sync)
            {
                try
                {
                    if (early)
                    {
                        return 0;
                    }

                    return lease.Length;
                }
                finally
                {
                    Api.Peek(lease);
                }
            }
        }
        finally
        {
            lease.Dispose();
        }
    }
}
""");

    [Fact]
    public Task Analyze_ReleaseInFinallyThenReleaseAfter_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        try
        {
            Api.Peek(lease);
        }
        finally
        {
            lease.Dispose();
        }

        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_ReleaseThroughPatternVariableThenOriginal_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        if (lease is Lease concrete)
        {
            concrete.Dispose();
        }

        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_CoalescedLeaseIsNotFollowed_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(Lease? first)
    {
        Lease second = Lease.Rent();
        Lease chosen = first ?? second;
        chosen.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_ConstructorStoresLease_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    private readonly Lease _lease;

    public C(Lease lease) => _lease = lease;

    public void Close() => _lease.Dispose();
}
""");

    [Fact]
    public Task Analyze_ConstructorDropsLease_ReportsNalix039() => AssertAsync("""
public sealed class C
{
    private readonly int _length;

    public C(Lease lease) => _length = lease.Length;

    public int Length => _length;
}
""", "NALIX039");

    [Fact]
    public Task Analyze_UsingLeaseWithEarlyReturn_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public int M(bool early)
    {
        using Lease lease = Lease.Rent();
        if (early)
        {
            return 0;
        }

        return lease.Length;
    }
}
""");

    [Fact]
    public Task Analyze_LeaseCapturedByLambdaIsNotFollowed_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public Action M()
    {
        Lease lease = Lease.Rent();
        return () => lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_NullCheckedParameterDisposedOnBothPaths_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(Lease? lease, bool log)
    {
        if (lease is null)
        {
            return;
        }

        if (log)
        {
            Console.WriteLine(lease.Length);
        }

        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_ConditionallyChosenLeaseIsNotFollowed_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(Lease first, Lease second, bool flag)
    {
        Lease chosen = flag ? first : second;
        chosen.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_ConditionalAccessThenConditionalDispose_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public int M(bool rent)
    {
        Lease? lease = rent ? Lease.Rent() : null;
        int length = lease?.Length ?? 0;
        lease?.Dispose();
        return length;
    }
}
""");

    [Fact]
    public Task Analyze_ReturnBeforeTransformThenDisposeTransformedAndOriginalInFinally_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public int M(Lease lease, bool closed)
    {
        Lease current = lease;
        try
        {
            if (closed)
            {
                return 0;
            }

            Transform(ref current);
            return current.Length;
        }
        finally
        {
            if (!ReferenceEquals(current, lease))
            {
                current.Dispose();
            }

            lease.Dispose();
        }
    }

    private static void Transform(ref Lease lease) { }
}
""");

    [Fact]
    public Task Analyze_DisposeAliasOnlyWhenItIsAnotherLease_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Lease current = lease;
        if (current != lease)
        {
            current.Dispose();
        }

        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_DisposeAliasWhenItIsTheSameLeaseThenOriginal_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Lease current = lease;
        if (ReferenceEquals(current, lease))
        {
            current.Dispose();
        }

        lease.Dispose();
    }
}
""", "NALIX108");
}
