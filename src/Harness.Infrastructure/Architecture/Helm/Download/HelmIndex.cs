using System.Globalization;
using System.Text;
using Harness.Infrastructure.Architecture.PackageFeeds;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>One version of a chart in a repository's index.</summary>
/// <param name="Digest">The archive's SHA-256 in lower-case hex; empty when the index gives none.</param>
/// <param name="Location">The archive's URL, absolute or relative to the repository; empty when there is none.</param>
internal sealed record HelmIndexEntry(string Version, string Digest, string Location);

/// <summary>
/// Reads one chart's versions out of a repository's <c>index.yaml</c>, which may have many megabytes and is untrusted:
/// the parser's events are walked once, everything else is skipped without being kept, and aliases are not followed.
/// </summary>
internal sealed class HelmIndex
{
    private const int MostVersions = 10_000;

    /// <summary>Nesting beyond this is no index; the parser's own cost grows with it.</summary>
    private const int MostDepth = 64;

    private readonly Parser _parser;
    private readonly CancellationToken _token;

    private HelmIndex(byte[] content, CancellationToken token)
    {
        _parser = new(new StreamReader(new MemoryStream(content, writable: false), Encoding.UTF8));
        _token = token;
    }

    /// <summary>The versions in the index's order; none when it does not have the chart.</summary>
    public static IReadOnlyList<HelmIndexEntry> Versions(byte[] content, string chart, CancellationToken token)
    {
        try
        {
            return new HelmIndex(content, token).Read(chart);
        }
        catch (YamlException error)
        {
            throw Invalid(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"its index.yaml cannot be read as YAML (line {error.Start.Line})"
                )
            );
        }
    }

    private List<HelmIndexEntry> Read(string chart)
    {
        List<HelmIndexEntry> versions = [];
        var found = false;
        _parser.Consume<StreamStart>();
        if (!_parser.TryConsume<DocumentStart>(out _) || !_parser.Accept<MappingStart>(out _))
        {
            throw Invalid("its index.yaml is not a chart index");
        }

        Mapping(key =>
        {
            if (key is not "entries")
            {
                Skip();
                return;
            }

            found = true;
            if (!_parser.Accept<MappingStart>(out _))
            {
                // entries: with nothing below it is an empty repository
                Skip();
                return;
            }

            Mapping(name =>
            {
                if (name == chart && _parser.TryConsume<SequenceStart>(out _))
                {
                    Entries(versions);
                }
                else
                {
                    Skip();
                }
            });
        });
        return found ? versions : throw Invalid("its index.yaml is not a chart index");
    }

    private void Entries(List<HelmIndexEntry> versions)
    {
        while (!_parser.TryConsume<SequenceEnd>(out _))
        {
            if (!_parser.Accept<MappingStart>(out _))
            {
                Skip();
                continue;
            }

            var (version, digest, location) = ("", "", "");
            Mapping(key =>
            {
                switch (key)
                {
                    case "version":
                        version = Text();
                        break;
                    case "digest":
                        digest = Text();
                        break;
                    case "urls" when _parser.TryConsume<SequenceStart>(out _):
                        while (!_parser.TryConsume<SequenceEnd>(out _))
                        {
                            var url = Text();
                            location = location.Length is 0 ? url : location;
                        }

                        break;
                    default:
                        Skip();
                        break;
                }
            });
            if (versions.Count == MostVersions)
            {
                throw Invalid($"its index.yaml lists more than {MostVersions} versions of the chart");
            }

            versions.Add(new(version, digest, location));
        }
    }

    /// <summary>Walks a mapping; <paramref name="value"/> takes exactly the value of the key it is given.</summary>
    private void Mapping(Action<string> value)
    {
        _parser.Consume<MappingStart>();
        while (!_parser.TryConsume<MappingEnd>(out _))
        {
            _token.ThrowIfCancellationRequested();
            value(Text());
        }
    }

    /// <summary>A scalar's text; anything else is skipped and gives an empty one.</summary>
    private string Text()
    {
        if (_parser.TryConsume<Scalar>(out var scalar))
        {
            return scalar.Value;
        }

        Skip();
        return "";
    }

    private void Skip()
    {
        var depth = 0;
        do
        {
            _token.ThrowIfCancellationRequested();
            depth += _parser.Consume<ParsingEvent>().NestingIncrease;
            if (depth > MostDepth)
            {
                throw Invalid("its index.yaml nests deeper than an index does");
            }
        } while (depth > 0);
    }

    private static PackageSourceException Invalid(string message) =>
        new("invalid", message, "check that the repository in Chart.yaml is a Helm repository");
}
