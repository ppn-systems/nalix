// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Codec.Security.Asymmetric;

namespace Nalix.Codec.Tests.Security.Asymmetric;

public sealed class FieldElementTests
{
    /// <summary>
    /// Inlined into <see cref="FieldElement.Invert"/>, these two make LLVM's AArch64 backend fail with "Cannot select",
    /// so a Mono AOT publish with LLVM for Android arm64 does not build. No test here can run that compiler.
    /// </summary>
    [Theory]
    [InlineData(nameof(FieldElement.Multiply))]
    [InlineData(nameof(FieldElement.Square))]
    public void FieldMultiplication_WhenCompiled_StaysOutOfLine(string name)
    {
        MethodInfo? method = typeof(FieldElement).GetMethod(name);

        Assert.NotNull(method);
        Assert.True(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.NoInlining));
        Assert.False(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveInlining));
    }
}
