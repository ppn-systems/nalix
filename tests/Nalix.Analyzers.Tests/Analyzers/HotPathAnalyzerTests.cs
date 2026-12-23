// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using System.Threading.Tasks;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class HotPathAnalyzerTests
{
    // Every case is one statement list placed in a handler, a middleware or an ordinary method.
    private const string Members = """
    private int _field;
    private static int s_field;
    private const int Limit = 3;
    private int[] items = null!;
    private System.Collections.Generic.List<Item> list = null!;
    private Logger logger = null!;
    private Logger? optional;

    private static void Use<T>(T value) { }
    private static void Objects(params object[] values) { }
    private static void Ints(params int[] values) { }
    private static void Boxed(object value) { }
    private static void Run(Action action) { }
    private static void StaticCallback() { }
    private void Callback() { }
""";

    private const string Types = """
public sealed class Logger
{
    public bool IsEnabled(int level) => level > 0;
}

public sealed class Item
{
    public int Id;
    public string Name = "";
}

public readonly struct Wrapper
{
    public static implicit operator string(Wrapper value) => "";
}

public interface IShape { void Draw(); }
public struct Square : IShape { public void Draw() { } }

[Flags]
public enum Options { None = 0, One = 1 }

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

    private const string Usings = """
namespace Demo;
using System.Collections.Generic;
using System.Linq;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;

""";

    private static string Handler(string body) => Usings + Types + """

[PacketHandler]
public sealed class Controller
{

""" + Members + """

    [PacketOpcode(0x1240)]
    [PacketPermission]
    public void Handle(Nalix.Runtime.Dispatching.PacketContext<DemoPacket> context)
    {
        int number = context.GetHashCode();
        int? maybe = number;
        Options options = (Options)number;

""" + body + """

    }
}
""";

    private static string Middleware(string body) => Usings + Types + """

[Nalix.Abstractions.Middleware.MiddlewareOrder(1)]
public sealed class Middleware : Nalix.Abstractions.Middleware.IPacketMiddleware<DemoPacket>
{

""" + Members + """

    public ValueTask InvokeAsync(IPacketContext<DemoPacket> context, Func<CancellationToken, ValueTask> next)
    {
        int number = context.GetHashCode();

""" + body + """

        return default;
    }
}
""";

    private static string Ordinary(string body) => Usings + Types + """

public sealed class Service
{

""" + Members + """

    public void Run(object context)
    {
        int number = context.GetHashCode();
        int? maybe = number;
        Options options = (Options)number;

""" + body + """

    }
}
""";

    public static TheoryData<string> Arrays => new()
    {
        "int[] a = new int[number];",
        "int[] a = new[] { number };",
        "int[] a = { 1, 2 };",
        "Ints(1, 2);",
        "int[] a = [1, 2];",
        "int[] a = [number];",
        "List<int> a = [1];",
        "IEnumerable<int> a = [number];",
        "Span<byte> a = new byte[] { 1, 2 };",
        "ReadOnlySpan<byte> a = new byte[] { (byte)number };",
        "ReadOnlySpan<byte> a = new byte[4];",
        "ReadOnlySpan<string> a = new[] { \"a\" };",
    };

    public static TheoryData<string> SilentArrays => new()
    {
        "Span<byte> a = stackalloc byte[4];",
        "int[] a = new int[0];",
        "int[] a = new int[] { };",
        "int[] a = [];",
        "IEnumerable<int> a = [];",
        "List<int> a = [];",
        "IReadOnlyList<int> a = [];",
        "Ints();",
        "Span<int> a = [number];",
        "ReadOnlySpan<int> a = [1, 2];",
        "ReadOnlySpan<byte> a = new byte[] { 1, 2 };",
        "ReadOnlySpan<int> a = new[] { 1, Limit };",
    };

    public static TheoryData<string> Boxing => new()
    {
        "object a = number;",
        "object a = 1;",
        "object a = maybe;",
        "Boxed(number);",
        "IComparable a = number;",
        "Enum a = options;",
        "ValueType a = number;",
        "IShape a = new Square();",
        "string a = string.Format(\"{0}\", number);",
        "Generic(new Square()); void Generic<T>(T value) where T : struct { object a = value; }",
        "bool a = options.Equals(Options.One);",
    };

    public static TheoryData<string> SilentBoxing => new()
    {
        "string a = \"a\" + number;",
        "string a = number + \"a\";",
        "string a = \"\"; a += number;",
        "bool a = options.HasFlag(Options.One);",
        "string a = new Wrapper();",
        "Generic(number); void Generic<T>(T value) { object a = value; }",
        "object a = \"a\";",
        "Use(number);",
        "Generic(new Square()); void Generic<T>(T value) where T : struct, IShape { value.Draw(); }",
        "string a = number.ToString(); int b = number.GetHashCode();",
    };

    public static TheoryData<string> Closures => new()
    {
        "Run(() => Use(number));",
        "Run(delegate { Use(number); });",
        "Run(() => Use(context));",
        "Run(() => Use(_field));",
        "Run(() => this.Callback());",
        "Run(() => Callback());",
        "Action a = () => Use(number);",
        "Run(this.Callback);",
        "Run(Callback);",
        "Action<Item> a = list.Add;",
    };

    public static TheoryData<string> SilentClosures => new()
    {
        "Run(() => Use(1));",
        "Run(static () => Use(1));",
        "Run(() => Use(Limit));",
        "const int size = 2; Run(() => Use(size));",
        "Run(() => Use(s_field));",
        "Run(() => Use(nameof(number)));",
        "Run(() => { int local = 1; Use(local); });",
        "Func<int, int> a = x => x + 1;",
        "Func<object, bool> a = x => x is int y && y > 0;",
        "Run(StaticCallback);",
        "Run(Local); static void Local() { }",
        "Run(Local); void Local() => Use(number);",
    };

    public static TheoryData<string> Linq => new()
    {
        "IEnumerable<int> a = items.Where(x => x > 0);",
        "int a = items.Sum();",
        "bool a = items.Any(x => x == number);",
        "int a = items.First(x => x == 1);",
        "int a = items.Single();",
        "int[] a = items.ToArray();",
        "IEnumerable<int> a = from x in items where x > number select x * 2;",
        "int[] a = items.Where(x => x > 0).AsEnumerable().ToArray();",
        "int a = items.Where(x => x > 0).Count();",
        "List<int> a = items?.Where(x => x > 0).ToList();",
        "List<int> a = items.Where(x => x > 0)?.ToList();",
        "int[] a = items.Select(Math.Abs).ToArray();",
    };

    public static TheoryData<string> SilentLinq => new()
    {
        "IEnumerable<int> a = items.AsEnumerable();",
        "IEnumerable<int> a = Enumerable.Empty<int>();",
        "bool a = items.TryGetNonEnumeratedCount(out int count);",
        "bool a = items.Any();",
        "int a = items.Count() + items.First() + items.FirstOrDefault() + items.Last() + items.LastOrDefault();",
        "long a = items.LongCount() + items.ElementAt(0) + items.ElementAtOrDefault(1);",
    };

    [Theory]
    [MemberData(nameof(Arrays))]
    [MemberData(nameof(Boxing))]
    [MemberData(nameof(Closures))]
    [MemberData(nameof(Linq))]
    public Task Analyze_AllocatingShapeInHandler_ReportsNalix037Once(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body), "NALIX037");

    [Theory]
    [MemberData(nameof(SilentArrays))]
    [MemberData(nameof(SilentBoxing))]
    [MemberData(nameof(SilentClosures))]
    [MemberData(nameof(SilentLinq))]
    public Task Analyze_NonAllocatingShapeInHandler_ReportsNoDiagnostic(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body));

    [Theory]
    [InlineData("int[] a = new int[number];")]
    [InlineData("object a = number;")]
    [InlineData("Run(() => Use(number));")]
    [InlineData("int a = items.Sum();")]
    public Task Analyze_AllocatingShapeInMiddleware_ReportsNalix037Once(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Middleware(body), "NALIX037");

    [Theory]
    [MemberData(nameof(Arrays))]
    [MemberData(nameof(Boxing))]
    [MemberData(nameof(Closures))]
    [MemberData(nameof(Linq))]
    public Task Analyze_AllocatingShapeInOrdinaryMethod_ReportsNoDiagnostic(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Ordinary(body));

    [Theory]
    [InlineData("List<string> a = list.Where(x => x.Id == number).Select(x => x.Name).ToList();")]
    [InlineData("Objects(number, number);")]
    [InlineData("IEnumerable<int> a = items.Concat(items.Where(x => x > 0));")]
    public Task Analyze_SingleCauseWithSeveralAllocations_ReportsNalix037Once(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body), "NALIX037");

    [Theory]
    [InlineData("Run(() => Use(number)); object a = number;")]
    [InlineData("object[] a = new object[] { number };")]
    [InlineData("int[] a = items.Select(x => new[] { x }.Length).ToArray();")]
    public Task Analyze_TwoCauses_ReportsNalix037Twice(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body), "NALIX037", "NALIX037");

    [Theory]
    [InlineData("Item a = new Item();")]
    [InlineData("int[] a = new int[number];")]
    [InlineData("Objects(number);")]
    [InlineData("List<int> a = [number];")]
    [InlineData("object a = number;")]
    [InlineData("Run(() => Use(number));")]
    [InlineData("Run(this.Callback);")]
    [InlineData("int a = items.Sum();")]
    public async Task Analyze_ShapeOnErrorOrLoggingPath_ReportsOnlyTheCopyOutside(string statement)
    {
        string body = $$"""
        try
        {
            if (number < 0)
            {
                throw new InvalidOperationException(Describe(() => { {{statement}} }));
            }

            string text = number > 0 ? "" : throw new InvalidOperationException(Describe(() => { {{statement}} }));
        }
        catch (Exception)
        {
            {{statement}}
        }

        if (Log.IsEnabled(number))
        {
            {{statement}}
        }

        Outside();
        void Outside() { {{statement}} }
""";
        const string helpers = """

    private static string Describe(Action action) => "";
    private static class Log { public static bool IsEnabled(int level) => level > 0; }

    [PacketOpcode(0x1240)]
""";
        string source = Handler(body).Replace("    [PacketOpcode(0x1240)]", helpers, System.StringComparison.Ordinal);

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX037");
    }

    public static TheoryData<string> EnabledOnly => new()
    {
        "if (logger.IsEnabled(1)) { _ = new Item(); }",
        "if (optional?.IsEnabled(1) == true) { _ = new Item(); }",
        "if (true == optional?.IsEnabled(1)) { _ = new Item(); }",
        "if (optional != null && optional.IsEnabled(1)) { _ = new Item(); }",
        "if (logger.IsEnabled(1) && number > 0) { _ = new Item(); }",
        "if (logger.IsEnabled(1) || logger.IsEnabled(2)) { _ = new Item(); }",
        "bool enabled = logger.IsEnabled(1); if (enabled) { _ = new Item(); }",
        "bool enabled = number > 0 && logger.IsEnabled(1); if (enabled && number > 1) { _ = new Item(); }",
        "if (!logger.IsEnabled(1)) { } else { _ = new Item(); }",
        "if (logger.IsEnabled(1)) { if (number > 0) { } else { _ = new Item(); } }",
        "Item? a = logger.IsEnabled(1) ? new Item() : null;",
    };

    public static TheoryData<string> NotEnabledOnly => new()
    {
        "if (logger.IsEnabled(1)) { } else { _ = new Item(); }",
        "if (!logger.IsEnabled(1)) { _ = new Item(); return; }",
        "Item? a = logger.IsEnabled(1) ? null : new Item();",
        "if (logger.IsEnabled(1)) { return; } else if (number > 0) { object z = number; }",
        "if (logger.IsEnabled(1) || number > 0) { _ = new Item(); }",
        "if (optional?.IsEnabled(1) != true) { _ = new Item(); }",
        "if (optional?.IsEnabled(1) == false) { _ = new Item(); }",
        "bool disabled = !logger.IsEnabled(1); if (disabled) { _ = new Item(); }",
        "bool enabled = logger.IsEnabled(1); enabled = true; if (enabled) { _ = new Item(); }",
        "bool enabled = logger.IsEnabled(1); if (!enabled) { _ = new Item(); }",
        "if (logger.IsEnabled(new[] { number }.Length)) { }",
        "if (!logger.IsEnabled(1)) { return; } _ = new Item();",
    };

    [Theory]
    [MemberData(nameof(EnabledOnly))]
    public Task Analyze_AllocationOnlyWhenLevelIsEnabled_ReportsNoDiagnostic(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body));

    [Theory]
    [MemberData(nameof(NotEnabledOnly))]
    public Task Analyze_AllocationWhenLevelMayBeDisabled_ReportsNalix037(string body)
        => AnalyzerTestHarness.AssertDiagnosticIdsAsync(Handler(body), "NALIX037");

    // Neither compiles, but the analyzer sees such code while it is being typed and must not overflow the stack.
    [Theory]
    [InlineData("bool x = x; if (x) { _ = new Item(); }")]
    [InlineData("bool a = b; bool b = a; if (a) { _ = new Item(); }")]
    public Task Analyze_GuardLocalInitializedFromItself_ReportsNalix037(string body)
        => AnalyzerTestHarness.AssertBrokenSourceDiagnosticIdsAsync(Handler(body), "NALIX037");

    [Theory]
    [InlineData("Item a = new Item();", "an instance of 'Item' via 'new'; consider using ObjectPoolManager or recycling instances")]
    [InlineData("byte[] a = new byte[number];", "a 'byte[]' array; rent a buffer, cache the array or use stackalloc")]
    [InlineData("List<int> a = [number];", "a 'List<int>' collection; reuse or pool the collection")]
    [InlineData("object a = number;", "a box for 'int'; use a generic or strongly typed API instead of object or an interface")]
    [InlineData("Run(() => Use(context));", "a closure that captures 'context'; use a static lambda and pass the state as an argument")]
    [InlineData("Run(this.Callback);", "a delegate for instance method 'Callback'; cache the delegate or use a static method")]
    [InlineData("IEnumerable<int> a = items.Where(x => x > 0);", "through LINQ 'Where'; use a loop instead")]
    public async Task Analyze_AllocationInHandler_DescribesWhatIsAllocated(string body, string expected)
    {
        string[] messages = await AnalyzerTestHarness.GetDiagnosticMessagesAsync([Handler(body)], "NALIX037");

        Assert.Equal(
            "Method 'Handle' is a high-frequency Nalix hot path and allocates " + expected,
            Assert.Single(messages.Distinct()));
    }

    [Fact]
    public Task Analyze_HandlerAgainstRealAssemblies_ReportsNalix037ForEachCause()
    {
        const string source = """
using System;
using System.Linq;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.ProtocolFrames;
using Nalix.Runtime.Dispatching;

namespace Demo;

[PacketHandler]
public sealed class Controller
{
    [PacketOpcode(0x1240)]
    [PacketPermission(Nalix.Abstractions.Security.PermissionLevel.NONE)]
    public void Handle(IPacketContext<Control> context)
    {
        int[] array = new int[context.Packet.SequenceId];
        object box = context.Packet.SequenceId;
        Action closure = () => Console.WriteLine(array);
        int sum = array.Sum();
    }
}
""";

        return AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(source, "NALIX037", "NALIX037", "NALIX037", "NALIX037");
    }
}
