// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Build.Evaluation;

/// <summary>
///  The kinds of tokens in the condition grammar.
/// </summary>
internal enum TokenKind
{
    /// <summary>
    ///  No token. This is the default value.
    /// </summary>
    None = 0,

    /// <summary>
    ///  A comma, <c>,</c>, which separates function arguments.
    /// </summary>
    Comma,

    /// <summary>
    ///  A left parenthesis, <c>(</c>.
    /// </summary>
    LeftParenthesis,

    /// <summary>
    ///  A right parenthesis, <c>)</c>.
    /// </summary>
    RightParenthesis,

    /// <summary>
    ///  The less-than operator, <c>&lt;</c>.
    /// </summary>
    LessThan,

    /// <summary>
    ///  The greater-than operator, <c>&gt;</c>.
    /// </summary>
    GreaterThan,

    /// <summary>
    ///  The less-than-or-equal-to operator, <c>&lt;=</c>.
    /// </summary>
    LessThanOrEqualTo,

    /// <summary>
    ///  The greater-than-or-equal-to operator, <c>&gt;=</c>.
    /// </summary>
    GreaterThanOrEqualTo,

    /// <summary>
    ///  The <c>and</c> keyword, matched without regard to case.
    /// </summary>
    And,

    /// <summary>
    ///  The <c>or</c> keyword, matched without regard to case.
    /// </summary>
    Or,

    /// <summary>
    ///  The equality operator, <c>==</c>.
    /// </summary>
    EqualTo,

    /// <summary>
    ///  The inequality operator, <c>!=</c>.
    /// </summary>
    NotEqualTo,

    /// <summary>
    ///  The logical not operator, <c>!</c>.
    /// </summary>
    Not,

    /// <summary>
    ///  A property reference, such as <c>$(Configuration)</c>.
    /// </summary>
    Property,

    /// <summary>
    ///  A string that doesn't need expansion: a quoted string, such as <c>'Debug'</c>, or an unquoted simple string,
    ///  such as <c>true</c>.
    /// </summary>
    String,

    /// <summary>
    ///  A quoted string that may need expansion, such as <c>'$(Configuration)|$(Platform)'</c>. It contains a property
    ///  reference (<c>$(</c>), an item list reference (<c>@(</c>), or a <c>%</c>, which may start an escape sequence
    ///  such as <c>%3B</c> or an item metadata reference.
    /// </summary>
    ExpandableString,

    /// <summary>
    ///  A decimal or hex number, such as <c>1.5</c> or <c>0x1F</c>.
    /// </summary>
    Numeric,

    /// <summary>
    ///  An item list reference, such as <c>@(Compile)</c>.
    /// </summary>
    ItemList,

    /// <summary>
    ///  An item metadata reference, such as <c>%(Identity)</c> or <c>%(Compile.Identity)</c>.
    /// </summary>
    ItemMetadata,

    /// <summary>
    ///  A function name followed by <c>(</c>, such as <c>Exists</c> in <c>Exists('a.txt')</c>.
    /// </summary>
    Function,

    /// <summary>
    ///  The end of the condition text.
    /// </summary>
    EndOfInput,
}
