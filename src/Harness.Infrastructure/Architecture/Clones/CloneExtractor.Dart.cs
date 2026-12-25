using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Clones;

public sealed partial class CloneExtractor
{
    /// <summary>
    /// What a Dart data class writes out for its fields. As a single expression it is boilerplate every such class
    /// repeats, not code to share, so it is left out of the comparison.
    /// </summary>
    private static readonly HashSet<string> DartBoilerplate = CloneLexer.Words(
        "copyWith fromJson toJson fromMap toMap props hashCode operator== toString"
    );

    private static List<CloneFunction> DartFunctions(string path, List<CodeToken> list)
    {
        var tokens = new DartTokens(list);
        var declarations = DartDeclarations
            .Read(tokens)
            .Select(member =>
                (Member: member, Declaration: DartDeclaration(path, tokens, member), Body: DartBody(tokens, member))
            )
            .Where(item => !DartBoilerplate.Contains(item.Member.Name.Split('.')[^1]) || !SingleExpression(item.Body))
            .ToArray();
        var members = declarations.Select(item => item.Declaration).ToList();
        var locals = members.Select(member => DartLocals(tokens, member)).ToArray();
        return declarations
            .Select(
                (item, index) =>
                {
                    var writer = new FormWriter(
                        item.Body,
                        locals[index],
                        CapturedNames(members, locals, item.Declaration),
                        dart: true
                    );
                    for (var at = 0; at < item.Body.Count; at++)
                    {
                        writer.Write(at, lines: false);
                    }

                    var forms = writer.Finish();
                    return item.Declaration.Function with
                    {
                        Canonical = forms.Canonical,
                        Shape = forms.Shape,
                        Statements = forms.Statements,
                        Data = item.Body.Any(token =>
                            token.Kind is 'n' && token.Text is not "0" and not "1"
                            || token.Kind is 's' && token.Text.EnumerateRunes().Count() > 3
                        ),
                    };
                }
            )
            .ToList();
    }

    private static Declaration DartDeclaration(string path, DartTokens tokens, DartMember member)
    {
        var result = tokens
            .List.Skip(member.First)
            .Take(member.At - member.First)
            .Where(token =>
                token.Kind is not 'a'
                && token.Text
                    is not (
                        "static"
                        or "final"
                        or "const"
                        or "late"
                        or "var"
                        or "external"
                        or "get"
                        or "set"
                        or "factory"
                    )
            )
            .Select(token => token.Text);
        return new(
            new()
            {
                Path = path,
                // Widgets of one file each have a build: the type tells them apart.
                Name =
                    member.Type.Length is 0 || member.Local || member.Name.Contains('.', StringComparison.Ordinal)
                        ? member.Name
                        : member.Type + "." + member.Name,
                Line = tokens.List[member.At].Line,
                End = tokens.List[member.End].Line,
                Language = "dart",
                Override = member.Override,
                Signature =
                [
                    string.Concat(result),
                    "|",
                    .. tokens.Parameters(member.Open).Select(parameter => parameter.Type),
                ],
            },
            member.Open,
            member.Body,
            member.End
        );
    }

    /// <summary>
    /// The body as a block, <c>=> value;</c> read as <c>{ return value; }</c>, without the trailing commas the
    /// formatter adds where it breaks a line: written either way it is the same code.
    /// </summary>
    private static List<CodeToken> DartBody(DartTokens tokens, DartMember member)
    {
        var body = tokens
            .List.Skip(member.Body)
            .Take(member.End - member.Body + 1)
            .Where(
                (token, at) =>
                    token.Kind is not 'a'
                    && !(token.Text is "," && tokens.Text(member.Body + at + 1) is ")" or "]" or "}")
            )
            .ToList();
        if (body[0].Text is not "=>")
        {
            return body;
        }

        var line = body[0].Line;
        var last = body[^1].Line;
        body.RemoveAt(body.Count - 1);
        body.RemoveAt(0);
        if (body.Count > 0 && body[0].Text is not "throw")
        {
            body.Insert(0, new('i', "return", line));
        }

        body.Insert(0, new('p', "{", line));
        body.Add(new('p', ";", last));
        body.Add(new('p', "}", last));
        return body;
    }

    /// <summary>A block holding one return statement and nothing that starts another.</summary>
    private static bool SingleExpression(List<CodeToken> body) =>
        body.Count > 1 && body[1].Text is "return" && body.Count(token => token.Text is ";") is 1;

    /// <summary>The names a member declares: its parameters, its closures', and its variables.</summary>
    private static HashSet<string> DartLocals(DartTokens tokens, Declaration member)
    {
        HashSet<string> locals = new(StringComparer.Ordinal);
        AddDartParameters(tokens, member.Parameters, locals);
        for (var index = member.Body; index <= member.End; index++)
        {
            if (tokens.Text(index) is "(")
            {
                if (
                    tokens.Closure(index)
                    || tokens.Text(index - 1) is "catch"
                    || tokens.Name(index - 1) && tokens.Text(tokens.AfterAsync(tokens.Pair(index) + 1)) is "{" or "=>"
                )
                {
                    AddDartParameters(tokens, index, locals);
                }
                else if (tokens.Text(index - 1) is "final" or "var")
                {
                    AddDartPattern(tokens, index, locals);
                }
            }
            else if (DartVariable(tokens, index))
            {
                locals.Add(tokens.Text(index));
            }
        }
        return locals;
    }

    private static void AddDartParameters(DartTokens tokens, int open, HashSet<string> locals)
    {
        foreach (var (name, _) in tokens.Parameters(open))
        {
            // this.field and super.key are the class's.
            if (name >= 0 && tokens.Text(name - 1) is not ".")
            {
                locals.Add(tokens.Text(name));
            }
        }
    }

    /// <summary>The names a record pattern binds: final (left, right) = ...</summary>
    private static void AddDartPattern(DartTokens tokens, int open, HashSet<string> locals)
    {
        for (var index = open + 1; index < tokens.Pair(open); index++)
        {
            if (tokens.Name(index) && tokens.Text(index + 1) is "," or ")")
            {
                locals.Add(tokens.Text(index));
            }
        }
    }

    /// <summary>A name after final, var or its type, and before its value, its end or the values it runs over.</summary>
    private static bool DartVariable(DartTokens tokens, int index)
    {
        if (!tokens.Name(index))
        {
            return false;
        }

        var next = tokens.Text(index + 1);
        return tokens.Text(index - 1) switch
        {
            "final" or "var" or "late" => next is "=" or ";" or "in" or ")" or "," or ":" or "when" or "=>",
            ">" or "?" => next is "=" or "in",
            _ => (tokens.Name(index - 1) || tokens.Text(index - 1) is "dynamic") && next is "=" or ";" or "in",
        };
    }

    /// <summary>A member of a value (a.name) or an argument's label (name: value).</summary>
    private static bool DartMemberAt(List<CodeToken> tokens, int index) =>
        index > 0
        && (
            tokens[index - 1].Text is "." or "?." or ".." or "?.."
            || index + 1 < tokens.Count && tokens[index + 1].Text is ":" && tokens[index - 1].Text is "(" or ","
        );
}
