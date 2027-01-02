using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// One pass over a YAML file's events, for files walked once and not held (lock files of tens of MB). Every event goes
/// through <see cref="Next"/>, which bounds nesting and scalars and refuses aliases, so nothing in a hostile file is
/// followed or expanded.
/// </summary>
internal sealed class BoundedYaml
{
    /// <summary>The files read are a few levels deep; the parser's cost grows with nesting.</summary>
    private const int MostDepth = 64;

    /// <summary>The longest scalar such a file holds is a package's deprecation text or a long reference.</summary>
    private const int LongestScalar = 64 * 1024;

    private readonly Parser _parser;
    private readonly string _alias;
    private int _depth;

    private BoundedYaml(TextReader reader, string alias)
    {
        _parser = new Parser(reader);
        _alias = alias;
    }

    /// <summary>
    /// Walks <paramref name="reader"/> with <paramref name="walk"/>; answers why nothing is taken from it, or null. A
    /// damaged file is answered the same way, never thrown.
    /// </summary>
    /// <param name="alias">What to say about a YAML alias, after "it uses a YAML alias, which".</param>
    public static string? Read(TextReader reader, string alias, Func<BoundedYaml, string?> walk)
    {
        try
        {
            return walk(new BoundedYaml(reader, alias));
        }
        catch (YamlException error)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"cannot be read: damaged YAML at line {error.Start.Line}"
            );
        }
        catch (InvalidDataException error)
        {
            return "cannot be read: " + error.Message;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // the parser's own state errors on a damaged file, whose messages say nothing about it
            return "cannot be read: damaged YAML";
        }
    }

    /// <summary>A scalar's text; "" for anything else (a key or value of another shape), which is skipped.</summary>
    public string Text(ParsingEvent value)
    {
        if (value is Scalar scalar)
        {
            return scalar.Value;
        }

        Skip(value);
        return "";
    }

    /// <summary>Passes over everything inside a mapping or sequence that <paramref name="start"/> opens.</summary>
    public void Skip(ParsingEvent start)
    {
        if (start is not (MappingStart or SequenceStart))
        {
            return;
        }

        var outer = _depth - 1;
        while (_depth > outer)
        {
            _ = Next();
        }
    }

    public ParsingEvent Next()
    {
        if (!_parser.MoveNext() || _parser.Current is not { } current)
        {
            throw new InvalidDataException("the file ends too soon");
        }

        switch (current)
        {
            case AnchorAlias:
                throw new InvalidDataException("it uses a YAML alias, which " + _alias);
            case Scalar scalar when scalar.Value.Length > LongestScalar:
                throw new InvalidDataException("it has a value longer than 64 KiB");
            case MappingStart or SequenceStart:
                if (++_depth > MostDepth)
                {
                    throw new InvalidDataException("it is nested deeper than 64 levels");
                }

                break;
            case MappingEnd or SequenceEnd:
                _depth--;
                break;
            default:
                break;
        }
        return current;
    }
}
