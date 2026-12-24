// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

/// <summary>
/// NALIX123, checked against the shipped Nalix assemblies. In a source, <c>/*!*/</c> marks each place a diagnostic is
/// expected at.
/// </summary>
public sealed class MiddlewareNextAnalyzerTests
{
    private const string Marker = "/*!*/";

    public static TheoryData<string> AlreadyCalled => new()
    {
        "await next(ct); await /*!*/next(ct);",
        "await next(ct); await /*!*/next.Invoke(ct);",
        "await next(ct); Work(); await /*!*/next(ct); ",
        "await next(ct).ConfigureAwait(false); await /*!*/next(ct).ConfigureAwait(false);",
        "await next(ct); await /*!*/next(ct); await /*!*/next(ct);",
        "await Task.WhenAll(next(ct).AsTask(), /*!*/next(ct).AsTask());",
        "if (A) { await next(ct); } else { await next(ct); } await /*!*/next(ct);",
        "if (A) { await next(ct); } else { return; } await /*!*/next(ct);",
        "await next(ct); if (A) { await /*!*/next(ct); }",
        "await next(ct); try { Work(); } catch (Exception) { await /*!*/next(ct); }",
        "await next(ct); try { Work(); } finally { await /*!*/next(ct); }",
        "try { await next(ct); } finally { Work(); } await /*!*/next(ct);",
        "await next(await Token()); await /*!*/next(await Token());",
        "await (next?.Invoke(ct) ?? default); await (next?/*!*/.Invoke(ct) ?? default);",
    };

    public static TheoryData<string> CanRunAgain => new()
    {
        "for (int i = 0; i < 3; i++) { try { await /*!*/next(ct); return; } catch (Exception) { } }",
        "while (true) { try { await /*!*/next(ct); return; } catch (Exception) { } }",
        "for (int i = 0; i < 3; i++) { await /*!*/next(ct); }",
        "do { await /*!*/next(ct); } while (A);",
        "foreach (int i in Items) { await /*!*/next(ct); }",
        "retry: try { await /*!*/next(ct); } catch (InvalidOperationException) { goto retry; }",
        "for (int i = 0; i < 3; i++) { try { await /*!*/next(ct); return; } catch (Exception) when (A) { } }",
        "while (A) { try { await /*!*/next(ct); return; } catch (Exception) { } finally { Work(); } }",
        "while (A) { try { try { await /*!*/next(ct); return; } finally { Work(); } } catch (Exception) { } }",
        "while (A) { try { await /*!*/next(ct); Work(); return; } catch (Exception) { } }",
        "while (A) { await /*!*/next(ct); try { Work(); return; } catch (Exception) { } }",
        "bool sent = false; while (A) { if (!sent) { sent = true; await /*!*/next(ct); } }",
        "while (A) { try { Work(); } finally { await /*!*/next(ct); } }",
        "while (A) { try { try { await /*!*/next(ct); return; } catch (InvalidOperationException) { return; } } catch (Exception) { } }",
        "while (A) { try { try { await /*!*/next(ct); return; } catch (Exception) when (A) { return; } } catch (Exception) { } }",
        "while (A) { try { try { await /*!*/next(ct); return; } catch (Exception) { throw; } } catch (Exception) { } }",
        "while (A) { try { try { await /*!*/next(ct); return; } catch (Exception) { if (A) { throw; } return; } } catch (Exception) { } }",
        "while (A) { try { await /*!*/next(ct); return; } catch (Exception) when (A) { } }",
    };

    public static TheoryData<string> CalledInHandler => new()
    {
        "try { await next(ct); } catch (Exception) { await /*!*/next(ct); }",
        "try { await next(ct); Work(); } catch (Exception) { await /*!*/next(ct); }",
        "try { await next(ct).ConfigureAwait(false); } catch (Exception) { await /*!*/next(ct); }",
        "try { await next.Invoke(ct); } catch (Exception) { await /*!*/next(ct); }",
        "try { await (next?.Invoke(ct) ?? default); } catch (Exception) { await /*!*/next(ct); }",
        "try { ValueTask pending = next(ct); await pending; } catch (Exception) { await /*!*/next(ct); }",
        "try { await next(context.CancellationToken); } catch (Exception) { if (A) { await /*!*/next(ct); } }",
        "try { try { await next(ct); } finally { Work(); } } catch (Exception) { await /*!*/next(ct); }",
        "try { await next(ct); } catch (Exception) when (/*!*/next(ct).IsCompleted) { }",
        "try { await next(ct); } finally { await /*!*/next(ct); }",
        "try { await next(ct); } catch (Exception) { } await /*!*/next(ct);",
        "try { try { await next(ct); } catch (Exception) { throw; } } catch (Exception) { await /*!*/next(ct); }",
        "try { try { try { await next(ct); throw new InvalidOperationException(); } catch (Exception) { throw; } } finally { Work(); } } catch (Exception) { await /*!*/next(ct); }",
        "try { await next(Map[0]); } catch (Exception) { await /*!*/next(ct); }",
    };

