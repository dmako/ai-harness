using System.Text;
using AwesomeAssertions;
using Harness.Ui.Highlighting;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The highlighter's languages (TASK-0329). Each has a sample in Code/, written with marks around its coloured pieces:
/// <c>«c comment»</c>, <c>«s string»</c>, <c>«n number»</c>, <c>«w keyword»</c> and <c>«k key»</c>. A new language is
/// tested by adding its sample.
/// </summary>
public sealed class CodeLanguageTests
{
    private const string Marks = " csnwk";

    private static string SampleFolder => Path.Combine(AppContext.BaseDirectory, "Code");

    public static TheoryData<string> Samples() =>
        [.. Directory.EnumerateFiles(SampleFolder, "*.txt").Select(file => Path.GetFileNameWithoutExtension(file))];

    [Theory]
    [MemberData(nameof(Samples))]
    public void ASampleIsColouredAsItIsMarked(string name)
    {
        var marked = Marked(name);
        // HARNESS_WRITE_CODE_SAMPLES writes the marks the highlighter makes, to review for a new or changed language
        if (Environment.GetEnvironmentVariable("HARNESS_WRITE_CODE_SAMPLES") is { Length: > 0 } folder)
        {
            File.WriteAllText(Path.Combine(folder, name + ".txt"), Mark(name, Plain(marked)) + "\n");
        }

        Mark(name, Plain(marked)).Should().Be(marked);
    }

    /// <summary>Unfinished code, a snippet from the middle of a file, damaged code and noise.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void WhateverTheCodeIsItsTextStaysTheSame(string name)
    {
        var language = CodeLanguages.Find(name)!;
        var code = Plain(Marked(name));
        for (var i = 0; i <= code.Length; i++)
        {
            AssertSameText(language, code[..i]);
            AssertSameText(language, code[i..]);
        }

        // the characters the languages react to, whatever the language, and some they do not expect
        const string Noise = "\"\"\"'''<<<!--->/*#>@$$`{{}}()[]\\|:=.,-+&%~? \t\r\n\n\0aeE0x1ž😀\ud83d";
#pragma warning disable CA5394 // the same noise in every run, no secret
        var random = new Random(329);
        for (var round = 0; round < 3000; round++)
        {
            var damaged = new StringBuilder(round % 3 == 0 ? "" : code);
            for (var edit = random.Next(1, 40); edit > 0; edit--)
            {
                var at = random.Next(damaged.Length + 1);
                if (random.Next(3) == 0)
                {
                    damaged.Remove(at, Math.Min(random.Next(1, 10), damaged.Length - at));
                }
                else
                {
                    damaged.Insert(at, Noise[random.Next(Noise.Length)]);
                }
            }
            AssertSameText(language, damaged.ToString());
        }
#pragma warning restore CA5394
    }

    /// <summary>One line of 200 000 characters: work that grew with its square would not come to an end here.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void AVeryLongLineIsReadOnce(string name)
    {
        var language = CodeLanguages.Find(name)!;
        string[] pieces =
        [
            " ",
            "a",
            "a ",
            "1",
            "\"",
            "\" ",
            "'",
            "$",
            "${",
            "$(",
            "$\"{",
            "$\"\"\"{{",
            "{",
            "[",
            "(",
            "<",
            "<a ",
            "<!--",
            "<<a ",
            "&a",
            "- ",
            "|",
            "| ",
            "a: ",
            "a:",
            "#",
            " #",
            "\\",
            "@\"",
            "in ",
            "-a ",
            "=",
            "a=",
            "/*",
            "in\"\" ",
            "for a in ",
        ];
        foreach (var piece in pieces)
        {
            AssertSameText(language, string.Concat(Enumerable.Repeat(piece, 200_000 / piece.Length)));
            AssertSameText(
                language,
                "for a" + new string(' ', 100_000) + string.Concat(Enumerable.Repeat(piece, 9999))
            );
        }
        AssertSameText(language, Plain(Marked(name)).ReplaceLineEndings(" "));
    }

