// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// Reads the text of an INI value as <typeparamref name="T"/>.
/// </summary>
/// <typeparam name="T">The value type.</typeparam>
/// <param name="text">The text stored in the file; empty when the key is missing.</param>
/// <param name="value">The parsed value.</param>
/// <returns><see langword="true"/> when the text is a valid value.</returns>
internal delegate bool IniValueParser<T>(string text, out T value) where T : struct;

/// <summary>
/// Converts between INI text and typed values, always with invariant culture rules.
/// </summary>
internal static class IniValueConverter
{
    /// <summary>
    /// Formats a value for storage in the INI file.
    /// </summary>
    /// <param name="value">The value to format.</param>
    /// <returns>The text on one line.</returns>
    internal static string Format(object value)
    {
        if (value == null)
        {
            return string.Empty;
        }

        // ToByteArray numeric values with invariant culture for consistency.
        // Sanitize string to prevent INI injection via newlines (SEC-19).
        string result = value switch
        {
            float f => f.ToString("R", CultureInfo.InvariantCulture),
            double d => d.ToString("R", CultureInfo.InvariantCulture),
            decimal m => m.ToString("G", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),

            // Integers too: some cultures (he-IL, ar-SA, fa-IR, ...) put a direction mark before the minus sign,
            // which the invariant-culture readers below do not accept.
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };

        return result.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads <c>true</c>, <c>1</c>, <c>yes</c>, <c>false</c>, <c>0</c> or <c>no</c> in any case.
    /// </summary>
    internal static bool TryParseBool(string text, out bool value)
    {
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("1", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("0", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        // Any other word ("on", "enabled", a typo) stays unreadable, as documented, like an unreadable number. It used
        // to read as false, which silently turned off a setting whose default is true.
        return bool.TryParse(text, out value);
    }

    internal static bool TryParseDecimal(string text, out decimal value)
        => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseByte(string text, out byte value)
        => byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseSByte(string text, out sbyte value)
        => sbyte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseInt16(string text, out short value)
        => short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseUInt16(string text, out ushort value)
        => ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseInt32(string text, out int value)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseUInt32(string text, out uint value)
        => uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseInt64(string text, out long value)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseUInt64(string text, out ulong value)
        => ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseSingle(string text, out float value)
        => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseDouble(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    // RoundtripKind: WriteValue stores dates with the "O" format, so a UTC value is written with a trailing Z.
    // DateTimeStyles.None turned it into local time, and the value read back no longer equaled the one written.
    internal static bool TryParseDateTime(string text, out DateTime value)
        => DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);

    internal static bool TryParseTimeSpan(string text, out TimeSpan value)
        => TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out value);

    internal static bool TryParseGuid(string text, out Guid value) => Guid.TryParse(text, out value);

    /// <summary>
    /// Reads an enum member name in any case, or a number of the enum's underlying type.
    /// </summary>
    /// <typeparam name="TEnum">The enum type.</typeparam>
    internal static bool TryParseEnum<TEnum>(string text, out TEnum value) where TEnum : struct, Enum
    {
        if (string.IsNullOrEmpty(text))
        {
            value = default;
            return false;
        }

        // Try parse name (case-insensitive)
        if (Enum.TryParse(text, true, out value))
        {
            return true;
        }

        // Try parse numeric value (handles all underlying types)
        try
        {
            object numeric = Convert.ChangeType(text,
                Enum.GetUnderlyingType(typeof(TEnum)),
                CultureInfo.InvariantCulture);

            value = (TEnum)Enum.ToObject(typeof(TEnum), numeric);
            return true;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            value = default;
            return false;
        }
    }
}
