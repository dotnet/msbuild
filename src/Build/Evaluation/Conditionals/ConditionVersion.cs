// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.Build.Evaluation;

/// <summary>
///  Represents a version used in condition comparisons without allocating a <see cref="Version"/> object.
/// </summary>
/// <remarks>
///  Versions have two to four nonnegative integer components. Unspecified build and revision components
///  are represented by <c>-1</c> and sort before specified components, matching <see cref="Version"/>.
/// </remarks>
internal readonly struct ConditionVersion : IComparable<ConditionVersion>, IEquatable<ConditionVersion>
{
    /// <summary>
    ///  The major version component.
    /// </summary>
    public readonly int Major;

    /// <summary>
    ///  The minor version component.
    /// </summary>
    public readonly int Minor;

    /// <summary>
    ///  The build component, or <c>-1</c> when unspecified.
    /// </summary>
    public readonly int Build;

    /// <summary>
    ///  The revision component, or <c>-1</c> when unspecified.
    /// </summary>
    public readonly int Revision;

    /// <summary>
    ///  Initializes a version from parsed components.
    /// </summary>
    /// <param name="major">The major component.</param>
    /// <param name="minor">The minor component.</param>
    /// <param name="build">The build component, or <c>-1</c> when unspecified.</param>
    /// <param name="revision">The revision component, or <c>-1</c> when unspecified.</param>
    private ConditionVersion(int major, int minor, int build, int revision)
    {
        Major = major;
        Minor = minor;
        Build = build;
        Revision = revision;
    }

    /// <summary>
    ///  Tries to parse a version without allocating component strings.
    /// </summary>
    /// <param name="value">The version text.</param>
    /// <param name="result">The parsed version, or the default value on failure.</param>
    /// <returns>
    ///  <see langword="true"/> if parsing succeeds; otherwise, <see langword="false"/>.
    /// </returns>
    /// <remarks>
    ///  Each component accepts invariant integer formatting, including surrounding ASCII whitespace,
    ///  a leading sign, and trailing NUL characters. A negative sign is accepted only for zero.
    /// </remarks>
    public static bool TryParse(string? value, out ConditionVersion result)
    {
        result = default;
        if (value is null)
        {
            return false;
        }

        // Component parsing leaves the separating dot unconsumed. A major component alone
        // is not a valid System.Version, so require a separator before parsing the minor.
        int index = 0;
        if (!TryParseComponent(value, ref index, out int major) || index == value.Length)
        {
            return false;
        }

        index++;
        if (!TryParseComponent(value, ref index, out int minor))
        {
            return false;
        }

        // Missing components sort before specified ones: 1.2 < 1.2.0 < 1.2.0.0.
        // Keep -1 rather than zero so that distinction survives parsing.
        int build = -1;
        int revision = -1;
        if (index < value.Length)
        {
            index++;
            if (!TryParseComponent(value, ref index, out build))
            {
                return false;
            }

            if (index < value.Length)
            {
                index++;
                // The fourth component must consume the remainder; another dot would introduce a fifth.
                if (!TryParseComponent(value, ref index, out revision) || index != value.Length)
                {
                    return false;
                }
            }
        }

        result = new ConditionVersion(major, minor, build, revision);
        return true;
    }

    public int CompareTo(ConditionVersion other)
        => Major != other.Major
            ? Major.CompareTo(other.Major)
            : Minor != other.Minor
                ? Minor.CompareTo(other.Minor)
                : Build != other.Build
                    ? Build.CompareTo(other.Build)
                    : Revision.CompareTo(other.Revision);

    public bool Equals(ConditionVersion other)
        => Major == other.Major && Minor == other.Minor && Build == other.Build && Revision == other.Revision;

    public override bool Equals(object? obj)
        => obj is ConditionVersion other && Equals(other);

    public override int GetHashCode()
        => (Major, Minor, Build, Revision).GetHashCode();

    public static bool operator ==(ConditionVersion left, ConditionVersion right)
        => left.Equals(right);

    public static bool operator !=(ConditionVersion left, ConditionVersion right)
        => !left.Equals(right);

    public static bool operator <(ConditionVersion left, ConditionVersion right)
        => left.CompareTo(right) < 0;

    public static bool operator <=(ConditionVersion left, ConditionVersion right)
        => left.CompareTo(right) <= 0;

    public static bool operator >(ConditionVersion left, ConditionVersion right)
        => left.CompareTo(right) > 0;

    public static bool operator >=(ConditionVersion left, ConditionVersion right)
        => left.CompareTo(right) >= 0;

    /// <summary>
    ///  Parses a nonnegative integer component, leaving <paramref name="index"/> at the next dot or end.
    /// </summary>
    /// <param name="value">The version text.</param>
    /// <param name="index">The component's starting position, advanced past the parsed component.</param>
    /// <param name="result">The parsed component.</param>
    /// <returns>
    ///  <see langword="true"/> if the component is valid; otherwise, <see langword="false"/>.
    /// </returns>
    private static bool TryParseComponent(string value, ref int index, out int result)
    {
        result = 0;
        // Version parses each component with NumberStyles.Integer, whose whitespace is ASCII-only.
        while (index < value.Length && IsIntegerWhiteSpace(value[index]))
        {
            index++;
        }

        bool negative = false;
        if (index < value.Length && value[index] is '+' or '-')
        {
            negative = value[index] == '-';
            index++;
        }

        int digitsStart = index;
        int component = 0;
        while (index < value.Length)
        {
            char character = value[index];
            if (!char.IsAsciiDigit(character))
            {
                break;
            }

            int digit = character - '0';
            // Check before multiplying so an oversized component fails without overflowing.
            if (component > int.MaxValue / 10 || (component == int.MaxValue / 10 && digit > int.MaxValue % 10))
            {
                return false;
            }

            component = (component * 10) + digit;
            index++;
        }

        // Whitespace or a sign alone is not a number. "-0" is valid because it parses to zero.
        if (index == digitsStart || (negative && component != 0))
        {
            return false;
        }

        while (index < value.Length && IsIntegerWhiteSpace(value[index]))
        {
            index++;
        }

        // Match int.TryParse's trailing-NUL allowance after any trailing whitespace.
        // A dot can still follow because Version parses components independently (for example, "1\0.2").
        while (index < value.Length && value[index] == '\0')
        {
            index++;
        }

        // Any other character belongs to this component and cannot be ignored as trailing trivia.
        if (index < value.Length && value[index] != '.')
        {
            return false;
        }

        result = component;
        return true;
    }

    /// <summary>
    ///  Determines whether a character is whitespace accepted by invariant integer parsing.
    /// </summary>
    /// <param name="value">The character to check.</param>
    /// <returns>
    ///  <see langword="true"/> for a space or a character from tab through carriage return; otherwise,
    ///  <see langword="false"/>.
    /// </returns>
    private static bool IsIntegerWhiteSpace(char value)
        => value == ' ' || char.IsBetween(value, '\t', '\r');
}
