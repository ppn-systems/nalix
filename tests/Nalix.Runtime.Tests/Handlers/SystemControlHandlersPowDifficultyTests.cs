// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SystemControlHandlersPowDifficultyTests
{
    private static readonly FieldInfo s_policyField =
        typeof(SystemControlHandlers).GetField("s_powPolicy", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public async Task HandleAsync_PowRequestWhenPolicyDifficultyIsZero_IssuesChallengeThatVerifies()
    {
        IProofOfWorkPolicy policy = Substitute.For<IProofOfWorkPolicy>();
        _ = policy.CurrentDifficulty.Returns((byte)0);

        object? original = s_policyField.GetValue(null);
        s_policyField.SetValue(null, policy);
        try
        {
            using FakeConnection connection = new() { IdleTimeoutMs = 15_000 };

            Control powReq = new();
            powReq.Initialize(ControlType.POW_REQUEST, sequenceId: 1);
            using (PacketContext<Control> requestContext = PacketContextFactory.Create(powReq, connection, encryptedOnWire: false))
            {
                await SystemControlHandlers.HandleAsync(requestContext);
            }

            connection.FakeTcp.SentMessages.Should().ContainSingle();
            using ProofOfWorkChallenge challenge = ProofOfWorkChallenge.Deserialize(connection.FakeTcp.SentMessages[0]);
            challenge.Difficulty.Should().BeGreaterThan(0, "the proof handler rejects difficulty 0, so the server must never issue it");

            Bytes32 nonce = challenge.Nonce;
            long solution = ProofOfWorkSolver.SolveChallenge(nonce.AsSpan(), challenge.Difficulty, challenge.TimestampTicks);

            ProofOfWorkProof proof = new();
            proof.Initialize(challenge.Nonce, challenge.Difficulty, challenge.TimestampTicks, challenge.Mac, solution);
            using (PacketContext<ProofOfWorkProof> proofContext = PacketContextFactory.Create(proof, connection))
            {
                ProofOfWorkHandlers.HandleAsync(proofContext);
            }

            connection.Disconnected.Should().BeFalse("a correct answer to a server-issued challenge must be accepted");
            connection.Level.Should().Be(PermissionLevel.POW_VERIFIED);
        }
        finally
        {
            s_policyField.SetValue(null, original);
        }
    }

    [Fact]
    public async Task HandleAsync_ProofBelowCurrentlyRequiredDifficulty_DisconnectsWithoutVerifying()
    {
        IProofOfWorkPolicy policy = Substitute.For<IProofOfWorkPolicy>();
        _ = policy.CurrentDifficulty.Returns((byte)1);

        object? original = s_policyField.GetValue(null);
        s_policyField.SetValue(null, policy);
        try
        {
            using FakeConnection connection = new() { IdleTimeoutMs = 15_000 };

            Control powReq = new();
            powReq.Initialize(ControlType.POW_REQUEST, sequenceId: 1);
            using (PacketContext<Control> requestContext = PacketContextFactory.Create(powReq, connection, encryptedOnWire: false))
            {
                await SystemControlHandlers.HandleAsync(requestContext);
            }

            connection.FakeTcp.SentMessages.Should().ContainSingle();
            using ProofOfWorkChallenge challenge = ProofOfWorkChallenge.Deserialize(connection.FakeTcp.SentMessages[0]);
            challenge.Difficulty.Should().Be(1);

            Bytes32 nonce = challenge.Nonce;
            long solution = ProofOfWorkSolver.SolveChallenge(nonce.AsSpan(), challenge.Difficulty, challenge.TimestampTicks);

            // The server raises the required difficulty while the cheap challenge is still inside its validity window.
            _ = policy.CurrentDifficulty.Returns((byte)20);

            ProofOfWorkProof proof = new();
            proof.Initialize(challenge.Nonce, challenge.Difficulty, challenge.TimestampTicks, challenge.Mac, solution);
            using (PacketContext<ProofOfWorkProof> proofContext = PacketContextFactory.Create(proof, connection))
            {
                ProofOfWorkHandlers.HandleAsync(proofContext);
            }

            connection.Disconnected.Should().BeTrue("a challenge issued below the difficulty the server now requires must not pass the gate");
            connection.Level.Should().NotBe(PermissionLevel.POW_VERIFIED);
        }
        finally
        {
            s_policyField.SetValue(null, original);
        }
    }

    [Fact]
    public async Task HandleAsync_ProofAboveCurrentlyRequiredDifficulty_IsAccepted()
    {
        IProofOfWorkPolicy policy = Substitute.For<IProofOfWorkPolicy>();
        _ = policy.CurrentDifficulty.Returns((byte)4);

        object? original = s_policyField.GetValue(null);
        s_policyField.SetValue(null, policy);
        try
        {
            using FakeConnection connection = new() { IdleTimeoutMs = 15_000 };

            Control powReq = new();
            powReq.Initialize(ControlType.POW_REQUEST, sequenceId: 1);
            using (PacketContext<Control> requestContext = PacketContextFactory.Create(powReq, connection, encryptedOnWire: false))
            {
                await SystemControlHandlers.HandleAsync(requestContext);
            }

            using ProofOfWorkChallenge challenge = ProofOfWorkChallenge.Deserialize(connection.FakeTcp.SentMessages[0]);
            Bytes32 nonce = challenge.Nonce;
            long solution = ProofOfWorkSolver.SolveChallenge(nonce.AsSpan(), challenge.Difficulty, challenge.TimestampTicks);

            // Load drops while the client is solving: the harder answer still satisfies the lower requirement.
            _ = policy.CurrentDifficulty.Returns((byte)0);

            ProofOfWorkProof proof = new();
            proof.Initialize(challenge.Nonce, challenge.Difficulty, challenge.TimestampTicks, challenge.Mac, solution);
            using (PacketContext<ProofOfWorkProof> proofContext = PacketContextFactory.Create(proof, connection))
            {
                ProofOfWorkHandlers.HandleAsync(proofContext);
            }

            connection.Disconnected.Should().BeFalse();
            connection.Level.Should().Be(PermissionLevel.POW_VERIFIED);
        }
        finally
        {
            s_policyField.SetValue(null, original);
        }
    }
}
