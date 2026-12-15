// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Build.Evaluation;

/// <summary>
///  A token read by <see cref="Scanner"/> from an MSBuild condition.
/// </summary>
/// <remarks>
///  <para>
///   Operators, punctuation, keywords, and the end of the input are shared static instances, such as <see cref="And"/>
///   and <see cref="EndOfInput"/>. Tokens whose text comes from the condition, such as property references, strings,
///   and numbers, are created with the factory methods, such as <see cref="Property(string)"/> and
///   <see cref="String(string)"/>.
///  </para>
/// </remarks>
internal sealed class Token
{
    /// <summary>
    ///  The <see cref="TokenKind.Comma"/> token, <c>,</c>.
    /// </summary>
    public static readonly Token Comma = new(TokenKind.Comma, ",");

    /// <summary>
    ///  The <see cref="TokenKind.LeftParenthesis"/> token, <c>(</c>.
    /// </summary>
    public static readonly Token LeftParenthesis = new(TokenKind.LeftParenthesis, "(");

    /// <summary>
    ///  The <see cref="TokenKind.RightParenthesis"/> token, <c>)</c>.
    /// </summary>
    public static readonly Token RightParenthesis = new(TokenKind.RightParenthesis, ")");

    /// <summary>
    ///  The <see cref="TokenKind.LessThan"/> token, <c>&lt;</c>.
    /// </summary>
    public static readonly Token LessThan = new(TokenKind.LessThan, "<");

    /// <summary>
    ///  The <see cref="TokenKind.GreaterThan"/> token, <c>&gt;</c>.
    /// </summary>
    public static readonly Token GreaterThan = new(TokenKind.GreaterThan, ">");

    /// <summary>
    ///  The <see cref="TokenKind.LessThanOrEqualTo"/> token, <c>&lt;=</c>.
    /// </summary>
    public static readonly Token LessThanOrEqualTo = new(TokenKind.LessThanOrEqualTo, "<=");

    /// <summary>
    ///  The <see cref="TokenKind.GreaterThanOrEqualTo"/> token, <c>&gt;=</c>.
    /// </summary>
    public static readonly Token GreaterThanOrEqualTo = new(TokenKind.GreaterThanOrEqualTo, ">=");

    /// <summary>
    ///  The <see cref="TokenKind.And"/> token. Its text is always <c>and</c>, whatever the case in the condition.
    /// </summary>
    public static readonly Token And = new(TokenKind.And, "and");

    /// <summary>
    ///  The <see cref="TokenKind.Or"/> token. Its text is always <c>or</c>, whatever the case in the condition.
    /// </summary>
    public static readonly Token Or = new(TokenKind.Or, "or");

    /// <summary>
    ///  The <see cref="TokenKind.EqualTo"/> token, <c>==</c>.
    /// </summary>
    public static readonly Token EqualTo = new(TokenKind.EqualTo, "==");

    /// <summary>
    ///  The <see cref="TokenKind.NotEqualTo"/> token, <c>!=</c>.
    /// </summary>
    public static readonly Token NotEqualTo = new(TokenKind.NotEqualTo, "!=");

    /// <summary>
    ///  The <see cref="TokenKind.Not"/> token, <c>!</c>.
    /// </summary>
    public static readonly Token Not = new(TokenKind.Not, "!");

    /// <summary>
    ///  The <see cref="TokenKind.EndOfInput"/> token, which marks the end of the condition. Its text is empty.
    /// </summary>
    public static readonly Token EndOfInput = new(TokenKind.EndOfInput, string.Empty);

    /// <summary>
    ///  Creates a <see cref="TokenKind.Property"/> token, such as <c>$(Configuration)</c>.
    /// </summary>
    /// <param name="text">The text of the property reference.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.Property"/> token.
    /// </returns>
    public static Token Property(string text)
        => new(TokenKind.Property, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.ItemList"/> token, such as <c>@(Compile)</c>.
    /// </summary>
    /// <param name="text">The text of the item list reference.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.ItemList"/> token.
    /// </returns>
    public static Token ItemList(string text)
        => new(TokenKind.ItemList, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.ItemMetadata"/> token, such as <c>%(Compile.Identity)</c>.
    /// </summary>
    /// <param name="text">The text of the item metadata reference.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.ItemMetadata"/> token.
    /// </returns>
    public static Token ItemMetadata(string text)
        => new(TokenKind.ItemMetadata, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.Function"/> token, such as <c>Exists</c> in <c>Exists('a.txt')</c>.
    /// </summary>
    /// <param name="text">The function name.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.Function"/> token.
    /// </returns>
    public static Token Function(string text)
        => new(TokenKind.Function, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.Numeric"/> token, such as <c>1.5</c> or <c>0x1F</c>.
    /// </summary>
    /// <param name="text">The text of the number.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.Numeric"/> token.
    /// </returns>
    public static Token Numeric(string text)
        => new(TokenKind.Numeric, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.String"/> token, such as <c>'Debug'</c> or <c>true</c>.
    /// </summary>
    /// <param name="text">The text of the string, without quotes.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.String"/> token.
    /// </returns>
    public static Token String(string text)
        => new(TokenKind.String, text);

    /// <summary>
    ///  Creates a <see cref="TokenKind.ExpandableString"/> token, such as <c>'$(Configuration)|$(Platform)'</c>.
    /// </summary>
    /// <param name="text">The text of the string, without quotes.</param>
    /// <returns>
    ///  A new <see cref="TokenKind.ExpandableString"/> token.
    /// </returns>
    public static Token ExpandableString(string text)
        => new(TokenKind.ExpandableString, text);

    /// <summary>
    ///  Gets the kind of this token.
    /// </summary>
    public TokenKind Kind { get; }

    /// <summary>
    ///  Gets the text of this token.
    /// </summary>
    public string Text { get; }

    private Token(TokenKind kind, string text)
    {
        Assumed.NotNull(text);

        Kind = kind;
        Text = text;
    }

    /// <summary>
    ///  Determines whether this token is of the given kind.
    /// </summary>
    /// <param name="kind">The kind to check for.</param>
    /// <returns>
    ///  <see langword="true"/> if this token's <see cref="Kind"/> is <paramref name="kind"/>; otherwise,
    ///  <see langword="false"/>.
    /// </returns>
    public bool IsKind(TokenKind kind)
        => Kind == kind;
}