    public static TheoryData<string> Silent => new()
    {
        // Exclusive branches.
        "if (A) { await next(ct); } else { await next(ct); }",
        "switch (Number) { case 0: await next(ct); return; case 1: await next(ct); return; default: await next(ct); return; }",
        "await (Number switch { 0 => next(ct), _ => next(ct) });",
        "await (A ? next(ct) : next(ct));",
        "if (A) { await next(ct); return; } await next(ct);",

        // Only some paths reach the second call after a first one.
        "if (A) { await next(ct); } if (!A) { await next(ct); }",
        "if (A) { await next(ct); } await next(ct);",
        "try { Work(); await next(ct); } finally { if (A) { Work(); } }",
        "try { Work(); await next(ct); } finally { await next(ct); }",

        // The try block does not start with the call.
        "try { Work(); await next(ct); } catch (Exception) { await next(ct); }",
        "try { if (A) { await next(ct); } } catch (Exception) { await next(ct); }",
        "try { await next(await Token()); } catch (Exception) { await next(ct); }",
        "try { Work(); } catch (Exception) { await next(ct); }",

        // Loops that cannot come back to the call.
        "foreach (int i in Items) { await next(ct); break; }",
        "while (A) { await next(ct); return; }",
        "while (true) { try { await next(ct); break; } finally { Work(); } }",
        "for (int i = 0; i < 3; i++) { if (A) { try { await next(ct); return; } finally { Work(); } } }",
        "while (A) { try { Work(); } catch (Exception) { await next(ct); return; } }",
        "do { await next(ct); } while (false);",
        "for (int i = 0; i < 3; i++) { Work(); } await next(ct);",

        // An exception does not get past a catch of everything.
        "while (A) { try { try { await next(ct); return; } catch (Exception) { return; } } catch (Exception) { } }",
        "while (A) { try { try { await next(ct); return; } catch { return; } } catch (Exception) { } }",

        // A rethrow passes on what was thrown before the call.
        "try { try { Work(); } catch (Exception) { throw; } await next(ct); } catch (Exception) { } await next(ct);",

        // An indexer argument is work done before the call.
        "try { await next(Map[int.Parse(\"0\")]); } catch (Exception) { await next(ct); }",

        // A filter that throws counts as false.
        "while (A) { try { try { await next(ct); return; } catch (OperationCanceledException) when (A) { return; } catch (Exception) { return; } } catch (Exception) { } }",

        // Not tracked.
        "await Helper(next, ct); await Helper(next, ct);",
        "await Local(); await Local(); ValueTask Local() => next(ct);",
        "Func<ValueTask> run = () => next(ct); await run(); await run();",
        "await next(ct); Func<ValueTask> run = async () => { await next(ct); await next(ct); };",
        "next = static _ => default; await next(ct); await next(ct);",
        "await next(ct); await next(ct); next = static _ => default;",
        "next ??= static _ => default; await next(ct); await next(ct);",
        "next += static _ => default; await next(ct); await next(ct);",
        "(next, _) = (next, 0); await next(ct); await next(ct);",
        "Replace(ref next); await next(ct); await next(ct);",
        "void Change() => next = static _ => default; Change(); await next(ct); await next(ct);",
        "Func<CancellationToken, ValueTask> other = static _ => default; await other(ct); await other(ct);",
        "await next(ct); await (A ? next : static _ => default)(ct);",
    };

    [Theory]
    [MemberData(nameof(AlreadyCalled))]
    public Task InvokeAsync_WhenEveryPathAlreadyCalledNext_ReportsTheLaterCall(string body) => AssertMarkedAsync(Middleware(body));

    [Theory]
    [MemberData(nameof(CanRunAgain))]
    public Task InvokeAsync_WhenCallCanRunAgainAfterItself_ReportsThatCall(string body) => AssertMarkedAsync(Middleware(body));

    [Theory]
    [MemberData(nameof(CalledInHandler))]
    public Task InvokeAsync_WhenTryStartsWithNextAndHandlerCallsIt_ReportsTheHandlerCall(string body) => AssertMarkedAsync(Middleware(body));

    [Theory]
    [MemberData(nameof(Silent))]
    public Task InvokeAsync_WhenNoCallIsCertainlyRepeated_ReportsNothing(string body) => AssertMarkedAsync(Middleware(body));

    [Theory]
    [InlineData("public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) { next(default); return /*!*/next(default); }")]
    [InlineData("public async ValueTask InvokeAsync(IPacketContext<IPacket> c, Func<CancellationToken, ValueTask> proceed) { await proceed(default); await /*!*/proceed(default); }")]
    [InlineData("async ValueTask IPacketMiddleware<IPacket>.InvokeAsync(IPacketContext<IPacket> c, Func<CancellationToken, ValueTask> next) { await next(default); await /*!*/next(default); }")]
    [InlineData("public ValueTask InvokeAsync(IPacketContext<IPacket> c, Func<CancellationToken, ValueTask> next) => Pair(next(default), /*!*/next(default)); static ValueTask Pair(ValueTask a, ValueTask b) => a;")]
    public Task InvokeAsync_WithAnyDeclarationForm_ReportsTheLaterCall(string member)
        => AssertMarkedAsync(Source($"public sealed class Twice : IPacketMiddleware<IPacket> {{ {member} }}"));

