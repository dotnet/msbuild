// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Build.Evaluation;

internal static class ResourceNames
{
    /// <summary>
    ///  MSB4190: The reference to the built-in metadata "{2}" at position {1} is not allowed in this condition "{0}".
    /// </summary>
    public const string BuiltInMetadataNotAllowedInThisConditional = nameof(BuiltInMetadataNotAllowedInThisConditional);

    /// <summary>
    ///  MSB4130: The condition "{0}" may have been evaluated incorrectly in an earlier version
    ///  of MSBuild. Please verify that the order of the AND and OR clauses is written as intended.
    ///  To avoid this warning, add parentheses to make the evaluation order explicit.
    /// </summary>
    public const string ConditionMaybeEvaluatedIncorrectly = nameof(ConditionMaybeEvaluatedIncorrectly);

    /// <summary>
    ///  MSB4191: The reference to custom metadata "{2}" at position {1} is not allowed in this condition "{0}".
    /// </summary>
    public const string CustomMetadataNotAllowedInThisConditional = nameof(CustomMetadataNotAllowedInThisConditional);

    /// <summary>
    ///  end of input
    /// </summary>
    public const string EndOfInputTokenName = nameof(EndOfInputTokenName);

    /// <summary>
    ///  MSB4105: Found an unexpected character '{2}' at position {1} in condition "{0}". Did you intend to use "=="?
    /// </summary>
    public const string IllFormedEqualsInCondition = nameof(IllFormedEqualsInCondition);

    /// <summary>
    ///  MSB4106: Expected an item list at position {1} in condition "{0}". Did you forget the closing parenthesis?
    /// </summary>
    public const string IllFormedItemListCloseParenthesisInCondition = nameof(IllFormedItemListCloseParenthesisInCondition);

    /// <summary>
    ///  MSB4107: Expected an item list at position {1} in condition "{0}". Did you forget the opening parenthesis
    ///  after the '@'? To use a literal '@', put the value in single quotes. If the '@' is followed by '(',
    ///  escape it as '%40'.
    /// </summary>
    public const string IllFormedItemListOpenParenthesisInCondition = nameof(IllFormedItemListOpenParenthesisInCondition);

    /// <summary>
    ///  MSB4108: Expected an item list at position {1} in condition "{0}". Did you forget to close a quote inside the item list expression?
    /// </summary>
    public const string IllFormedItemListQuoteInCondition = nameof(IllFormedItemListQuoteInCondition);

    /// <summary>
    ///  MSB4291: Expected an item metadata reference at position {1} in condition "{0}". Did you forget the closing parenthesis?
    /// </summary>
    public const string IllFormedItemMetadataCloseParenthesisInCondition = nameof(IllFormedItemMetadataCloseParenthesisInCondition);

    /// <summary>
    ///  MSB4292: Expected an item metadata reference at position {1} in condition "{0}". Did you forget the opening
    ///  parenthesis after the '%'? To use a literal '%', put the value in single quotes. If the '%' is followed by '(',
    ///  escape it as '%25'.
    /// </summary>
    public const string IllFormedItemMetadataOpenParenthesisInCondition = nameof(IllFormedItemMetadataOpenParenthesisInCondition);

    /// <summary>
    ///  MSB4293: Unexpected space in an item metadata reference at position "{1}" of condition "{0}". Did you forget to remove a space?
    /// </summary>
    public const string IllFormedItemMetadataSpaceInCondition = nameof(IllFormedItemMetadataSpaceInCondition);

    /// <summary>
    ///  MSB4109: Expected a property at position {1} in condition "{0}". Did you forget the closing parenthesis?
    /// </summary>
    public const string IllFormedPropertyCloseParenthesisInCondition = nameof(IllFormedPropertyCloseParenthesisInCondition);

    /// <summary>
    ///  MSB4110: Expected a property at position {1} in condition "{0}". Did you forget the opening parenthesis
    ///  after the '$'? To use a literal '$', put the value in single quotes. If the '$' is followed by '(',
    ///  escape it as '%24'.
    /// </summary>
    public const string IllFormedPropertyOpenParenthesisInCondition = nameof(IllFormedPropertyOpenParenthesisInCondition);

    /// <summary>
    ///  MSB4259: Unexpected space at position "{1}" of condition "{0}". Did you forget to remove a space?
    /// </summary>
    public const string IllFormedPropertySpaceInCondition = nameof(IllFormedPropertySpaceInCondition);

    /// <summary>
    ///  MSB4101: Expected a closing quote after position {1} in condition "{0}".
    /// </summary>
    public const string IllFormedQuotedStringInCondition = nameof(IllFormedQuotedStringInCondition);

    /// <summary>
    ///  MSB4099: A reference to an item list at position {1} is not allowed in this condition "{0}".
    /// </summary>
    public const string ItemListNotAllowedInThisConditional = nameof(ItemListNotAllowedInThisConditional);

    /// <summary>
    ///  MSB4090: Found an unexpected character '{2}' at position {1} in condition "{0}".
    /// </summary>
    public const string UnexpectedCharacterInCondition = nameof(UnexpectedCharacterInCondition);

    /// <summary>
    ///  MSB4294: An escape sequence at position {1} in condition "{0}" is not allowed outside a quoted string.
    ///  Enclose the value in single quotes.
    /// </summary>
    public const string UnquotedEscapeSequenceInCondition = nameof(UnquotedEscapeSequenceInCondition);

    /// <summary>
    ///  MSB4092: An unexpected token "{1}" was found at character position {2} in condition "{0}".
    /// </summary>
    public const string UnexpectedTokenInCondition = nameof(UnexpectedTokenInCondition);
}