    /// <summary>A text shown in parts is coloured as one read in one go, and equal states are equal values.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void AStateKeptFromAnEarlierPartCarriesOn(string name)
    {
        var language = CodeLanguages.Find(name)!;
        var lines = Plain(Marked(name)).Split('\n');
        var spans = new List<CodeSpan>();
        var states = new List<CodeState?>();
        var pieces = new List<CodeSpan[]>();
        CodeState? state = null;
        foreach (var line in lines)
        {
            states.Add(state);
            state = language.ReadLine(line, state, spans);
            pieces.Add([.. spans]);
        }
        states.Should().Contain(kept => kept != null, "the sample has a construct that spans lines");

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var after = language.ReadLine(lines[i], states[i], spans);
            spans.Should().Equal(pieces[i]);
            after.Should().Be(i + 1 < lines.Length ? states[i + 1] : state);
        }
    }

    [Theory]
    [InlineData("csharp", "CS", "c#", "C#", "CSharp")]
    [InlineData("shellscript", "sh", "bash", "Bash", "SHELL", "ShellScript")]
    [InlineData("yaml", "yml", "YAML", "Yml")]
    [InlineData("powershell", "ps1", "pwsh", "PowerShell")]
    [InlineData("json", "Json", "jsonc")]
    [InlineData("toml", "TOML")]
    [InlineData("xml", "XML", "csproj")]
    [InlineData("html", "HTML", "htm")]
    public void ALanguageIsFoundByItsOtherNamesInAnyCase(string name, params string[] others)
    {
        CodeLanguages.Find(name).Should().NotBeNull();
        others.Should().OnlyContain(other => ReferenceEquals(CodeLanguages.Find(other), CodeLanguages.Find(name)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("text")]
    [InlineData("brainfuck")]
    public void AnUnknownLanguageIsNotHighlighted(string? name) => CodeLanguages.Find(name).Should().BeNull();

    /// <summary>Pieces the samples have no room for.</summary>
    [Theory]
    // an apostrophe in a comment-less remark opens no character
    [InlineData("csharp", "don't «w return» 1", "don't «w return» «n 1»")]
    [InlineData("csharp", "@\"a", "«s @\"a»")]
    [InlineData("csharp", "$\"{x\ny", "«s $\"»{x\ny")]
    [InlineData("csharp", "$$$\"\"\"{{a}} {{{{b}}}\"\"\"", "«s $$$\"\"\"{{a}} {»{{{b}}}«s \"\"\"»")]
    [InlineData("csharp", "$\"{(a ? b : c),5:0.0}\"", "«s $\"»{(a ? b : c),«n 5»:«s 0.0»}«s \"»")]
    [InlineData("json", "\"open\n1", "«s \"open»\n«n 1»")]
    [InlineData("yaml", "- - a: |\n     b\n    c: 1", "- - «k a»: «w |»\n«s      b»\n    «k c»: «n 1»")]
    [InlineData("yaml", "a: |\nb: >\n\n c\n#d", "«k a»: «w |»\n«k b»: «w >»\n\n«s  c»\n«c #d»")]
    [InlineData("yaml", "don't: it's # c", "«k don't»: it's «c # c»")]
    [InlineData("shellscript", "a <<X\n$(\nX\nb", "a <<«s X»\n«s $(»\n«s X»\nb")]
    [InlineData(
        "shellscript",
        "case $x in\n  a) exit 1;;\nesac",
        "«w case» «k $x» «w in»\n  a) «w exit» «n 1»;;\n«w esac»"
    )]
    [InlineData("shellscript", "harness sync --full=x # y", "harness sync «k --full»=x «c # y»")]
    [InlineData("powershell", "'a\nb' $x::y \"$env:A:\"", "«s 'a»\n«s b'» «k $x»::y «s \"»«k $env:A»«s :\"»")]
    [InlineData("xml", "<a b=\"1\n2\"\nc='3'/>", "<«k a» «w b»=«s \"1»\n«s 2\"»\n«w c»=«s '3'»/>")]
    [InlineData("xml", "<a <b>x", "<«k a» <«k b»>x")]
    [InlineData("toml", "a = [\n[1],\n]\n[b]", "«k a» = [\n[«n 1»],\n]\n«k [b]»")]
    public void SmallCases(string name, string code, string marked) => Mark(name, Plain(code)).Should().Be(marked);

    /// <summary>The code with its pieces marked; pieces of one kind side by side are drawn as one.</summary>
    private static string Mark(string name, string code)
    {
        var language = CodeLanguages.Find(name)!;
        var spans = new List<CodeSpan>();
        CodeState? state = null;
        var text = new StringBuilder();
        foreach (var line in code.Split('\n'))
        {
            state = language.ReadLine(line, state, spans);
            var open = TokenKind.Text;
            foreach (var (start, length, kind) in spans)
            {
                if (kind != open)
                {
                    text.Append(open is TokenKind.Text ? "" : "»");
                    text.Append(kind is TokenKind.Text ? "" : $"«{Marks[(int)kind]} ");
                    open = kind;
                }
                text.Append(line, start, length);
            }
            text.Append(open is TokenKind.Text ? "\n" : "»\n");
        }
        return text.ToString()[..^1];
    }

    private static string Marked(string name) =>
        File.ReadAllText(Path.Combine(SampleFolder, name + ".txt")).ReplaceLineEndings("\n").TrimEnd('\n');

    private static string Plain(string marked)
    {
        var text = new StringBuilder(marked).Replace("»", "");
        foreach (var mark in Marks[1..])
        {
            text.Replace($"«{mark} ", "");
        }
        return text.ToString();
    }

    private static void AssertSameText(CodeLanguage language, string code)
    {
        var spans = new List<CodeSpan>();
        CodeState? state = null;
        foreach (var line in code.Split('\n'))
        {
            state = language.ReadLine(line, state, spans);
            var end = 0;
            foreach (var span in spans)
            {
                if (span.Start != end || span.Length <= 0)
                {
                    Assert.Fail($"{span} does not follow {end} in: {line}");
                }
                end = span.Start + span.Length;
            }
            if (end != line.Length)
            {
                Assert.Fail($"The pieces end at {end} of {line.Length} in: {line}");
            }
        }
    }
}
