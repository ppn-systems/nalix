// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Environment.Tests.Configuration.Binding;

public sealed class IniConfigTests : IDisposable
{
    private readonly string _path;

    public IniConfigTests()
    {
        _path = Path.GetTempFileName();
        File.WriteAllText(_path, "[Section]\n; Comment\nKey=Value\n");
    }

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    [Fact]
    public void FilePath_WhenConstructedWithRelativePath_IsAbsolute()
    {
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), _path);

        using IniConfig config = new IniConfig(relative);

        Assert.True(Path.IsPathRooted(config.FilePath));
        Assert.Equal(Path.GetFullPath(_path), config.FilePath);
    }

    [Fact]
    public void Reload_WhenCalledRepeatedly_DoesNotAccumulateComments()
    {
        using IniConfig config = new IniConfig(_path);

        // Use reflection to check private _comments dictionary size
        System.Reflection.FieldInfo commentsField = typeof(IniConfig).GetField("_comments", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Dictionary<string, string> comments = (Dictionary<string, string>) commentsField.GetValue(config)!;

        Assert.Single(comments); // Initially has 1 comment

        // Reload multiple times
        for (int i = 0; i < 10; i++)
        {
            config.Reload();
        }

        // Should still be 1, not 11 or more
        Assert.Single(comments);
    }

    [Fact]
    public void WriteComment_WhenFileReopenedRepeatedly_DoesNotDuplicateComment()
    {
        // Start from a file that has the section but no key/comment yet.
        File.WriteAllText(_path, "[Section]\n");

        // Repeated open/write/flush cycles should not duplicate or "grow" the property comment.
        for (int i = 0; i < 5; i++)
        {
            using IniConfig config = new(_path);
            config.WriteComment("Section", "Key", "description");
            config.WriteValue("Section", "Key", $"Value{i}");
            config.Flush();
        }

        string content = File.ReadAllText(_path).Replace("\r\n", "\n");
        int occurrences = System.Text.RegularExpressions.Regex.Matches(
            content,
            @"^; Key: description$",
            System.Text.RegularExpressions.RegexOptions.Multiline).Count;

        Assert.Equal(1, occurrences);
    }

    [Theory]
    [InlineData("he-IL")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void GetInt32_WhenCultureMarksMinusSign_ParsesInvariantNegativeValue(string cultureName)
    {
        File.WriteAllText(_path, "[Section]\nKey=-5\n");
        System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(cultureName);

            using IniConfig config = new(_path);

            Assert.Equal(-5, config.GetInt32("Section", "Key"));
            Assert.Equal(-5L, config.GetInt64("Section", "Key"));
            Assert.Equal((short)-5, config.GetInt16("Section", "Key"));
            Assert.Equal((sbyte)-5, config.GetSByte("Section", "Key"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void WriteValue_WhenCultureMarksMinusSign_WritesInvariantNegativeValue()
    {
        File.WriteAllText(_path, "[Section]\n");
        System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("he-IL");

            using (IniConfig config = new(_path))
            {
                config.WriteValue("Section", "Key", -5);
                config.Flush();
            }

            Assert.Contains("Key = -5", File.ReadAllText(_path), StringComparison.Ordinal);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void GetDateTime_AfterWritingUtcValue_ReadsBackSameUtcValue()
    {
        DateTime written = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        using (IniConfig config = new(_path))
        {
            config.WriteValue("Section", "Expires", written);
            config.Flush();
        }

        using IniConfig reread = new(_path);
        DateTime? read = reread.GetDateTime("Section", "Expires");

        Assert.Equal(written, read);
        Assert.Equal(DateTimeKind.Utc, read!.Value.Kind);
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("on")]
    [InlineData("ture")]
    public void GetBool_WhenValueIsNotRecognized_ReturnsNull(string value)
    {
        File.WriteAllText(_path, $"[Section]\nFlag = {value}\n");

        using IniConfig config = new(_path);

        Assert.Null(config.GetBool("Section", "Flag"));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("Yes", true)]
    [InlineData("1", true)]
    [InlineData("FALSE", false)]
    [InlineData("no", false)]
    [InlineData("0", false)]
    public void GetBool_WhenValueIsRecognized_ReturnsIt(string value, bool expected)
    {
        File.WriteAllText(_path, $"[Section]\nFlag = {value}\n");

        using IniConfig config = new(_path);

        Assert.Equal(expected, config.GetBool("Section", "Flag"));
    }

    [Theory]
    [InlineData("Empty =")]
    [InlineData("Empty=")]
    public void Flush_WhenFileHasKeyWithEmptyValue_KeepsTheKey(string emptyLine)
    {
        File.WriteAllText(_path, $"[Section]\n{emptyLine}\nKey = Value\n");

        using (IniConfig config = new(_path))
        {
            config.WriteValue("Section", "Other", "1");
            config.Flush();
        }

        string content = File.ReadAllText(_path).Replace("\r\n", "\n");
        Assert.Matches(@"(?m)^Empty =\s*$", content);
    }

    [Fact]
    public void Load_WhenKeyWithEmptyValueHasComment_KeepsCommentOnThatKey()
    {
        File.WriteAllText(_path, "[Section]\n; about empty\nEmpty =\nKey = Value\n");

        using IniConfig config = new(_path);

        FieldInfo commentsField = typeof(IniConfig).GetField("_comments", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Dictionary<string, string> comments = (Dictionary<string, string>)commentsField.GetValue(config)!;

        KeyValuePair<string, string> comment = Assert.Single(comments);
        Assert.Equal("Section:Empty", comment.Key);
    }

    [Fact]
    public void Load_WhenKeyWithEmptyValueIsDuplicated_Throws()
    {
        File.WriteAllText(_path, "[Section]\nEmpty =\nEmpty = 1\n");

        _ = Assert.ThrowsAny<IOException>(() => new IniConfig(_path));
    }

    [Theory]
    [InlineData("  padded  ")]
    [InlineData(" leading")]
    [InlineData("trailing\t")]
    [InlineData("\"quoted\"")]
    [InlineData("\"")]
    [InlineData("\"\"")]
    [InlineData("plain value")]
    public void GetString_AfterWriteFlushAndReopen_ReturnsValueUnchanged(string value)
    {
        using (IniConfig writer = new(_path))
        {
            writer.WriteValue("Section", "Text", value);
            writer.Flush();
        }

        using IniConfig reader = new(_path);

        Assert.Equal(value, reader.GetString("Section", "Text"));
    }

    [Theory]
    [InlineData("Key = Value", "Value")]
    [InlineData("Key=Value", "Value")]
    [InlineData("Key =   spaced out   ", "spaced out")]
    [InlineData("Key = a \"quote\" inside", "a \"quote\" inside")]
    [InlineData("Key = \"", "\"")]
    public void GetString_WhenValueIsUnquoted_ReadsTrimmedValueAsBefore(string line, string expected)
    {
        File.WriteAllText(_path, $"[Section]\n{line}\n");

        using IniConfig config = new(_path);

        Assert.Equal(expected, config.GetString("Section", "Key"));
    }

    [Theory]
    [InlineData("Key = \"  padded  \"", "  padded  ")]
    [InlineData("Key = \"\"", "")]
    public void GetString_WhenValueIsWrappedInQuotes_ReturnsTextInsideQuotes(string line, string expected)
    {
        File.WriteAllText(_path, $"[Section]\n{line}\n");

        using IniConfig config = new(_path);

        Assert.Equal(expected, config.GetString("Section", "Key"));
    }

    [Fact]
    public void WriteValue_WhenValueNeedsNoQuotes_WritesItUnquoted()
    {
        using (IniConfig config = new(_path))
        {
            config.WriteValue("Section", "Key", "Other");
            config.Flush();
        }

        Assert.Contains("Key = Other", File.ReadAllText(_path), StringComparison.Ordinal);
    }

    [Fact]
    public void GetInt32_AfterFileEditedOnDisk_ReturnsNewValue()
    {
        File.WriteAllText(_path, "[Section]\nCount = 1\n");
        using IniConfig config = new(_path);
        Assert.Equal(1, config.GetInt32("Section", "Count"));

        File.WriteAllText(_path, "[Section]\nCount = 2\n");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(2, config.GetInt32("Section", "Count"));
    }

    [Fact]
    public void GetBool_AfterFileEditedOnDisk_ReturnsNewValue()
    {
        File.WriteAllText(_path, "[Section]\nFlag = true\n");
        using IniConfig config = new(_path);
        Assert.True(config.GetBool("Section", "Flag"));

        File.WriteAllText(_path, "[Section]\nFlag = false\n");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(1));

        Assert.False(config.GetBool("Section", "Flag"));
    }

    [Fact]
    public void GetString_AfterFileEditedWithDuplicateKey_KeepsLastGoodData()
    {
        File.WriteAllText(_path, "[A]\nX = 1\n[B]\nY = 2\n");
        using IniConfig config = new(_path);
        Assert.Equal("2", config.GetString("B", "Y"));

        // An edit that fails to parse part-way (duplicate key in [A]) must not wipe what was loaded before.
        File.WriteAllText(_path, "[A]\nX = 1\nX = 3\n[B]\nY = 2\n");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal("2", config.GetString("B", "Y"));
    }

    [Fact]
    public void Flush_AfterFileEditedWithDuplicateKey_DoesNotDropSectionsFromTheFile()
    {
        File.WriteAllText(_path, "[A]\nX = 1\n[B]\nY = 2\n");
        using IniConfig config = new(_path);
        Assert.Equal("2", config.GetString("B", "Y"));

        File.WriteAllText(_path, "[A]\nX = 1\nX = 3\n[B]\nY = 2\n");
        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddMinutes(1));

        config.WriteValue("C", "Z", 1);
        config.Flush();

        string written = File.ReadAllText(_path);
        Assert.Contains("[B]", written, StringComparison.Ordinal);
        Assert.Contains("Y", written, StringComparison.Ordinal);
    }
}
