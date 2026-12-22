// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Environment.Tests.Configuration.Binding;

/// <summary>
/// Pins which text each typed getter of <see cref="IniConfig"/> accepts, and how its cache behaves.
/// </summary>
public sealed class IniConfigTypedValueTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    public static TheoryData<string, string, object?> TypedValues => new()
    {
        { "char", "x", 'x' },
        { "char", "xy", null },
        { "char", "", null },
        { "bool", "yes", true },
        { "bool", "0", false },
        { "bool", "2", null },
        { "decimal", "1,234.50", 1234.50m },
        { "decimal", "1e3", null },
        { "byte", "255", (byte)255 },
        { "byte", "256", null },
        { "sbyte", "-128", (sbyte)-128 },
        { "sbyte", "128", null },
        { "int16", "-32768", short.MinValue },
        { "int16", "1.0", null },
        { "uint16", "65535", ushort.MaxValue },
        { "uint16", "-1", null },
        { "int32", "+7", 7 },
        { "int32", "1,000", null },
        { "int32", "0x10", null },
        { "uint32", "4294967295", uint.MaxValue },
        { "uint32", "4294967296", null },
        { "int64", "-9223372036854775808", long.MinValue },
        { "int64", "", null },
        { "uint64", "18446744073709551615", ulong.MaxValue },
        { "uint64", "-1", null },
        { "single", "1.5e2", 150f },
        { "single", "1,5", null },
        { "double", "-1.25E-2", -0.0125d },
        { "double", "1,000.5", null },
        { "datetime", "2026-01-02T03:04:05.0000000", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified) },
        { "datetime", "02/03/2026", new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Unspecified) },
        { "datetime", "31/12/2026", null },
        { "timespan", "1.02:03:04.5", new TimeSpan(1, 2, 3, 4, 500) },
        { "timespan", "soon", null },
        { "guid", "{8f14e45f-ceea-467f-a0e6-3a1b1c1d1e1f}", new Guid("8f14e45f-ceea-467f-a0e6-3a1b1c1d1e1f") },
        { "guid", "1", null },
        { "enum", "openORcreate", FileMode.OpenOrCreate },
        { "enum", "3", FileMode.Open },
        { "enum", "99", (FileMode)99 },
        { "enum", "nope", null },
        { "enum", "", null },
        { "enum", "99999999999", null }
    };

    [Theory]
    [MemberData(nameof(TypedValues))]
    public void Get_WhenCurrentCultureIsNotInvariant_ParsesWithInvariantRules(string type, string text, object? expected)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        File.WriteAllText(_path, $"[S]\nK={text}\n");

        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            using IniConfig config = new(_path);

            object? first = Read(config, type);
            object? cached = Read(config, type);

            Assert.Equal(expected, first);
            Assert.Equal(expected, cached);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("bool")]
    [InlineData("decimal")]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("int16")]
    [InlineData("uint16")]
    [InlineData("int32")]
    [InlineData("uint32")]
    [InlineData("int64")]
    [InlineData("uint64")]
    [InlineData("single")]
    [InlineData("double")]
    [InlineData("datetime")]
    [InlineData("timespan")]
    [InlineData("guid")]
    [InlineData("enum")]
    public void Get_WhenTextIsNullWordOrKeyIsMissing_ReturnsNull(string type)
    {
        File.WriteAllText(_path, "[S]\nK=NuLL\n");
        using IniConfig config = new(_path);

        object? word = Read(config, type);
        File.WriteAllText(_path, "[S]\nOther=1\n");
        config.Reload();
        object? missing = Read(config, type);

        Assert.Null(word);
        Assert.Null(missing);
    }

    [Fact]
    public void Get_WhenSameKeyIsReadAsSeveralTypes_KeepsOneCacheEntryPerType()
    {
        File.WriteAllText(_path, "[S]\nK=1\n");
        using IniConfig config = new(_path);

        Assert.Equal(1, config.GetInt32("S", "K"));
        Assert.Equal(1L, config.GetInt64("S", "K"));
        Assert.Equal((byte)1, config.GetByte("S", "K"));
        Assert.True(config.GetBool("S", "K"));
        Assert.Equal(1d, config.GetDouble("S", "K"));
        Assert.Equal(FileMode.CreateNew, config.GetEnum<FileMode>("S", "K"));
        Assert.Equal(FileAccess.Read, config.GetEnum<FileAccess>("S", "K"));

        config.WriteValue("S", "K", 2);

        Assert.Equal(2, config.GetInt32("S", "K"));
        Assert.Equal(2L, config.GetInt64("S", "K"));
        Assert.Equal((byte)2, config.GetByte("S", "K"));
        Assert.Null(config.GetBool("S", "K"));
        Assert.Equal(2d, config.GetDouble("S", "K"));
        Assert.Equal(FileMode.Create, config.GetEnum<FileMode>("S", "K"));
        Assert.Equal(FileAccess.Write, config.GetEnum<FileAccess>("S", "K"));
    }

    [Fact]
    public void GetInt32_WhenEnvironmentVariableChanges_ReturnsValueCachedFirst()
    {
        string section = "S" + Guid.NewGuid().ToString("N");
        string variable = $"NALIX_{section}_K".ToUpperInvariant();
        File.WriteAllText(_path, $"[{section}]\nK=1\n");
        using IniConfig config = new(_path);

        try
        {
            System.Environment.SetEnvironmentVariable(variable, "5");
            int? overridden = config.GetInt32(section, "K");
            System.Environment.SetEnvironmentVariable(variable, "6");
            int? cached = config.GetInt32(section, "K");

            Assert.Equal(5, overridden);
            Assert.Equal(5, cached);
            Assert.Equal("6", config.GetString(section, "K"));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(null, "K", "section")]
    [InlineData("S", null, "key")]
    [InlineData(" ", "K", "section")]
    [InlineData("S", " ", "key")]
    public void GetInt32_WhenSectionOrKeyIsMissing_ThrowsNamingTheArgument(string? section, string? key, string parameter)
    {
        using IniConfig config = new(_path);

        ArgumentException error = Assert.ThrowsAny<ArgumentException>(() => config.GetInt32(section!, key!));

        Assert.Equal(parameter, error.ParamName);
    }

    private static object? Read(IniConfig config, string type) => type switch
    {
        "char" => config.GetChar("S", "K"),
        "bool" => config.GetBool("S", "K"),
        "decimal" => config.GetDecimal("S", "K"),
        "byte" => config.GetByte("S", "K"),
        "sbyte" => config.GetSByte("S", "K"),
        "int16" => config.GetInt16("S", "K"),
        "uint16" => config.GetUInt16("S", "K"),
        "int32" => config.GetInt32("S", "K"),
        "uint32" => config.GetUInt32("S", "K"),
        "int64" => config.GetInt64("S", "K"),
        "uint64" => config.GetUInt64("S", "K"),
        "single" => config.GetSingle("S", "K"),
        "double" => config.GetDouble("S", "K"),
        "datetime" => config.GetDateTime("S", "K"),
        "timespan" => config.GetTimeSpan("S", "K"),
        "guid" => config.GetGuid("S", "K"),
        "enum" => config.GetEnum<FileMode>("S", "K"),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
    };
}
