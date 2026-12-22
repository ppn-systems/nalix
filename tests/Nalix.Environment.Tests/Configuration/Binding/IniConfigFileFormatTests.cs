// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Environment.Tests.Configuration.Binding;

/// <summary>
/// Pins the exact bytes <see cref="IniConfig"/> writes and what it reads back from hand-written files.
/// </summary>
public sealed class IniConfigFileFormatTests : IDisposable
{
    private static readonly string s_separator = "; " + new string('-', 78);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "nalix-ini-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_directory, "nested", "settings.ini");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Flush_WhenFileIsNew_WritesExactBytes()
    {
        using (IniConfig config = new(this.FilePath))
        {
            config.WriteComment("Alpha", null, "Alpha settings\n  second line  \n\nlast line");
            config.WriteComment("Alpha", "Port", "Listening port\nmust be free");
            config.WriteValue("Alpha", "Port", 8080);
            config.WriteValue("Alpha", "LongestKeyName", "a\r\nb");
            config.WriteValue("Alpha", "Padded", " x ");
            config.WriteValue("Alpha", "Quoted", "\"q\"");
            config.WriteValue("Alpha", "Empty", "");
            config.WriteComment("Ns:Beta", null, "first\nsecond");
            config.WriteValue("Ns:Beta", "Flag", true);
            config.WriteValue("Ns:Beta", "When", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            config.WriteValue("Ns:Beta", "Money", 12.50m);
            config.WriteValue("Ns:Beta", "Ratio", 0.1d);
            config.WriteValue("Ns:Beta", "Single", 1.5f);
            config.WriteValue("Ns:Beta", "Span", TimeSpan.FromSeconds(90));
            config.WriteValue("Ns:Beta", "Mode", FileMode.Open);
            config.Flush();
        }

        this.AssertFileBytes(
            s_separator,
            "; Alpha settings",
            "; second line",
            "; ",
            "; last line",
            s_separator,
            "[Alpha]",
            "; Port: Listening port",
            "; must be free",
            "Port           = 8080",
            "LongestKeyName = a b",
            "Padded         = \" x \"",
            "Quoted         = \"\"q\"\"",
            "Empty          = ",
            "",
            s_separator,
            "; Beta: first",
            "; second",
            s_separator,
            "[Ns:Beta]",
            "Flag   = True",
            "When   = 2026-01-02T03:04:05.0000000Z",
            "Money  = 12.50",
            "Ratio  = 0.1",
            "Single = 1.5",
            "Span   = 00:01:30",
            "Mode   = Open");
    }

    [Fact]
    public void Flush_AfterReadingHandWrittenFile_WritesExactBytes()
    {
        this.WriteLines(
            "Global=1",
            "; dropped by the blank line",
            "",
            s_separator,
            ";section text",
            "; more",
            s_separator,
            "  [ Main ]  ",
            "; Key: about key",
            "Key=a = b",
            "not a pair",
            "= no key",
            ";plain",
            "Other = \" padded \"",
            "[Tail]",
            "[Main]",
            "Late=x");

        using (IniConfig config = new(this.FilePath))
        {
            config.WriteValue("Tail", "New", 1L);
            config.Flush();
        }

        this.AssertFileBytes(
            "Global = 1",
            s_separator,
            "; section text",
            "; more",
            s_separator,
            "[Main]",
            "; Key: about key",
            "Key   = a = b",
            "; Other: plain",
            "Other = \" padded \"",
            "Late  = x",
            "",
            "[Tail]",
            "New = 1");
    }

    [Fact]
    public void Flush_WhenCalledTwiceOnSameInstance_KeepsBytesIdentical()
    {
        using IniConfig config = new(this.FilePath);
        config.WriteComment("S", "Key", "text");
        config.WriteValue("S", "Key", 1);
        config.Flush();
        config.WriteValue("S", "Key", 2);
        config.Flush();
        config.WriteValue("S", "Key", 1);
        config.Flush();

        this.AssertFileBytes("[S]", "; Key: text", "Key = 1");
        Assert.Equal([this.FilePath], Directory.GetFiles(Path.GetDirectoryName(this.FilePath)!));
    }

    [Fact]
    public void Flush_WhenValueIsUnchanged_DoesNotTouchTheFile()
    {
        this.WriteLines("[S]", "Key=1");
        byte[] before = File.ReadAllBytes(this.FilePath);

        using IniConfig config = new(this.FilePath);
        config.WriteComment("S", "Key", "ignored because the key exists");
        config.WriteValue("S", "Key", 1);
        config.Flush();

        Assert.Equal(before, File.ReadAllBytes(this.FilePath));
    }

    [Fact]
    public void Ctor_WhenKeyIsDuplicated_ReportsKeySectionAndLine()
    {
        this.WriteLines("[S]", "; comment", "Key=1", "", "Key=2");

        IOException error = Assert.ThrowsAny<IOException>(() => new IniConfig(this.FilePath));

        Assert.Equal($"Error reading configuration file: {this.FilePath}", error.Message);
        InvalidDataException cause = Assert.IsType<InvalidDataException>(error.InnerException);
        Assert.Equal("Duplicate key 'Key' found in section 'S' at line 5.", cause.Message);
    }

    private void WriteLines(params string[] lines)
    {
        _ = Directory.CreateDirectory(Path.GetDirectoryName(this.FilePath)!);
        File.WriteAllText(this.FilePath, string.Join('\n', lines) + "\n");
    }

    private void AssertFileBytes(params string[] lines)
    {
        string newLine = System.Environment.NewLine;
        string expected = string.Join(newLine, lines) + newLine;
        byte[] actual = File.ReadAllBytes(this.FilePath);

        Assert.Equal("\uFEFF" + expected, Encoding.UTF8.GetString(actual));
        Assert.Equal([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(expected)], actual);
    }
}
