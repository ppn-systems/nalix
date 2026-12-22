// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="RpcClientGenerator"/>.
/// </summary>
public sealed class RpcClientGeneratorTests
{
    private const string Source = """
        using System.Threading.Tasks;
        using Nalix.Abstractions.Networking.Rpc;
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Abstractions.Primitives;
        using Nalix.SDK.Transport.Rpc;

        namespace GenHarness.Rpc;

        public struct HarnessRequest : IPacket
        {
            public PacketHeader Header { get; set; }
            public int Length => 0;
            public byte[] Serialize() => [];
            public int Serialize(System.Span<byte> buffer) => 0;
        }

        public class HarnessResponse : IPacket, IPacketStaticOpcode
        {
            public PacketHeader Header { get; set; }
            public int Length => 0;
            public byte[] Serialize() => [];
            public int Serialize(System.Span<byte> buffer) => 0;
            public static ushort StaticOpCode => 9001;
        }

        [RpcService]
        public interface IHarnessRpcService
        {
            ValueTask PingAsync(HarnessRequest request);
            RpcCall<HarnessResponse> RequestAsync(HarnessRequest request);
        }
        """;

    [Fact]
    public void Generate_RpcServiceInterface_EmitsProxyClass()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), Source);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) source = result.GeneratedSources
            .Single(static s => s.HintName.Contains("HarnessRpcService_RpcClient"));
        Assert.Contains("class HarnessRpcService_RpcClient", source.Text);
        Assert.Contains("RegisterFactory", source.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new RpcClientGenerator(), Source);

    [Fact]
    public void Generate_TaskOfTReturnType_EmitsMethodBody()
    {
        const string source = """
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Primitives;

            namespace GenHarness.Rpc.TaskReturn;

            public struct HarnessRequest : IPacket
            {
                public PacketHeader Header { get; set; }
                public int Length => 0;
                public byte[] Serialize() => [];
                public int Serialize(System.Span<byte> buffer) => 0;
            }

            public class HarnessResponse : IPacket, IPacketStaticOpcode
            {
                public PacketHeader Header { get; set; }
                public int Length => 0;
                public byte[] Serialize() => [];
                public int Serialize(System.Span<byte> buffer) => 0;
                public static ushort StaticOpCode => 9002;
            }

            [RpcService]
            public interface IHarnessTaskRpcService
            {
                Task<HarnessResponse> RequestAsync(HarnessRequest request);
                Task PingAsync(HarnessRequest request);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) generated = result.GeneratedSources
            .Single(static s => s.HintName.Contains("HarnessTaskRpcService_RpcClient"));
        Assert.Contains(".RequestAsync<", generated.Text);
        Assert.Contains(".AsTask()", generated.Text);
        Assert.Contains("_session.SendAsync(", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_KeywordParameterNames_EmitsVerbatimIdentifiers()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.SDK.Options;

            namespace GenHarness.Rpc.Keywords;

            public sealed class EventReq : Nalix.Codec.DataFrames.PacketBase<EventReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0501;
                public override int Length => PacketConstants.HeaderSize;
            }

            public sealed class EventReply : Nalix.Codec.DataFrames.PacketBase<EventReply>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0502;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface IEventService
            {
                ValueTask PublishAsync(EventReq @event, bool? @checked, CancellationToken @params);
                Task<EventReply> QueryAsync(EventReq @event, RequestOptions? @object, Func<EventReply, bool>? @class, CancellationToken @fixed = default);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("PublishAsync(global::GenHarness.Rpc.Keywords.EventReq @event, bool? @checked, global::System.Threading.CancellationToken @params)", generated.Text);
        Assert.Contains("return _session.RequestAsync<global::GenHarness.Rpc.Keywords.EventReply>(@event, @object, @class, @fixed).AsTask();", generated.Text);
    }

    [Fact]
    public void Generate_KeywordMethodNames_EmitsVerbatimIdentifiers()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Networking.Rpc;

            namespace GenHarness.Rpc.KeywordMethods;

            public sealed class EventReq : Nalix.Codec.DataFrames.PacketBase<EventReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0511;
                public override int Length => PacketConstants.HeaderSize;
            }

            public sealed class EventReply : Nalix.Codec.DataFrames.PacketBase<EventReply>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0512;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface IKeywordService
            {
                ValueTask @event(EventReq request);
                Task<EventReply> @class(EventReq request);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("ValueTask @event(global::GenHarness.Rpc.KeywordMethods.EventReq request)", generated.Text);
        Assert.Contains(" @class(global::GenHarness.Rpc.KeywordMethods.EventReq request)", generated.Text);
    }

    [Fact]
    public void Generate_RefKindParameters_ImplementInterfaceMethods()
    {
        const string source = """
            #nullable enable
            using System.Threading;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Networking.Rpc;

            namespace GenHarness.Rpc.RefKinds;

            public sealed class RefReq : Nalix.Codec.DataFrames.PacketBase<RefReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0541;
                public override int Length => PacketConstants.HeaderSize;
            }

            public sealed class RefReply : Nalix.Codec.DataFrames.PacketBase<RefReply>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0542;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface IRefKindService
            {
                ValueTask SendInAsync(in RefReq request, in CancellationToken ct);
                Task<RefReply> QueryReadOnlyAsync(ref readonly RefReq request, CancellationToken ct = default);
                ValueTask SendRefAsync(ref RefReq request);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("SendInAsync(in global::GenHarness.Rpc.RefKinds.RefReq request, in global::System.Threading.CancellationToken ct)", generated.Text);
        Assert.Contains("QueryReadOnlyAsync(ref readonly global::GenHarness.Rpc.RefKinds.RefReq request, global::System.Threading.CancellationToken ct = default)", generated.Text);
        Assert.Contains("SendRefAsync(ref global::GenHarness.Rpc.RefKinds.RefReq request)", generated.Text);
    }

    [Fact]
    public void Generate_NullDefaultsDeclaredWithNullableDisabled_EmitNoNullableWarnings()
    {
        const string source = """
            #nullable disable
            using System;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.SDK.Options;

            namespace GenHarness.Rpc.Oblivious;

            public sealed class PlainReq : Nalix.Codec.DataFrames.PacketBase<PlainReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0543;
                public override int Length => PacketConstants.HeaderSize;
            }

            public sealed class PlainReply : Nalix.Codec.DataFrames.PacketBase<PlainReply>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0544;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface IPlainService
            {
                Task<PlainReply> QueryAsync(PlainReq request, RequestOptions options = null, Func<PlainReply, bool> filter = null);
                ValueTask NotifyAsync(PlainReq request, RequestOptions options);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        Microsoft.CodeAnalysis.Diagnostic[] warnings = [.. result.OutputCompilation.GetDiagnostics()
            .Where(static d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)];
        Assert.True(warnings.Length == 0, string.Join(System.Environment.NewLine, warnings.Select(static d => d.ToString())));
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("global::Nalix.SDK.Options.RequestOptions? options = null, global::System.Func<global::GenHarness.Rpc.Oblivious.PlainReply, bool>? filter = null)", generated.Text);
        Assert.Contains("NotifyAsync(global::GenHarness.Rpc.Oblivious.PlainReq request, global::Nalix.SDK.Options.RequestOptions options)", generated.Text);
    }

    [Fact]
    public void Generate_SameNamedInterfacesNestedInDifferentTypes_EmitDistinctClients()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;

            namespace GenHarness.Rpc.NestedTwins;

            public sealed class TwinReq : Nalix.Codec.DataFrames.PacketBase<TwinReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0521;
                public override int Length => PacketConstants.HeaderSize;
            }

            public static class LobbyContracts
            {
                [RpcService]
                public interface IChatService
                {
                    ValueTask SendAsync(TwinReq request);
                }
            }

            public static class GuildContracts
            {
                [RpcService]
                public interface IChatService
                {
                    ValueTask SendAsync(TwinReq request);
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Equal(2, result.GeneratedSources.Length);
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class LobbyContracts_ChatService_RpcClient : global::GenHarness.Rpc.NestedTwins.LobbyContracts.IChatService"));
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class GuildContracts_ChatService_RpcClient : global::GenHarness.Rpc.NestedTwins.GuildContracts.IChatService"));
    }

    [Fact]
    public void Generate_InterfacesMappingToSameClientName_EmitDistinctClients()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;

            namespace GenHarness.Rpc.NameClash
            {
                public sealed class ClashReq : Nalix.Codec.DataFrames.PacketBase<ClashReq>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x0531;
                    public override int Length => PacketConstants.HeaderSize;
                }

                [RpcService]
                public interface IChat
                {
                    ValueTask SendAsync(ClashReq request);
                }

                [RpcService]
                public interface Chat
                {
                    ValueTask PostAsync(ClashReq request);
                }

                [RpcService]
                public interface ILobby
                {
                    ValueTask JoinAsync(ClashReq request);
                }

                namespace Sub
                {
                    [RpcService]
                    public interface IRoom
                    {
                        ValueTask EnterAsync(ClashReq request);
                    }
                }
            }

            namespace GenHarness.Rpc.NameClash_Sub
            {
                [RpcService]
                public interface IRoom
                {
                    ValueTask EnterAsync(GenHarness.Rpc.NameClash.ClashReq request);
                }
            }

            [RpcService]
            public interface IGlobalRoom
            {
                ValueTask EnterAsync(GenHarness.Rpc.NameClash.ClashReq request);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Equal(6, result.GeneratedSources.Length);
        Assert.Equal(6, result.GeneratedSources.Select(static s => s.HintName).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class Chat_RpcClient1 : global::GenHarness.Rpc.NameClash.Chat"));
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class Chat_RpcClient2 : global::GenHarness.Rpc.NameClash.IChat"));
        Assert.Contains(result.GeneratedSources, static s => s.HintName == "GenHarness_Rpc_NameClash_Lobby_RpcClient.g.cs" && s.Text.Contains("class Lobby_RpcClient : "));
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class Room_RpcClient : global::GenHarness.Rpc.NameClash.Sub.IRoom"));
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("class Room_RpcClient : global::GenHarness.Rpc.NameClash_Sub.IRoom"));
        Assert.Contains(result.GeneratedSources, static s => s.HintName == "GlobalRoom_RpcClient.g.cs");
    }

    [Fact]
    public void Generate_UnsupportedReturnType_ReportsNalix066()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Primitives;

            namespace GenHarness.Rpc.Unsupported;

            public struct HarnessRequest : IPacket
            {
                public PacketHeader Header { get; set; }
                public int Length => 0;
                public byte[] Serialize() => [];
                public int Serialize(System.Span<byte> buffer) => 0;
            }

            [RpcService]
            public interface IHarnessUnsupportedRpcService
            {
                int Ping(HarnessRequest request);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "NALIX066");

        (string HintName, string Text) generated = result.GeneratedSources
            .Single(static s => s.HintName.Contains("HarnessUnsupportedRpcService_RpcClient"));
        Assert.Contains("NotSupportedException", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_GenericRpcServiceInterface_ReportsNalix069AndEmitsNoClient()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;

            namespace GenHarness.Rpc.Generic;

            public sealed class GenReq : Nalix.Codec.DataFrames.PacketBase<GenReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0551;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface IGenericService<TRequest> where TRequest : IPacket
            {
                ValueTask SendAsync(TRequest request);
            }

            public static class Contracts<TTag>
            {
                [RpcService]
                public interface INestedService
                {
                    ValueTask SendAsync(GenReq request);
                }
            }

            [RpcService]
            public interface IClosedService : IGenericService<GenReq>
            {
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Microsoft.CodeAnalysis.Diagnostic[] nalix069 = [.. result.GeneratorDiagnostics.Where(static d => d.Id == "NALIX069")];
        Assert.Equal(2, nalix069.Length);
        Assert.Equal(result.GeneratorDiagnostics.Length, nalix069.Length);
        Assert.All(nalix069, static d => Assert.True(d.Location.IsInSource));
        Assert.Contains(nalix069, static d => d.GetMessage().Contains("'GenHarness.Rpc.Generic.IGenericService<TRequest>'"));
        Assert.Contains(nalix069, static d => d.GetMessage().Contains("'GenHarness.Rpc.Generic.Contracts<TTag>.INestedService'"));

        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("class ClosedService_RpcClient : global::GenHarness.Rpc.Generic.IClosedService", generated.Text);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_InterfaceWithoutRpcServiceAttribute_EmitsNothing()
    {
        const string source = """
            namespace GenHarness.Rpc.Empty;

            public interface INotAnRpcService
            {
                void Foo();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratedSources);
        Assert.Empty(result.GeneratorDiagnostics);
    }

    [Fact]
    public void Generate_InterfaceNestedInContainingClass_CompilesCleanly()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;

            namespace GenHarness.Rpc.Nested;

            public sealed class NestedReq : Nalix.Codec.DataFrames.PacketBase<NestedReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0301;
                public override int Length => PacketConstants.HeaderSize;
            }

            public static class ChatContracts
            {
                [RpcService]
                public interface IChatService
                {
                    ValueTask SendAsync(NestedReq request);
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("class ChatContracts_ChatService_RpcClient : global::GenHarness.Rpc.Nested.ChatContracts.IChatService", generated.Text);
    }

    [Fact]
    public void Generate_PredicateCancellationEncryptAndStringDefault_ForwardsAllArguments()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.SDK.Options;
            using Nalix.SDK.Transport.Rpc;

            namespace GenHarness.Rpc;

            public sealed class EchoRequest : PacketBase<EchoRequest>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0101;
            }

            public sealed class EchoReply : PacketBase<EchoReply>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0102;
            }

            public sealed class EchoChunk : PacketBase<EchoChunk>, IPacketStaticOpcode, IPacketStreamable
            {
                public static ushort StaticOpCode => 0x0103;
            }

            [RpcService]
            public interface IAdvancedRpcService
            {
                Task PingAsync(EchoRequest request, bool? encrypt = true, CancellationToken ct = default);
                Task<EchoReply> RequestAsync(EchoRequest request, Func<EchoReply, bool>? filter = null, string? tag = "v1", CancellationToken ct = default);
                RpcCall<EchoReply> CallAsync(EchoRequest request, RequestOptions? options, Func<EchoReply, bool>? filter, bool? encrypt = true, CancellationToken ct = default);
                RpcStream<EchoChunk> StreamAsync(EchoRequest request, RequestOptions? options, Func<EchoChunk, bool>? filter, CancellationToken ct = default);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);

        Assert.Contains("_session.SendAsync(request, encrypt: encrypt, ct: ct)", generated.Text);
        Assert.Contains("WithEncrypt(__encrypt)", generated.Text);
        Assert.Contains("filter, ct).AsTask()", generated.Text);
        Assert.Contains("return new RpcCall<global::GenHarness.Rpc.EchoReply>(_session, request, (encrypt is bool __encrypt ? (options ?? RequestOptions.Default).WithEncrypt(__encrypt) : options), filter, ct);", generated.Text);
        Assert.Contains("return new RpcStream<global::GenHarness.Rpc.EchoChunk>(_session, request, options, filter, ct);", generated.Text);
        Assert.Contains("\"v1\"", generated.Text);
    }

    [Fact]
    public void Generate_CrossNamespaceInheritedAndDuplicateNameInterfaces_CompilesCleanly()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.SDK.Transport.Rpc;

            namespace GenHarness.Rpc.Models
            {
                public sealed class RemoteReq : Nalix.Codec.DataFrames.PacketBase<RemoteReq>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x0201;
                    public override int Length => PacketConstants.HeaderSize;
                }

                public sealed class RemoteResp : Nalix.Codec.DataFrames.PacketBase<RemoteResp>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x0202;
                    public override int Length => PacketConstants.HeaderSize;
                }
            }

            namespace GenHarness.Rpc.AreaA
            {
                public interface IBaseService
                {
                    ValueTask<GenHarness.Rpc.Models.RemoteResp> PingBaseAsync(GenHarness.Rpc.Models.RemoteReq req);
                }

                [RpcService]
                public interface IDupService : IBaseService
                {
                    Task<GenHarness.Rpc.Models.RemoteResp> CallChildAsync(GenHarness.Rpc.Models.RemoteReq req);
                }
            }

            namespace GenHarness.Rpc.AreaB
            {
                [RpcService]
                public interface IDupService
                {
                    RpcCall<GenHarness.Rpc.Models.RemoteResp> CallOtherAsync(GenHarness.Rpc.Models.RemoteReq req);
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Equal(2, result.GeneratedSources.Length);
    }

    [Fact]
    public void Generate_ResponseNamespaceShadowedByAType_QualifiesResponseTypeGlobally()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.SDK.Transport.Rpc;
            using Lobby.Packets;

            namespace Lobby
            {
                // Named like its namespace: inside Lobby.Client, "Lobby" binds to this class, not to the namespace.
                public sealed class Lobby { }
            }

            namespace Lobby.Packets
            {
                public sealed class PingReq : Nalix.Codec.DataFrames.PacketBase<PingReq>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x0501;
                    public override int Length => PacketConstants.HeaderSize;
                }

                public sealed class PongResp : Nalix.Codec.DataFrames.PacketBase<PongResp>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x0502;
                    public override int Length => PacketConstants.HeaderSize;
                }
            }

            namespace Lobby.Client
            {
                [RpcService]
                public interface ILobbyService
                {
                    ValueTask<PongResp> PingAsync(PingReq request);
                    Task<PongResp> PingTaskAsync(PingReq request);
                    RpcCall<PongResp> PingCall(PingReq request);
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("return _session.RequestAsync<global::Lobby.Packets.PongResp>(request, null, null, default);", generated.Text);
        Assert.Contains("return new RpcCall<global::Lobby.Packets.PongResp>(_session, request, null, null, default);", generated.Text);
    }

    [Fact]
    public void Generate_SendOnlyMethodWithRequestOptions_ForwardsOptionsEncrypt()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.SDK.Options;

            namespace GenHarness.Rpc.SendOptions;

            public sealed class NoticeReq : Nalix.Codec.DataFrames.PacketBase<NoticeReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0401;
                public override int Length => PacketConstants.HeaderSize;
            }

            [RpcService]
            public interface INoticeService
            {
                ValueTask NotifyAsync(NoticeReq request, RequestOptions? options);
                Task NotifyOverrideAsync(NoticeReq request, RequestOptions? options, bool? encrypt = null);
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains("return new ValueTask(_session.SendAsync(request, encrypt: options?.Encrypt, ct: default));", generated.Text);
        Assert.Contains("return _session.SendAsync(request, encrypt: encrypt ?? options?.Encrypt, ct: default);", generated.Text);
    }

    [Fact]
    public void Generate_GenericRpcMethods_ImplementInterfaceAndCompile()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Rpc;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.SDK.Options;
            using Nalix.SDK.Transport.Rpc;

            namespace GenHarness.Rpc.GenericMethods;

            public sealed class GenReq : Nalix.Codec.DataFrames.PacketBase<GenReq>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x0561;
                public override int Length => PacketConstants.HeaderSize;
            }

            public interface IBaseService
            {
                ValueTask<TResponse> FindAsync<TResponse>(GenReq request, Func<TResponse, bool>? match = null)
                    where TResponse : class, IPacket, IPacketStaticOpcode;
            }

            [RpcService]
            public interface IGenericMethodService : IBaseService
            {
                ValueTask SendAsync<TRequest>(TRequest request, bool? encrypt = null) where TRequest : IPacket;

                RpcCall<TResponse> AskAsync<TResponse>(GenReq request, RequestOptions? options = null)
                    where TResponse : class, IPacket, IPacketStaticOpcode;

                Task<TResponse> GetAsync<TRequest, TResponse>(TRequest request)
                    where TRequest : IPacket
                    where TResponse : class, IPacket, IPacketStaticOpcode;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new RpcClientGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        (string HintName, string Text) generated = Assert.Single(result.GeneratedSources);
        Assert.Contains(
            "global::System.Threading.Tasks.ValueTask global::GenHarness.Rpc.GenericMethods.IGenericMethodService.SendAsync<TRequest>(TRequest request, bool? encrypt) where TRequest : default",
            generated.Text);
        Assert.Contains("global::GenHarness.Rpc.GenericMethods.IBaseService.FindAsync<TResponse>(", generated.Text);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Microsoft.CodeAnalysis.Diagnostic[] warnings = [.. result.OutputCompilation.GetDiagnostics()
            .Where(static d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)];
        Assert.True(warnings.Length == 0, string.Join(System.Environment.NewLine, warnings.Select(static d => d.ToString())));
    }
}
