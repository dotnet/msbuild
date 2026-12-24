// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using Microsoft.Build.Collections;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Shared.FileSystem;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.Evaluation;

/// <summary>
///  Tests condition expression parsing and evaluation.
/// </summary>
/// <param name="output">The test output helper.</param>
[Trait("Category", "conditions")]
public class ConditionExpression_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private static readonly string[] s_filesWithExistenceChecks = ["a", "c", "a;b", "a'b", ";", "'"];
    private static readonly string s_longZeros = new('0', 500);

    public static TheoryData<string, bool> BooleanExpressionTests { get; } =
    [
        // Logical operators, short-circuiting, and grouping
        ("true or (SHOULDNOTEVALTHIS)", true),
        ("false and SHOULDNOTEVALTHIS", false),
        ("(true and false) or true", true),
        ("false or true or false", true),
        ("false or false or false", false),
        ("true or true or false", true),
        ("false or true or !true or'1'", true),
        ("true or 1", true),
        ("(true) and (true)", true),
        ("(true) and (false)", false),
        ("on and off", false),
        ("false or !false", true),
        ("!(true and false)", true),
        ("false and !((true and false))", false),
        ("!(false)and!(false)", true),
        ("!!true", true),
        ("false or (false or (false or (false or (false or (true)))))", true),
        ("false or (false or (false or (false or (false or (false)))))", false),

        // Boolean properties and items
        ("($(a) or true)", true),
        ("$(a) or true", true),
        ("$(a) or $(b)", true),
        ("$(a) and true", false),
        ("!$(a)", true),
        ("!$(b)", false),
        ("!$(b)and true", false),
        ("$(b)", true),
        ("@(x)", true),

        // Boolean literal equality and compound conditions
        ("false==no", true),
        ("true==yes", true),
        ("true==!false", true),
        ("yes!=no", true),
        ("!true==false", true),
        ("(!(true))=='off'", true),
        ("(!(true))=='x'", false),
        ("false!=1", true),
        ("true==1", false),
        ("false==0", false),
        ("oops==false", false),
        ("oops==!false", false),
        ("$(a)==faLse", true),
        ("$(a)==oFF", true),
        ("$(a)==no", true),
        ("$(a)!=no", false),
        ("$(a)!=true", true),
        ("$(a)==$(a)", true),
        ("'$(a)'==(false)", true),
        ("('$(a)'==(false))", true),
        ("$(b)== True", true),
        ("$(b)==on", true),
        ("$(b)==yes", true),
        ("$(b)!=1", true),
        ("$(b)==1.1", false),
        ("('$(c)'==1 and (!false))", true),
        ("(1==1)and('a'=='a')", true),
        ("(true) and ($(a)==off)", true),
        ("(true) and ($(d)==xxx)", true),
        ("(false)     or($(d)==xxx)", true),
    ];

    public static TheoryData<string, bool> NumericExpressionTests { get; } =
    [
        // Integer, decimal, and hex equality
        ("0x1==1.0", true),
        ("0xa==10", true),
        ("0x11==17", true),
        ("0x01a==26", true),
        ("0xa==0x0A", true),
        ("'-$(c)'==-1", true),
        ("$(c)==1", true),
        ("$(c)==$(a)", false),
        ("'1'=='1'", true),
        ("'1'==1", true),
        ("1==a", false),
        ("1\n==1", true),
        ("1\t==\t\r\n1", true),
        ("1\n\t==1", true),
        ("123=='0123.0'", true),
        ("123==123", true),
        ("123==0123", true),
        ("123==0123.0", true),
        ("123!=0123.01", true),
        ("00==0", true),
        ("0==0.0", true),
        ("+4==4", true),
        ("44==+44.0 and -44==-44.0", true),
        ("-1==-1", true),
        ("'59264.59264' == '59264.59264'", true),
        ("'59264.59264' == '59264.59265'", false),

        // Numeric relational comparisons
        ("0<0.1", true),
        ("+4>-4", true),
        ("$(c)>0", true),
        ("@(w)>0", true),
        ("1<=@(w)", true),
        ("1>0", true),
        ("2<=2", true),
        ("2<=3", true),
        ("1>=1", true),
        ("1>=-1", true),
        ("-1  <  0", true),

        // Multi-dot and overflow values fall back to string equality
        ("12.23.34==12.23.34", true),
        ("3!=3.0.0", true),
        ("1.2.0==1.2", false),
        ("1.2.3.4.5.6.7==1.2.3.4.5.6.7", true),
        ($"1{s_longZeros}==1{s_longZeros}", true),
        ($"'1{s_longZeros}'=='1{s_longZeros}'", true),
        ($"1{s_longZeros}==2", false),
        ($"'1{s_longZeros}'=='2'", false),
        ($"'1{s_longZeros}'=='01{s_longZeros}'", false),

        // Escaped trailing NULs and NaN
        ("'0x1%00'=='1'", true),
        ("'0x1%00%00'=='1'", true),
        ("'1%00'=='1'", true),
        ("'1%00%00'=='1'", true),
        ("'0x%00'=='0'", false),
        ("'0x1%001'=='1'", false),
        ("'1%001'=='1'", false),
        ("'%001'=='1'", false),
        ("' NaN' < '0'", false),
#if NET
        ("'nan' < '0'", false),
#endif
    ];

    public static TheoryData<string, bool> StringAndExpansionExpressionTests { get; } =
    [
        // String and property equality
        ("$(and)=='and'", true),
        ("$(d)=='xxx'", true),
        ("$(d)=='XxX'", true),
        ("$(d)==$(e)", true),
        ("$(d)=='$(e)'", true),
        ("($(d)==$(e))", true),
        ("$(d)!=$(e)", false),
        ("!($(d)==$(e))", false),
        ("$(f)!=$(f)", false),
        ("'and'=='AND'", true),
        ("a_a==a_a", true),
        ("a_a=='a_a'", true),
        ("_a== _a", true),
        ("'%77'=='w'", true),
        ("'%zz'=='%zz'", true),

        // Item expansion and transforms
        ("@(y)==$(d)", true),
        ("'@(z)'=='xxx;yyy'", true),
        ("'$(e)1@(y)'=='xxx1xxx'", true),
        ("@(y -> '%(filename)')=='xxx'", true),
        ("@(z -> '%(filename).z', '$')=='xxx.z$yyy.z'", true),
        ("@(w -> '%(definingprojectname).barproj') == 'foo.barproj'", true),
        ("@(z -> '%(filename)', '!')=='xxx!yyy'", true),
        ("'xxx!yyy'==@(z -> '%(filename)', '!')", true),

        // Item metadata expansion
        ("%(culture)=='FRENCH'", true),
        ("%(culture) == 'english'", false),
        ("'%(culture) fries' == 'FRENCH FRIES' ", true),
        ("'%(culture) fries' == 'english fries' ", false),
        (@"'%(HintPath)' == ''", true),
        (@"%(HintPath) != 'c:\myassemblies\foo.dll'", true),
        (@"'%(HintPath)' == 'c:\myassemblies\foo.dll'", false),
        (@"%(HintPath) == 'c:\myassemblies\foo.dll'", false),
    ];

    public static TheoryData<string, bool> ExistsExpressionTests { get; } =
    [
        // Exists() true cases
        ("exists('a')", true),
        ("exists(a)", true),
        ("exists('a%3bb')", true), /* semicolon */
        ("exists('a%27b')", true), /* apostrophe */
        ("exists('a;c')", true), /* items */
        ("exists($(a_semi_c))", true),
        ("exists($(a_escapedsemi_b))", true),
        ("exists('$(a_escapedsemi_b)')", true),
        ("exists($(a_escapedapos_b))", true),
        ("exists('$(a_escapedapos_b)')", true),
        ("exists($(a_apos_b))", true),
        ("exists('$(a_apos_b)')", true),
        ("exists(@(v))", true),
        ("exists('@(v)')", true),
        ("exists('%3b')", true),
        ("exists('%27')", true),
        ("exists('@(v);@(nonexistent)')", true),

        // Exists() false cases
        ("exists('')", false),
        ("exists(' ')", false),
        ("exists($(nonexistent))", false), // DDB #141195
        ("exists('$(nonexistent)')", false), // DDB #141195
        ("exists(@(nonexistent))", false), // DDB #141195
        ("exists('@(nonexistent)')", false), // DDB #141195
        ("exists('\t')", false),
        ("exists('@(u)')", false),
        ("exists('$(foo_apos_foo)')", false),
        ("!exists('a')", false),
        ("!exists('a;c')", false),
        ("!exists('$(a_semi_c)')", false),
        ("exists('a;b;c')", false), // a and c exist but b does not
        ("exists('b;c;a')", false),
        ("exists('$(a_semi_c);b')", false),
        ("!!!exists(a)", false),
        ("exists('|||||')", false),
    ];

    public static TheoryData<string, bool> HasTrailingSlashExpressionTests { get; } =
    [
        (@"HASTRAILINGSLASH('foo\')", true),
        (@"!HasTrailingSlash('foo')", true),
        (@"HasTrailingSlash('foo/')", true),
        (@"HasTrailingSlash($(has_trailing_slash))", true),
        (@"hastrailingslash('foo')", false),
        (@"hastrailingslash('')", false),
        (@"HasTrailingSlash($(nonexistent))", false),
    ];

    public static TheoryData<string, bool> VersionComparisonTests { get; } =
    [
        // Standard 2-, 3-, and 4-component version comparisons
        ("0.8.0.0<8.0.0", true),
        ("1.1.2>1.0.1.2", true),
        ("1.2.3.4<1.10.0.0", true),
        ("1.2.10>1.2.2", true),
        ("1.2.3.10>1.2.3.2", true),
        ("1.3.5.8>1.3.6.8", false),
        ("0.8.0.0>=1.0", false),
        ("1.2.3<=1.2.3", true),
        ("1.2.3>=1.2.3", true),
        ("1.2.3<1.2.3", false),
        ("1.2.3>1.2.3", false),
        ("1.2.3.4<=1.2.3.4", true),
        ("1.2.3.4>=1.2.3.4", true),
        ("1.2.3.4<1.2.3.4", false),
        ("1.2.3.4>1.2.3.4", false),

        // Leading zeros, boundary values, whitespace, and property expansion
        ("01.02.03<=1.2.3", true),
        ("01.02.03>=1.2.3", true),
        ("2147483647.0.0>2147483646.9.9", true),
        ("' 1.2.3 ' < '1.2.4'", true),
        ("' +01 . +2 . -0 ' < '1.2.0.0'", true),
        ("'1%00.2%00.3%00' < '1.2.4'", true),
        ("'1.2.3' < '1.2.3.0'", true),
        ("'8.0.0' >= '8'", true),
        ("$(f)<1.9.6", true),
        ("$(f)>1.9.4", true),
        ("$(f)<1.9.5.0", true),

        // System.Version treats unspecified components as -1 (so 1.2 < 1.2.0 < 1.2.0.0)
        ("1.2.3<=1.2.3.0", true),
        ("1.2.3<1.2.3.0", true),
        ("1.2.3.0>1.2.3", true),
        ("1.2.3.0<=1.2.3", false),
        ("8.0.0<=8.0", false),
        ("8.0.0>8.0", true),
        ("8.0.0>=8.0", true),
        ("8.0<8.0.0", true),
        ("8.0>=8.0.0", false),

        // Two-part versions compare numerically when both sides parse as double, and as Version when one side has 3+ parts
        ("1.2>1.10", true),
        ("1.2.0<1.10.0", true),
        ("8.1>8.0.16.23", true),
        ("8.10>8.2.0", true),

        // Mixed numeric (non-Version) and Version comparisons
        ("8.0.0>=8", true),
        ("8.0.0>8", true),
        ("8.0.0<=8", false),
        ("8.0.0<8", false),
        ("8<=8.0.0", true),
        ("8<8.0.0", true),
        ("8>=8.0.0", false),
        ("8>8.0.0", false),
        ("6<=6.0.0.1", true),
        ("6<6.0.0.0", true),
        ("6.0.0.0>6", true),
        ("6.0.0.0<=6", false),
        ("6>=6.0.0.0", false),
        ("7>6.8.2", true),
        ("6.8.2<7", true),
        ("4<5.9.9135.4", true),
        ("5.9.9135.4>4", true),
        ("8.1.2<8", false),
        ("8>8.1.2", false),
        ("-1<0.0.0", true),
        ("0.0.0>-1", true),
        ("-1.5<0.0.0", true),
        (".5>0.0.0", true),
        (".5<1.0.0", true),
        ("0x8>7.9.9", true),
        ("0x8<8.0.0", true),
    ];

    public static TheoryData<string> InvalidSyntaxExpressionTests { get; } =
    [
        // Malformed property, item, metadata, and transform tokens
        "$",
        "$(",
        "$()",
        "@",
        "@(",
        "@()",
        "%",
        "%(",
        "%()",
        "@(x->'",
        "@(x->''",
        "@(x-",
        "@(x->'x','",
        "@(x->'x',''",
        "@(x->'x','')",
        "$(a==off",
        "@(a)@(x)!=1",
        "@(a) @(x)!=1",
        "$(d)$(e)=='xxxxxx'",
        "%00",
        "\n",
        "\t",

        // Malformed operators, numbers, quotes, and grouping
        "+-1==1",
        "1==-+1",
        "1==+0xa",
        "--1==1",
        "-($(c))==-1",
        "ab#==ab#",
        "#!=#",
        "1=1=1",
        "'a'=='a'=='a'",
        "1> =0",
        "or true",
        "1 and",
        "and",
        "or",
        "not",
        "not true",
        "()",
        "(a)",
        "!",
        "!and",
        "or=or",
        "1==",
        "1= =1",
        "=",
        "=='x'",
        "==",
        ">",
        "'true",
        "'false''",
        "'a'=='a",
        "('a'=='a'",
        "('a'=='a'))",
        "'a'=='a')",
        "true!=false==",
        "true!=false==true",
        "1==(2",
        "$(a)==x>1==2",
        "1<=1<=1",
        "true $(and) true",
        "$(and)==and",
        "!@#$%^&*",
        "true blah",
        "1.2.3==1,2,3",

        // Malformed function calls
        "exists",
        "exists(",
        "exists()",
        "exists( )",
        "exists(,)",
        "existsX",
        "nonexistentfunction('xyz')",
        "exists(@(v)x)",
        "exists(@(v)$(nonexistent))",
        "exists('@(v)$(a)')",
        "exists(|||||)",
        "HasTrailingSlash(a,'b')",
        "HasTrailingSlash(,,)",
    ];

    public static TheoryData<string> InvalidBooleanExpressionTests { get; } =
    [
        // Non-boolean operands in boolean contexts
        "!$(c)",
        "!'x'",
        "!'$(d)'",
        "!0",
        "!1",
        "0",
        "1",
        "!$(e)",
        "a==b or $(d)",
        "false or $()",
        "$(d) or true",
        "%(Culture) or true",
        "@(nonexistent) and true",
        "$(nonexistent) and true",
        "@(nonexistent)",
        "$(nonexistent)",
        "@(z) and true",
        "@() and true",
        "1 or true",
        "false or 1",
        "1 and true",
        "true and 1",
        "false or !1",
        "false or 'aa'",
    ];

    public static TheoryData<string> InvalidComparisonExpressionTests { get; } =
    [
        // Comparisons involving boolean sub-expressions
        "'a'==('a'=='a')",
        "'a'!=('a'=='a')",
        "('a'=='a')!=a",
        "('a'=='a')==a",

        // Relational comparisons on non-numeric operands
        "-1>x",
        "1 > 'x'",
        "x1<=1",
        "1<=x",
        "1>x",
        "x<x",
        "@(x)<x",
        "x>x",
        "x>=x",
        "x<=x",
        "x>1",
        "x>=1",
        "1>=x",
        "@(y)<=1",
        "1<=@(z)",
        "1>$(d)",
        "$(c)@(y)>1",
        "'$(c)@(y)'>1",
        "$(d)>=1",
        "1>=$(b)",
        "'a'>'a'",
        "$(a)>0",
    ];

    public static TheoryData<string> InvalidVersionComparisonTests { get; } =
    [
        // Too many components
        "'1.2.3.4.5' < '1.2.3.4.6'",

        // Prefixes and SemVer suffixes rejected by System.Version (unlike SimpleVersion)
        "'v1.2.3' < '2.0.0'",
        "'V1.2.3' < '2.0.0'",
        "'1.2.3-preview' < '1.2.4'",
        "'1.2.3+meta' < '1.2.4'",

        // Empty or malformed components
        "'1.2.' < '1.3.0'",
        "'1..2' < '1.3.0'",
        "'.1.2' < '1.3.0'",
        "'1.2.a' < '1.2.3'",

        // Negative and overflow components
        "'-1.2.3' < '1.0.0'",
        "'1.-2.3' < '1.0.0'",
        "'2147483648.0.0' > '1.0.0'",

        // Valid version compared against non-numeric/non-version
        "'1.2.3' < 'notaversion'",
        "'notaversion' < '1.2.3'",
    ];

    /// <summary>
    ///  Verifies that boolean and logical conditional expressions evaluate to <paramref name="expected"/>.
    /// </summary>
    /// <param name="expression">The condition expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(BooleanExpressionTests))]
    public void BooleanExpressions(string expression, bool expected)
        => Evaluate(expression).ShouldBe(expected, $"expected {expected} from '{expression}'");

    /// <summary>
    ///  Verifies that numeric equality and comparison expressions evaluate to <paramref name="expected"/>.
    /// </summary>
    /// <param name="expression">The condition expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(NumericExpressionTests))]
    public void NumericExpressions(string expression, bool expected)
        => Evaluate(expression).ShouldBe(expected, $"expected {expected} from '{expression}'");

    /// <summary>
    ///  Verifies that string, property, item, and metadata expressions evaluate to <paramref name="expected"/>.
    /// </summary>
    /// <param name="expression">The condition expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(StringAndExpansionExpressionTests))]
    public void StringAndExpansionExpressions(string expression, bool expected)
        => Evaluate(expression).ShouldBe(expected, $"expected {expected} from '{expression}'");

    /// <summary>
    ///  Verifies that <c>Exists</c> expressions evaluate to <paramref name="expected"/> using temporary files.
    /// </summary>
    /// <param name="expression">The condition expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(ExistsExpressionTests))]
    public void ExistsExpressions(string expression, bool expected)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        TransientTestFolder folder = env.CreateFolder(createFolder: true);
        foreach (string file in s_filesWithExistenceChecks)
        {
            _ = folder.CreateFile(file);
        }

        Evaluate(expression, folder.Path).ShouldBe(expected, $"expected {expected} from '{expression}'");
    }

    /// <summary>
    ///  Verifies that <c>HasTrailingSlash</c> expressions evaluate to <paramref name="expected"/>.
    /// </summary>
    /// <param name="expression">The condition expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(HasTrailingSlashExpressionTests))]
    public void HasTrailingSlashExpressions(string expression, bool expected)
        => Evaluate(expression).ShouldBe(expected, $"expected {expected} from '{expression}'");

    /// <summary>
    ///  Verifies that syntactically invalid conditional expressions throw
    ///  <see cref="InvalidProjectFileException"/>.
    /// </summary>
    /// <param name="expression">The invalid condition expression to evaluate.</param>
    [Theory]
    [MemberData(nameof(InvalidSyntaxExpressionTests))]
    public void InvalidSyntaxExpressions(string expression)
        => AssertInvalidExpression(expression);

    /// <summary>
    ///  Verifies that non-boolean conditional expressions used in boolean contexts throw
    ///  <see cref="InvalidProjectFileException"/>.
    /// </summary>
    /// <param name="expression">The invalid condition expression to evaluate.</param>
    [Theory]
    [MemberData(nameof(InvalidBooleanExpressionTests))]
    public void InvalidBooleanExpressions(string expression)
        => AssertInvalidExpression(expression);

    /// <summary>
    ///  Verifies that invalid comparison expressions throw <see cref="InvalidProjectFileException"/>.
    /// </summary>
    /// <param name="expression">The invalid condition expression to evaluate.</param>
    [Theory]
    [MemberData(nameof(InvalidComparisonExpressionTests))]
    public void InvalidComparisonExpressions(string expression)
        => AssertInvalidExpression(expression);

    /// <summary>
    ///  Verifies that <see cref="Version"/> and mixed numeric/version comparison expressions evaluate
    ///  to <paramref name="expected"/>.
    /// </summary>
    /// <param name="expression">The version comparison expression to evaluate.</param>
    /// <param name="expected">The expected evaluation result.</param>
    [Theory]
    [MemberData(nameof(VersionComparisonTests))]
    public void VersionComparisons(string expression, bool expected)
        => Evaluate(expression).ShouldBe(expected, $"expected {expected} from '{expression}'");

    /// <summary>
    ///  Verifies that invalid <see cref="Version"/> comparison expressions throw
    ///  <see cref="InvalidProjectFileException"/>.
    /// </summary>
    /// <param name="expression">The invalid version comparison expression to evaluate.</param>
    [Theory]
    [MemberData(nameof(InvalidVersionComparisonTests))]
    public void InvalidVersionComparisons(string expression)
        => AssertInvalidExpression(expression);

    private void AssertInvalidExpression(string expression)
    {
        // If an expression is invalid,
        // - Parse may throw, or
        // - Evaluate may throw, or
        // - Evaluate may return false causing its caller EvaluateCondition to throw
        InvalidProjectFileException ex = Should.Throw<InvalidProjectFileException>(
            () => Evaluate(expression),
            $"expected '{expression}' to not parse or not be evaluated");

        _output.WriteLine($"{expression} caused '{ex.Message}'");
    }

    private bool Evaluate(string expression, string? evaluationDirectory = null)
    {
        ProjectRootElement xml = ProjectRootElement.Create();
        xml.FullPath = @"c:\abc\foo.proj";

        ProjectInstance project = new(xml);

        ItemDictionary<ProjectItemInstance> items =
        [
            new(project, "u", "a'b;c", project.FullPath),
            new(project, "v", "a", project.FullPath),
            new(project, "w", "1", project.FullPath),
            new(project, "x", "true", project.FullPath),
            new(project, "y", "xxx", project.FullPath),
            new(project, "z", "xxx", project.FullPath),
            new(project, "z", "yyy", project.FullPath),
        ];

        PropertyDictionary<ProjectPropertyInstance> properties = new();
        properties.Set(ProjectPropertyInstance.Create("a", "no"));
        properties.Set(ProjectPropertyInstance.Create("b", "true"));
        properties.Set(ProjectPropertyInstance.Create("c", "1"));
        properties.Set(ProjectPropertyInstance.Create("d", "xxx"));
        properties.Set(ProjectPropertyInstance.Create("e", "xxx"));
        properties.Set(ProjectPropertyInstance.Create("f", "1.9.5"));
        properties.Set(ProjectPropertyInstance.Create("and", "and"));
        properties.Set(ProjectPropertyInstance.Create("a_semi_c", "a;c"));
        properties.Set(ProjectPropertyInstance.Create("a_apos_b", "a'b"));
        properties.Set(ProjectPropertyInstance.Create("foo_apos_foo", "foo'foo"));
        properties.Set(ProjectPropertyInstance.Create("a_escapedsemi_b", "a%3bb"));
        properties.Set(ProjectPropertyInstance.Create("a_escapedapos_b", "a%27b"));
        properties.Set(ProjectPropertyInstance.Create("has_trailing_slash", @"foo\"));

        StringMetadataTable metadata = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["Culture"] = "french",
        });

        Expander<ProjectPropertyInstance, ProjectItemInstance> expander = new(properties, items, metadata, FileSystems.Default);

        Parser parser = new();
        ParsedCondition condition = parser.Parse(expression, ParserOptions.AllowAll, ElementLocation.Empty);
        ConditionEvaluator.ConditionEvaluationState<ProjectPropertyInstance, ProjectItemInstance> state = new(
            expression,
            expander,
            ExpanderOptions.ExpandAll,
            conditionedPropertiesInProject: null,
            evaluationDirectory ?? Directory.GetCurrentDirectory(),
            ElementLocation.Empty,
            FileSystems.Default);

        return state.Evaluate(condition);
    }
}
