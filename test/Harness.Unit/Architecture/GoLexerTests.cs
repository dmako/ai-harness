using AwesomeAssertions;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>The tokens of an action and what is said of one that cannot be cut into them.</summary>
public sealed class GoLexerTests
{
    private static List<GoLexeme> Read(string input) =>
        GoLexer.Read(input, new HelmBudget(new(), TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("{{ \t\r\n}}", "Space: \t\r\n")]
    [InlineData("{{()}}", "Left:(|Right:)")]
    [InlineData("{{|,=:=}}", "Pipe:||Comma:,|Assign:=|Declare::=")]
    [InlineData("""{{"a\"}}"'b'`c}}`}}""", """String:"a\"}}"|Character:'b'|String:`c}}`""")]
    [InlineData("{{$}}", "Variable:$")]
    [InlineData("{{$a.b}}", "Variable:$a|Field:.b")]
    [InlineData("{{.}}", "Dot:.")]
    [InlineData("{{.a.b}}", "Field:.a|Field:.b")]
    [InlineData("{{.5 +1 -2 0 9}}", "Number:.5|Space: |Number:+1|Space: |Number:-2|Space: |Number:0|Space: |Number:9")]
    [InlineData("{{true nil if x}}", "Bool:true|Space: |Nil:nil|Space: |Keyword:if|Space: |Identifier:x")]
    [InlineData("{{a -}}", "Identifier:a")]
    public void AnActionIsCutIntoItsTokens(string input, string expected)
    {
        var lexemes = Read(input);

        lexemes[0].Should().Be(new GoLexeme(GoToken.Open, "{{", 1));
        lexemes[^2].Kind.Should().Be(GoToken.Close);
        string.Join('|', lexemes[1..^2].Select(one => $"{one.Kind}:{one.Text}")).Should().Be(expected);
    }

    [Theory]
    [InlineData("{{", "line 1: unclosed action")]
    [InlineData("{{ a\n", "line 2: unclosed action")]
    [InlineData("{{(", "line 1: unclosed action")]
    [InlineData("{{(}}", "line 1: unclosed left paren")]
    [InlineData("{{)}}", "line 1: unexpected right paren")]
    [InlineData("{{())", "line 1: unexpected right paren")]
    [InlineData("{{:}}", "line 1: expected :=")]
    [InlineData("{{:", "line 1: expected :=")]
    [InlineData("{{\"a}}", "line 1: unterminated quoted string")]
    [InlineData("{{'a}}", "line 1: unterminated character constant")]
    [InlineData("{{`a}}", "line 1: unterminated raw quoted string")]
    [InlineData("{{$a!}}", "line 1: bad character '!'")]
    [InlineData("{{.a!}}", "line 1: bad character '!'")]
    [InlineData("{{a!}}", "line 1: bad character '!'")]
    [InlineData("{{1a}}", "line 1: bad number syntax")]
    [InlineData("{{;}}", "line 1: unexpected ';' in an action")]
    public void AnActionThatCannotBeCutSaysWhy(string input, string message) =>
        FluentActions.Invoking(() => Read(input)).Should().Throw<HelmException>().WithMessage(message);
}
