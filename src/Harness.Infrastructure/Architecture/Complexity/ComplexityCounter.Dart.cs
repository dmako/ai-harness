using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Clones;

namespace Harness.Infrastructure.Architecture.Complexity;

/// <summary>
/// Dart, counted as ESLint's complexity rule counts JavaScript. One plus each:
/// <list type="bullet">
/// <item>if, for and while (do-while once), in a collection as in a statement; catch, and on Type without one;</item>
/// <item>case of a switch statement and arm of a switch expression, but not default or its equal, _;</item>
/// <item>?:, &amp;&amp;, || (patterns' included) and every null-aware operator: ??, ??=, ?., ?[, ?.., ...?, and ?x in a
/// collection.</item>
/// </list>
/// Cascades (..), when guards, ! and the case of an if-case add nothing. Branches in a string's ${} count. Members
/// are those with a body, and variables that are closures; closures and local functions count toward the one around
/// them.
/// </summary>
internal static partial class ComplexityCounter
{
    public static List<ComplexityMember> Dart(string path, List<CodeToken> list)
    {
        var tokens = new DartTokens(list);
        return DartDeclarations
            .Read(tokens)
            .Where(member => !member.Local)
            .Select(member =>
            {
                // From after the parameters, so a constructor's initializers count too; default values do not.
                var start = member.Open < 0 ? member.Body : tokens.Pair(member.Open) + 1;
                var (complexity, cases) = new DartBranches(tokens).Read(start, member.End);
                return new ComplexityMember(
                    path,
                    member.Type.Length is 0 || member.Name.StartsWith(member.Type + ".", StringComparison.Ordinal)
                        ? member.Name
                        : member.Type + "." + member.Name,
                    list[member.At].Line,
                    tokens.Parameters(member.Open).Count(),
                    complexity,
                    cases,
                    "dart"
                );
            })
            .ToList();
    }

    private sealed class DartBranches(DartTokens tokens)
    {
        /// <summary>
        /// What a ':' may close, per open bracket: '?' of a conditional or nullable type, 'c' a case, 'w' a guard.
        /// </summary>
        private readonly Stack<Stack<char>> _outer = [];
        private Stack<char> _open = [];
        private int _complexity = 1;
        private int _cases;

        internal (int Complexity, int Cases) Read(int start, int end)
        {
            var index = start;
            while (index <= end && index < tokens.Count)
            {
                var token = tokens.List[index];
                switch (token.Kind)
                {
                    case 'i' when tokens.Text(index - 1) is not ("." or "?." or ".." or "?.."):
                        Keyword(index);
                        break;
                    case 's':
                        foreach (var hole in DartLexer.Holes(token.Text))
                        {
                            var code = new DartTokens(DartLexer.Tokenize(hole));
                            _complexity += new DartBranches(code).Read(0, code.Count - 1).Complexity - 1;
                        }

                        break;
                    case 'c':
                        _complexity++;
                        break;
                    case 'p' when token.Text is "<" && tokens.TypeArguments(index) is > 0 and var close:
                        // Its commas separate types, not the values around it.
                        index = close;
                        break;
                    case 'p':
                        Mark(index);
                        break;
                }
                index++;
            }
            return (_complexity, _cases);
        }

        private void Keyword(int index)
        {
            switch (tokens.Text(index))
            {
                case "if" or "for" or "while" or "catch":
                case "on" when tokens.Text(index - 1) is "}" && !Caught(index + 1):
                    _complexity++;
                    break;
                case "case":
                    _open.Clear();
                    _open.Push('c');
                    // if (value case pattern) is the if's one branch.
                    if (_outer.Count is 0 || !_inParentheses.Peek())
                    {
                        _complexity++;
                        _cases++;
                    }

                    break;
                case "default" when tokens.Text(index + 1) is ":":
                    _open.Clear();
                    break;
                case "when" when _open.TryPeek(out var mark) && mark is 'c':
                    _open.Pop();
                    _open.Push('w');
                    break;
                case "switch" when tokens.Text(index + 1) is "(" && tokens.Pair(index + 1) is > 0 and var close:
                    var arms = SwitchArms(close + 1);
                    _complexity += arms;
                    _cases += arms;
                    break;
            }
        }

        private readonly Stack<bool> _inParentheses = [];

        /// <summary>
        /// A ? is a conditional's once a ':' in the same brackets answers it: a nullable type's never is.
        /// </summary>
        private void Mark(int index)
        {
            switch (tokens.Text(index))
            {
                case "&&" or "||" or "??" or "??=" or "?." or "?.." or "...?":
                case "?" when tokens.Text(index - 1) is "[" or "," or "{" or ":" or "else":
                    _complexity++;
                    break;
                case "?" when !_open.TryPeek(out var mark) || mark is not 'c':
                    _open.Push('?');
                    break;
                case ":" when _open.TryPop(out var mark) && mark is '?':
                    _complexity++;
                    break;
                case ";" or ",":
                    _open.Clear();
                    break;
                case "(" or "[" or "{":
                    _outer.Push(_open);
                    _inParentheses.Push(tokens.Text(index) is not "{");
                    _open = [];
                    break;
                case ")" or "]" or "}" when _outer.TryPop(out var outer):
                    _inParentheses.Pop();
                    _open = outer;
                    break;
            }
        }

        /// <summary>Whether the type after on is followed by catch, which counts for both.</summary>
        private bool Caught(int index)
        {
            while (index < tokens.Count && tokens.Text(index) is not ("{" or "catch" or ";"))
            {
                index++;
            }

            return tokens.Text(index) is not "{";
        }

        /// <summary>
        /// The arms of the switch expression whose { is at <paramref name="open"/>, but the bare _; none for a
        /// switch statement, whose cases count themselves.
        /// </summary>
        private int SwitchArms(int open)
        {
            if (tokens.Text(open) is not "{" || tokens.Text(open + 1) is "case" or "default" or "}")
            {
                return 0;
            }

            var arms = 0;
            var start = open + 1;
            var pattern = true;
            var index = start;
            while (index < tokens.Pair(open))
            {
                switch (tokens.Text(index))
                {
                    case "(" or "[" or "{" when tokens.Pair(index) > 0:
                        index = tokens.Pair(index);
                        break;
                    case "<" when tokens.TypeArguments(index) is > 0 and var close:
                        index = close;
                        break;
                    case "=>" when pattern:
                        pattern = false;
                        arms += index == start + 1 && tokens.Text(start) is "_" ? 0 : 1;
                        break;
                    case ",":
                        pattern = true;
                        start = index + 1;
                        break;
                }
                index++;
            }
            return arms;
        }
    }
}