    [Theory]
    [InlineData("switch (context.GetHashCode()) { case 0: return next(default); case 1: return next(default); default: return next(default); }")]
    [InlineData("if (context.SkipOutbound) return next(default); return next(default);")]
    [InlineData("return context.SkipOutbound ? next(default) : next(default);")]
    public Task InvokeAsync_WhenEveryBranchReturnsNext_ReportsNothing(string body) => AssertMarkedAsync(Returning(body));

    [Theory]
    [InlineData("try { return next(default); } catch (Exception) { return /*!*/next(default); }")]
    [InlineData("try { return next(context.CancellationToken); } finally { _ = /*!*/next(default); }")]
    public Task InvokeAsync_WhenHandlerFollowsReturnedNext_ReportsTheHandlerCall(string body) => AssertMarkedAsync(Returning(body));

    [Theory]
    [InlineData("public sealed class Other { public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) { await next(default); await next(default); } }")]
    [InlineData("public sealed class Other : IPacketMiddleware<IPacket> { public ValueTask InvokeAsync(IPacketContext<IPacket> c, Func<CancellationToken, ValueTask> next) => next(default); public async ValueTask Run(IPacketContext<IPacket> c, Func<CancellationToken, ValueTask> next) { await next(default); await next(default); } }")]
    [InlineData("public sealed class Other { [PacketOpcode(0x1001)] public async ValueTask Handle(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) { await next(default); await next(default); } }")]
    public Task InvokeAsync_WhenNotPacketMiddleware_ReportsNothing(string type) => AssertMarkedAsync(Source(type));

    [Fact]
    public async Task InvokeAsync_WhenRetriedInLoop_ReportsOneWarningNamingTheParameter()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            Middleware("for (int i = 0; i < 3; i++) { try { await next(ct); return; } catch (Exception) { } }"));

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NALIX123", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(
            "'next' can be called again here, and the handler does not run a second time",
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public Task InvokeAsync_WithVeryDeepExpression_ReportsTheLaterCall()
    {
        string sum = string.Join(" + ", Enumerable.Repeat("Number", 5000));

        return AssertMarkedAsync(Middleware($"await next(ct); int total = {sum}; await /*!*/next(ct);"));
    }

    [Theory]
    [InlineData("await next(ct); await next(")]
    [InlineData("while (A) { try { await next(ct); return; } catch { ")]
    [InlineData("await next(ct, 1); await next(); Missing(next); goto nowhere;")]
    [InlineData("try { var x = ; } finally { await next(ct); break; }")]
    public async Task InvokeAsync_WithBrokenSource_DoesNotThrow(string body)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(Middleware(body), allowErrors: true);

        Assert.DoesNotContain(diagnostics, static d => d.Id == "AD0001");
    }

    private static string Source(string types) => """
#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;

namespace Demo;


""" + types;

    private static string Returning(string body) => Source($$"""
public sealed class Forward : IPacketMiddleware<IPacket>
{
    public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
    {
        {{body}}
    }
}
""");

    private static string Middleware(string body) => Source("""
public sealed class Retry : IPacketMiddleware<IPacket>
{
    private static bool A => Environment.TickCount > 0;

    private static int Number => Environment.TickCount;

    private static readonly int[] Items = [1, 2];

    private static readonly System.Collections.Generic.Dictionary<int, CancellationToken> Map = [];

    private static void Work() { }

    private static ValueTask<CancellationToken> Token() => default;

    private static ValueTask Helper(Func<CancellationToken, ValueTask> step, CancellationToken ct) => step(ct);

    private static void Replace(ref Func<CancellationToken, ValueTask> step) { }

    public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
    {
        CancellationToken ct = context.CancellationToken;

""" + body + """

    }
}
""");

    private static async Task AssertMarkedAsync(string marked)
    {
        List<int> expected = [];
        string source = marked;
        for (int at = source.IndexOf(Marker, StringComparison.Ordinal); at >= 0; at = source.IndexOf(Marker, StringComparison.Ordinal))
        {
            expected.Add(at);
            source = source.Remove(at, Marker.Length);
        }

        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source);

        Assert.All(diagnostics, static d => Assert.Equal("NALIX123", d.Id));
        Assert.Equal(expected, [.. diagnostics.Select(static d => d.Location.SourceSpan.Start).Order()]);
    }

    // Only NALIX123 and analyzer crashes (AD0001, which has no location) are returned.
    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, bool allowErrors = false)
    {
        string[] assemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        CSharpCompilation compilation = CSharpCompilation.Create(
            "MiddlewareNextTestProject",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            [.. assemblies.Distinct(StringComparer.OrdinalIgnoreCase).Select(static path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        Diagnostic[] errors = [.. compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(allowErrors == (errors.Length > 0), string.Join(System.Environment.NewLine, errors.Select(static d => d.ToString())));

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(timeout.Token);

        return [.. diagnostics.Where(static d => d.Id is "NALIX123" or "AD0001")];
    }
}
