using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// What a pubspec.lock records of one package: its source (hosted, sdk, path or git), version, and for a hosted one
/// the server's address and the package's name there.
/// </summary>
internal sealed record PubLocked(string Source, string Version, string Name, string Url);

/// <summary>A pubspec.lock read once. A damaged or unreadable file has a <see cref="Problem"/> and finds nothing.</summary>
internal sealed class PubLockFile
{
    private readonly Dictionary<string, PubLocked> _packages = new(StringComparer.Ordinal);

    private PubLockFile(string path) => Path = path;

    /// <summary>Repository-relative path.</summary>
    public string Path { get; }

    /// <summary>Why nothing is read from it, or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Every package it records, transitive ones too, by the name pubspecs use.</summary>
    public IReadOnlyDictionary<string, PubLocked> Packages => _packages;

    public PubLocked? Find(string name) => _packages.GetValueOrDefault(name);

    /// <summary>
    /// Reads the lock file at <paramref name="path"/> from YAML events, straight from disk up to
    /// <see cref="NpmLockFile.MaxBytes"/>; never throws for its content.
    /// </summary>
    public static PubLockFile Read(AnalysisRepository repository, string path)
    {
        PubLockFile file = new(path);
        try
        {
            using var reader = new StreamReader(NpmLockFile.Open(repository, path));
            if (!file.Parse(new Parser(reader)))
            {
                file.Problem = "has no packages section";
            }
        }
        catch (Exception error)
            when (error
                    is YamlException
                        or IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or InvalidOperationException
                        or ArgumentException
            )
        {
            file.Problem = "cannot be read: " + error.Message.Split('\n')[0].Trim();
        }

        if (file.Problem is not null)
        {
            file._packages.Clear();
        }

        return file;
    }

    /// <summary>Whether the document has its packages mapping.</summary>
    private bool Parse(Parser parser)
    {
        var found = false;
        parser.Consume<StreamStart>();
        if (!parser.TryConsume<DocumentStart>(out _) || !parser.Accept<MappingStart>(out _))
        {
            return false;
        }

        foreach (var key in Pubspec.Keys(parser))
        {
            if (key.Value is "packages" && parser.Accept<MappingStart>(out _))
            {
                found = true;
                foreach (var package in Pubspec.Keys(parser).Select(scalar => scalar.Value))
                {
                    if (parser.Accept<MappingStart>(out _))
                    {
                        _packages[package] = Package(parser, package);
                    }
                    else
                    {
                        parser.SkipThisAndNestedEvents();
                    }
                }
            }
            else
            {
                parser.SkipThisAndNestedEvents();
            }
        }
        return found;
    }

    private static PubLocked Package(Parser parser, string key)
    {
        var source = "";
        var version = "";
        var name = key;
        var url = "";
        foreach (var field in Pubspec.Keys(parser).Select(scalar => scalar.Value))
        {
            switch (field)
            {
                case "source":
                    source = Pubspec.Text(parser);
                    break;
                case "version":
                    version = Pubspec.Text(parser);
                    break;
                case "description" when parser.Accept<MappingStart>(out _):
                    foreach (var detail in Pubspec.Keys(parser).Select(scalar => scalar.Value))
                    {
                        if (detail is "name" && Pubspec.Text(parser) is { Length: > 0 } hosted)
                        {
                            name = hosted;
                        }
                        else if (detail is "url")
                        {
                            url = Pubspec.Text(parser);
                        }
                        else if (detail is not "name")
                        {
                            parser.SkipThisAndNestedEvents();
                        }
                    }
                    break;
                default:
                    parser.SkipThisAndNestedEvents();
                    break;
            }
        }
        return new(source, version, name, url);
    }
}
