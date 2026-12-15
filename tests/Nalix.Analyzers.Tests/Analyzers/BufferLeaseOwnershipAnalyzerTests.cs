// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed partial class BufferLeaseOwnershipAnalyzerTests
{
    private const string Header = """
namespace Demo;
using System;
using Nalix.Abstractions;

[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class BorrowedAttribute : Attribute { }

public sealed class Lease : IBufferLease, IDisposable
{
    public static Lease Rent() => new();
    public int Length => 0;
    public ReadOnlyMemory<byte> Memory => default;
    public void Retain() { }
    public void Dispose() { }
}

public static class Api
{
    public static void Take(Lease owned) => owned.Dispose();
    public static void Peek([Borrowed] Lease lease) { _ = lease.Length; }
    public static bool TryTake(Lease owned) { owned.Dispose(); return true; }
}

""";

    private static Task AssertAsync(string body, params string[] expectedIds)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Header + body, expectedIds);

    // ── NALIX108: released twice ────────────────────────────────────────────

    [Fact]
    public Task Analyze_DisposeTwice_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        lease.Dispose();
        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_DisposeAfterOwnershipTransfer_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Api.Take(lease);
        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_ConditionalDisposeTwice_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease? lease = Lease.Rent();
        lease?.Dispose();
        lease?.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_ExplicitDisposeOfUsingLocal_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        using Lease lease = Lease.Rent();
        lease.Dispose();
    }
}
""", "NALIX108");

    [Fact]
    public Task Analyze_TransferOfUsingLocal_ReportsNalix108() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        using Lease lease = Lease.Rent();
        Api.Take(lease);
    }
}
""", "NALIX108");

    // ── NALIX109: used after release ────────────────────────────────────────

    [Fact]
    public Task Analyze_UseAfterDispose_ReportsNalix109() => AssertAsync("""
public sealed class C
{
    public int M()
    {
        Lease lease = Lease.Rent();
        lease.Dispose();
        return lease.Length;
    }
}
""", "NALIX109");

    [Fact]
    public Task Analyze_UseAfterOwnershipTransfer_ReportsNalix109() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Api.Take(lease);
        Api.Peek(lease);
    }
}
""", "NALIX109");

    // ── NALIX110: borrowed lease released or stored ─────────────────────────

    [Fact]
    public Task Analyze_BorrowedParameterDisposed_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease) => lease.Dispose();
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterPassedToOwner_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease) => Api.Take(lease);
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterStoredInField_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    private Lease? _lease;
    public void M([Borrowed] Lease lease) => _lease = lease;
    public void Clear() => _lease = null;
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedInheritedFromInterface_DisposedReportsNalix110() => AssertAsync("""
public interface ISink { void Handle([Borrowed] Lease lease); }
public sealed class C : ISink
{
    public void Handle(Lease lease) => lease.Dispose();
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedInheritedFromBaseMethod_DisposedReportsNalix110() => AssertAsync("""
public abstract class Base { public abstract void Handle([Borrowed] Lease lease); }
public sealed class C : Base
{
    public override void Handle(Lease lease) => lease.Dispose();
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterReleasedTwiceAfterOneRetain_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease)
    {
        lease.Retain();
        Api.Take(lease);
        lease.Dispose();
    }
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterDisposedBeforeRetain_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease, bool reject)
    {
        if (reject)
        {
            lease.Dispose();
            return;
        }

        lease.Retain();
        Api.Take(lease);
    }
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterReturned_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public Lease M([Borrowed] Lease lease) => lease;
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterMemoryStoredInField_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    private ReadOnlyMemory<byte> _data;
    public void M([Borrowed] Lease lease) => _data = lease.Memory;
    public int Size => _data.Length;
}
""", "NALIX110");

    [Fact]
    public Task Analyze_BorrowedParameterCapturedByQueuedLambda_ReportsNalix110() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease)
        => _ = System.Threading.Tasks.Task.Run(() => lease.Length);
}
""", "NALIX110");

    // ── NALIX119: [Borrowed] only on the implementation ─────────────────────

    [Fact]
    public Task Analyze_BorrowedOnlyOnImplementation_ReportsNalix119() => AssertAsync("""
public interface ISink { void Handle(Lease lease); }
public sealed class C : ISink
{
    public void Handle([Borrowed] Lease lease) { _ = lease.Length; }
}
""", "NALIX119");

    // ── No diagnostics ─────────────────────────────────────────────────────

    [Fact]
    public Task Analyze_SingleDispose_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Api.Peek(lease);
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedPassThenDispose_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Api.Peek(lease);
        Api.Peek(lease);
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_DisposeInBranchThenDisposeAfter_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M(bool fail)
    {
        Lease lease = Lease.Rent();
        if (fail)
        {
            lease.Dispose();
            return;
        }

        Api.Take(lease);
    }
}
""");

    [Fact]
    public Task Analyze_TryTransferThenDisposeOnFailure_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        bool ok = Api.TryTake(lease);
        if (!ok)
        {
            lease.Dispose();
        }
    }
}
""");

    [Fact]
    public Task Analyze_RetainThenDisposeTwice_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        lease.Retain();
        lease.Dispose();
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_ReassignedAfterDispose_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        lease.Dispose();
        lease = Lease.Rent();
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_CapturedByLambda_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M()
    {
        Lease lease = Lease.Rent();
        Action dispose = () => lease.Dispose();
        dispose();
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterStoredInBorrowedField_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    [Borrowed] private Lease? _lease;
    public void M([Borrowed] Lease lease) => _lease = lease;
    public void Clear() => _lease = null;
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterPassedToBorrowed_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease) => Api.Peek(lease);
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterRetainedThenDisposed_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease)
    {
        lease.Retain();
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_CallerOfInheritedBorrowedParameterKeepsOwnership_ReportsNoDiagnostic() => AssertAsync("""
public interface ISink { void Handle([Borrowed] Lease lease); }
public sealed class Sink : ISink
{
    public void Handle(Lease lease) { _ = lease.Length; }
}
public sealed class C
{
    public void M(Sink sink)
    {
        Lease lease = Lease.Rent();
        sink.Handle(lease);
        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterRetainedThenReleasedOnExclusiveBranches_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease, bool queue)
    {
        lease.Retain();
        if (queue)
        {
            Api.Take(lease);
            return;
        }

        lease.Dispose();
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterRetainedThenCapturedByQueuedLambda_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public void M([Borrowed] Lease lease)
    {
        lease.Retain();
        _ = System.Threading.Tasks.Task.Run(() => lease.Dispose());
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterCapturedBySynchronousLambda_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public int M([Borrowed] Lease lease)
    {
        Func<int> length = () => lease.Length;
        return length();
    }
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterPassedToDelegate_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public event EventHandler<Lease>? Received;
    public void M([Borrowed] Lease lease) => this.Received?.Invoke(this, lease);
}
""");

    [Fact]
    public Task Analyze_BorrowedParameterPassedToGenericMethod_ReportsNoDiagnostic() => AssertAsync("""
public sealed class C
{
    public object M([Borrowed] Lease lease) => Tuple.Create(this, lease);
}
""");

    [Fact]
    public Task Analyze_OwnedParameterConditionallyDisposed_ReportsNoNalix039() => AssertAsync("""
public sealed class C
{
    public void M(Lease? lease) => lease?.Dispose();
}
""");

    [Fact]
    public Task Analyze_OwnedParameterStoredInField_ReportsNoNalix039() => AssertAsync("""
public sealed class C
{
    private Lease? _lease;
    public void M(Lease lease) { _lease = lease; }
    public void Clear() => _lease?.Dispose();
}
""");
}
