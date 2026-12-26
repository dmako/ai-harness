using System.Globalization;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Go's packages path and net/url.</summary>
internal static class GoPaths
{
    public static string Clean(string path)
    {
        if (path.Length is 0)
        {
            return ".";
        }

        var rooted = path[0] is '/';
        List<string> parts = [];
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "..")
            {
                if (parts.Count > 0 && parts[^1] is not "..")
                {
                    parts.RemoveAt(parts.Count - 1);
                }
                else if (!rooted)
                {
                    parts.Add(part);
                }
            }
            else if (part is not ".")
            {
                parts.Add(part);
            }
        }

        var clean = string.Join('/', parts);
        return (rooted, clean.Length) switch
        {
            (true, _) => $"/{clean}",
            (_, 0) => ".",
            _ => clean,
        };
    }

    public static string Base(string path)
    {
        if (path.Length is 0)
        {
            return ".";
        }

        var trimmed = path.TrimEnd('/');
        return trimmed.Length is 0 ? path[..1] : trimmed[(trimmed.AsSpan().LastIndexOf('/') + 1)..];
    }

    public static string Folder(string path) => Clean(path[..(path.AsSpan().LastIndexOf('/') + 1)]);

    public static string Extension(string path)
    {
        var name = path[(path.AsSpan().LastIndexOf('/') + 1)..];
        var at = name.AsSpan().LastIndexOf('.');
        return at < 0 ? "" : name[at..];
    }

    public static Dictionary<string, object?> ParseUrl(string text)
    {
        if (text.Any(letter => letter < ' ' || letter is '\x7F'))
        {
            throw HelmException.Chart("unable to parse url: invalid control character in URL");
        }

        var (rest, fragment) = Cut(text, '#');
        (var scheme, rest) = Scheme(rest);
        (rest, var query) = Cut(rest, '?');
        var (opaque, user, host, path) = Hierarchy(scheme, rest);
        var name = HostName(host);
        return new(StringComparer.Ordinal)
        {
            ["scheme"] = scheme,
            ["host"] = host,
            ["hostname"] = name is ['[', .. var inner, ']'] ? inner : name,
            ["path"] = Unescape(path),
            ["query"] = query,
            ["opaque"] = opaque,
            ["fragment"] = Unescape(fragment),
            ["userinfo"] = user,
        };
    }

    /// <summary>The scheme in small letters, "" for none, and what follows it.</summary>
    private static (string Scheme, string After) Scheme(string text)
    {
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon is 0)
        {
            throw HelmException.Chart("unable to parse url: missing protocol scheme");
        }

        var letters = colon < 0 ? "" : text[..colon];
        return
            letters.Length > 0
            && char.IsAsciiLetter(letters[0])
            && letters.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '+' or '-' or '.')
            ? (string.Concat(letters.Select(char.ToLowerInvariant)), text[(colon + 1)..])
            : ("", text);
    }

    /// <summary>What stands between the scheme and the query: opaque, or an authority and a path.</summary>
    private static (string Opaque, string User, string Host, string Path) Hierarchy(string scheme, string text)
    {
        if (text is not ['/', ..])
        {
            if (scheme.Length > 0)
            {
                return (text, "", "", "");
            }

            if (text.Split('/')[0].Contains(':', StringComparison.Ordinal))
            {
                throw HelmException.Chart("unable to parse url: first path segment in URL cannot contain colon");
            }
        }

        if (
            !text.StartsWith("//", StringComparison.Ordinal)
            || (scheme.Length is 0 && text.StartsWith("///", StringComparison.Ordinal))
        )
        {
            return ("", "", "", text);
        }

        var end = text.IndexOf('/', 2, StringComparison.Ordinal);
        var authority = end < 0 ? text[2..] : text[2..end];
        var path = end < 0 ? "" : text[end..];
        var at = authority.AsSpan().LastIndexOf('@');
        var (user, host) = at < 0 ? ("", authority) : (authority[..at], authority[(at + 1)..]);
        Known(host, "-_.~!$&'()*+,;=:[]", "host");
        Known(user, "-_.~$&+=:", "user");
        return ("", user, host, path);
    }

    /// <summary>The host without its port.</summary>
    private static string HostName(string host)
    {
        var port = host.AsSpan().LastIndexOf(':');
        if (port < 0 || host.AsSpan(port).Contains(']'))
        {
            return host;
        }

        if (
            !host.AsSpan(port + 1).ToString().All(char.IsAsciiDigit)
            || host.AsSpan(0, port).Contains(':') && host[0] is not '['
        )
        {
            throw HelmException.Chart("unable to parse url: invalid port after host");
        }

        return host[..port];
    }

    private static void Known(string text, string allowed, string what)
    {
        if (
            !text.All(letter => char.IsAsciiLetterOrDigit(letter) || allowed.Contains(letter, StringComparison.Ordinal))
        )
        {
            throw HelmException.Unsupported($"a URL with escapes or unusual letters in its {what}");
        }
    }

    private static (string Before, string After) Cut(string text, char at)
    {
        var index = text.IndexOf(at, StringComparison.Ordinal);
        return index < 0 ? (text, "") : (text[..index], text[(index + 1)..]);
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('%', StringComparison.Ordinal))
        {
            return text;
        }

        var source = GoText.Encode(text);
        using var bytes = new MemoryStream(source.Length);
        var at = 0;
        while (at < source.Length)
        {
            if (source[at] is not (byte)'%')
            {
                bytes.WriteByte(source[at++]);
                continue;
            }

            if (
                at + 2 >= source.Length
                || !byte.TryParse(
                    source.AsSpan(at + 1, 2),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var code
                )
            )
            {
                throw HelmException.Chart("unable to parse url: invalid URL escape");
            }

            bytes.WriteByte(code);
            at += 3;
        }

        return GoText.Decode(bytes.ToArray());
    }

    public static string JoinUrl(Dictionary<string, object?> parts)
    {
        var (scheme, host, path) = (Part("scheme"), Part("host"), Part("path"));
        var (query, opaque, fragment, user) = (Part("query"), Part("opaque"), Part("fragment"), Part("userinfo"));
        Known(host, "-_.~!$&'()*+,;=:[]", "host");
        Known(user, "-_.~$&+=:", "user");
        var url = new StringBuilder(scheme.Length > 0 ? $"{scheme}:" : "");
        if (opaque.Length > 0)
        {
            url.Append(opaque);
        }
        else
        {
            if (
                (scheme.Length > 0 || host.Length > 0 || user.Length > 0)
                && (host.Length > 0 || path.Length > 0 || user.Length > 0)
            )
            {
                url.Append("//").Append(user).Append(user.Length > 0 ? "@" : "").Append(host);
            }

            if (path.Length > 0 && path[0] is not '/' && host.Length > 0)
            {
                url.Append('/');
            }

            if (url.Length is 0 && path.Split('/')[0].Contains(':', StringComparison.Ordinal))
            {
                url.Append("./");
            }

            url.Append(path is "*" ? path : Escape(path, "-_.~$&+,/:;=@"));
        }

        url.Append(query.Length > 0 ? $"?{query}" : "");
        return url.Append(fragment.Length > 0 ? "#" + Escape(fragment, "-_.~$&+,/:;=?@!()*") : "").ToString();

        string Part(string key) =>
            parts.TryGetValue(key, out var value)
                ? value as string
                    ?? throw HelmException.Chart(
                        $"unable to parse {key} key, must be of type string, but {GoTypes.Kind(value)} found"
                    )
                : "";
    }

    /// <summary>Everything but letters, digits and what is allowed as %XX.</summary>
    public static string Escape(string text, string allowed, string space = "%20")
    {
        var result = new StringBuilder(text.Length);
        foreach (var one in GoText.Encode(text))
        {
            var letter = (char)one;
            if (char.IsAsciiLetterOrDigit(letter) || allowed.Contains(letter, StringComparison.Ordinal))
            {
                result.Append(letter);
            }
            else
            {
                result.Append(letter is ' ' ? space : "%" + one.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return result.ToString();
    }
}
