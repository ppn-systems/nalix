// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Random;

namespace Nalix.Environment.Tests.Random;

public sealed class CsprngTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(-128)]
    [InlineData(Csprng.MaxByteArrayLength + 1)]
    [InlineData(int.MaxValue)]
    public void GetBytes_WhenLengthIsOutOfRange_ThrowsArgumentOutOfRangeException(int length)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Csprng.GetBytes(length));
    }

    [Fact]
    public void GetBytes_WhenLengthIsZero_ReturnsEmptyArray()
    {
        byte[] bytes = Csprng.GetBytes(0);

        Assert.Empty(bytes);
    }

    [Fact]
    public void CreateNonce_WithDefaultLength_ReturnsTwelveBytes()
    {
        byte[] nonce = Csprng.CreateNonce();

        Assert.Equal(12, nonce.Length);
    }

    [Fact]
    public void CreateNonce_WithCustomLength_ReturnsRequestedLength()
    {
        byte[] nonce = Csprng.CreateNonce(24);

        Assert.Equal(24, nonce.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Csprng.MaxByteArrayLength + 1)]
    [InlineData(int.MaxValue)]
    public void CreateNonce_WhenLengthIsOutOfRange_ThrowsArgumentOutOfRangeException(int length)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Csprng.CreateNonce(length));
    }

    [Fact]
    public void NextBytes_WhenBufferIsNull_ThrowsArgumentNullException()
    {
        byte[]? buffer = null;

        Assert.Throws<ArgumentNullException>(() => Csprng.NextBytes(buffer!));
    }

    [Fact]
    public void GetInt32_WhenRangeIsInvalid_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Csprng.GetInt32(10, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => Csprng.GetInt32(10, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => Csprng.GetInt32(0));
    }

    [Fact]
    public void GetInt32_WhenRangeIsValid_ReturnsValuesInsideBounds()
    {
        const int min = -50;
        const int max = 75;

        for (int i = 0; i < 256; i++)
        {
            int value = Csprng.GetInt32(min, max);
            Assert.InRange(value, min, max - 1);
        }
    }

    [Fact]
    public void NextDouble_Always_ReturnsValueInHalfOpenUnitInterval()
    {
        for (int i = 0; i < 128; i++)
        {
            double value = Csprng.NextDouble();
            Assert.InRange(value, 0.0, 0.9999999999999999);
        }
    }

    [Fact]
    public void Fill_WhenSpanIsEmpty_DoesNotThrow()
    {
        Span<byte> empty = [];

        Csprng.Fill(empty);
    }

    [Fact]
    public void TypeInitializer_WhenOsCsprngFails_ThrowsCipherExceptionWrappingTheFailure()
    {
        // The failure is injected into a private copy of the assembly, loaded in its own context, so the
        // process-wide Csprng that other tests use is never touched.
        AssemblyLoadContext context = new(nameof(TypeInitializer_WhenOsCsprngFails_ThrowsCipherExceptionWrappingTheFailure), isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromAssemblyPath(typeof(Csprng).Assembly.Location);

            FieldInfo dispatcher = assembly.GetType("Nalix.Environment.Random.OsCsprng", throwOnError: true)!
                .GetField("s_f", BindingFlags.NonPublic | BindingFlags.Static)!;
            dispatcher.SetValue(null, new Action<Span<byte>>(static _ => throw new IOException("simulated OS CSPRNG failure")));

            Type csprng = assembly.GetType("Nalix.Environment.Random.Csprng", throwOnError: true)!;
            TypeInitializationException ex = Assert.Throws<TypeInitializationException>(
                () => RuntimeHelpers.RunClassConstructor(csprng.TypeHandle));

            CipherException cipher = Assert.IsType<CipherException>(ex.InnerException);
            _ = Assert.IsType<IOException>(cipher.InnerException);
        }
        finally
        {
            context.Unload();
        }
    }
}
