// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.
using System.Threading.Tasks;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class MissingCodecAnalyzerTests
{
    [Fact]
    public Task Analyze_WhenCodecIsNotReferencedAndLeaseIsReleasedTwice_ReportsReleasedTwice()
        => AnalyzerTestHarness.AssertDiagnosticIdsWithoutCodecAsync(
            """
            using Nalix.Abstractions;

            public static class Consumer
            {
                public static void Run(IBufferLease lease)
                {
                    lease.Dispose();
                    lease.Dispose();
                }
            }
            """,
            "TestProject",
            "NALIX108");

    [Fact]
    public Task Analyze_WhenCodecIsNotReferencedInCoreAssembly_ReportsUnguardedCatch()
        => AnalyzerTestHarness.AssertDiagnosticIdsWithoutCodecAsync(
            """
            using System;

            public static class Listener
            {
                public static void Run(Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            """,
            "Nalix.Network",
            "NALIX073");

    [Fact]
    public Task Analyze_WhenCodecIsNotReferencedAndCodeIsCorrect_ReportsNothing()
        => AnalyzerTestHarness.AssertDiagnosticIdsWithoutCodecAsync(
            """
            using System;
            using Nalix.Abstractions;
            using Nalix.Abstractions.Exceptions;

            public static class Listener
            {
                public static void Run(IBufferLease lease, Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                    }

                    lease.Dispose();
                }
            }
            """,
            "Nalix.Network");

    [Fact]
    public Task Analyze_WhenNoNalixAssemblyIsReferenced_ReportsRequiredSymbolUnresolvedOnce()
        => AnalyzerTestHarness.AssertDiagnosticIdsWithoutNalixAsync(
            """
            public sealed class First
            {
            }

            public sealed class Second
            {
            }
            """,
            "NALIX105");
}
