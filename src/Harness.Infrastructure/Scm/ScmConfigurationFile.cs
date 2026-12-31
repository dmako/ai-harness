using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Harness.Core.Projects;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;
using Harness.Infrastructure.Workspaces;
using Harness.Scm;
using Tomlyn;
using Tomlyn.Model;

namespace Harness.Infrastructure.Scm;

/// <summary>
/// The machine's SCM connections in <c>scm.toml</c> beside the global <c>config.toml</c>: one <c>[scm.&lt;name&gt;]</c>
/// table per SCM with <c>type</c>, <c>url</c>, optional <c>aliases</c> (host names or base URLs that only match
/// remotes, see <see cref="ScmAlias" />) and <c>token_protected</c> (the token encrypted by
/// <see cref="ScmTokenProtector" />) or <c>token_env</c>. A plain <c>token</c> written before tokens were encrypted is
/// still read, and encrypted by the next write. <c>token_expires</c> is when the token expires, as the last test found
/// (a date or "never"); beside <c>token_env</c>, <c>token_expires_for</c> says which value of the variable it is about,
/// by a hash. Writes hold the machine-file lock, go through an owner-only temporary
/// file and replace the file atomically, so a wider-permission file is tightened by the next write.
/// </summary>
public sealed partial class ScmConfigurationFile : IScmConfiguration
{
    public const string FileName = "scm.toml";

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Func<string, string?> _environment;

    public ScmConfigurationFile(string filePath, Func<string, string?>? environment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        _environment = environment ?? Environment.GetEnvironmentVariable;
        Protector = ScmTokenProtector.ForFile(FilePath);
    }

    public string FilePath { get; }

    /// <summary>Encrypts and decrypts the stored tokens, with its key folder beside the file.</summary>
    public ScmTokenProtector Protector { get; }

    /// <summary>The store beside a global configuration file (<c>&lt;dir&gt;/config.toml</c>).</summary>
    public static ScmConfigurationFile ForGlobal(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, FileName));

    /// <summary>The store of the user's global configuration directory.</summary>
    public static ScmConfigurationFile Default() => ForGlobal(ConfigurationPaths.GlobalPath());

    public IReadOnlyList<ScmEntry> List() => Load().Select(View).ToList();

    public ScmEntry? Find(string name)
    {
        var record = Load().FirstOrDefault(entry => Same(entry.Name, name));
        return record is null ? null : View(record);
    }

    public async Task<ScmEntry> AddAsync(ScmEntryInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var url = ScmEntryRules.BaseUrl(input.Address);
        var record = new Record(ScmEntryRules.Name(input.Name), ScmEntryRules.Kind(input.Type), url, null, null, null)
        {
            Aliases = ScmEntryRules.Aliases(input.Aliases, url),
        };
        record = (input.Token, input.TokenEnv) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => throw new ScmConfigurationException(
                "Give either a token or a token environment variable, not both."
            ),
            ({ Length: > 0 } token, _) => record with { Token = ScmEntryRules.Token(token) },
            (_, { Length: > 0 } variable) => record with { TokenEnv = ScmEntryRules.Variable(variable) },
            _ => throw new ScmConfigurationException(
                "A token is required: give it with --token-stdin (or --token), or name an environment variable with --token-env."
            ),
        };
        var saved = await UpdateFileAsync(
                (records, _) =>
                {
                    if (records.Any(entry => Same(entry.Name, record.Name)))
                    {
                        throw new ScmConfigurationException($"An SCM named '{record.Name}' already exists.");
                    }

                    records.Add(record);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return Saved(saved, record.Name);
    }

    public async Task<ScmEntry> UpdateAsync(string name, ScmEntryChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Token is { Length: > 0 } && change.TokenEnv is { Length: > 0 })
        {
            throw new ScmConfigurationException("Give either a token or a token environment variable, not both.");
        }

        Record? updated = null;
        var saved = await UpdateFileAsync(
                (records, choices) =>
                {
                    var index = records.FindIndex(entry => Same(entry.Name, name));
                    if (index < 0)
                    {
                        throw new ScmConfigurationException($"No SCM is named '{name}'.");
                    }

                    var record = records[index];
                    if (change.Rename is { Length: > 0 } rename)
                    {
                        var renamed = ScmEntryRules.Name(rename);
                        if (records.Where((_, other) => other != index).Any(entry => Same(entry.Name, renamed)))
                        {
                            throw new ScmConfigurationException($"An SCM named '{renamed}' already exists.");
                        }

                        // the repositories that chose it keep it under its new name
                        foreach (var repository in choices.Where(choice => Same(choice.Value, record.Name)).ToList())
                        {
                            choices[repository.Key] = renamed;
                        }

                        record = record with { Name = renamed };
                    }

                    if (change.Type is { Length: > 0 } type)
                    {
                        record = record with { Kind = ScmEntryRules.Kind(type) };
                    }

                    if (change.Address is { Length: > 0 } address)
                    {
                        record = record with { Url = ScmEntryRules.BaseUrl(address) };
                    }

                    // checked against the URL as changed, so a new URL cannot equal a kept alias either
                    record = record with
                    {
                        Aliases = ScmEntryRules.Aliases(
                            change.Aliases ?? record.Aliases.Select(alias => alias.Text),
                            record.Url
                        ),
                    };

                    if (
                        change.Token is { Length: > 0 }
                        || change.TokenEnv is { Length: > 0 }
                        || record.Kind != records[index].Kind
                        || record.Url != records[index].Url
                    )
                    {
                        // the date was another token's, or another server's answer
                        record = record with { Expiry = null, ExpiryFor = null };
                    }

                    if (change.Token is { Length: > 0 } token)
                    {
                        record = record with { Token = ScmEntryRules.Token(token), Protected = null, TokenEnv = null };
                    }

                    if (change.TokenEnv is { Length: > 0 } variable)
                    {
                        record = record with
                        {
                            Token = null,
                            Protected = null,
                            TokenEnv = ScmEntryRules.Variable(variable),
                        };
                    }

                    records[index] = record;
                    updated = record;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return Saved(saved, updated!.Name);
    }

    public async Task<ScmEntry> UpdateAliasesAsync(
        string name,
        Func<IReadOnlyList<ScmAlias>, IEnumerable<string>> edit,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(edit);
        Record? updated = null;
        var saved = await UpdateFileAsync(
                (records, _) =>
                {
                    var index = records.FindIndex(entry => Same(entry.Name, name));
                    if (index < 0)
                    {
                        throw new ScmConfigurationException($"No SCM is named '{name}'.");
                    }

                    var record = records[index];
                    updated = records[index] = record with
                    {
                        Aliases = ScmEntryRules.Aliases(edit(record.Aliases).ToList(), record.Url),
                    };
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return Saved(saved, updated!.Name);
    }

    public async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        var removed = false;
        await UpdateFileAsync(
                (records, choices) =>
                {
                    removed = records.RemoveAll(entry => Same(entry.Name, name)) > 0;
                    // the repositories that chose it go back to matching their remotes
                    foreach (var repository in choices.Where(choice => Same(choice.Value, name)).ToList())
                    {
                        choices.Remove(repository.Key);
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        return removed;
    }

    public async Task RecordExpiryAsync(
        ScmConnection connection,
        ScmTokenExpiry expiry,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(expiry);
        if (
            Load().Find(entry => Same(entry.Name, connection.Endpoint.Name)) is not { } known
            || !IsFor(known, connection)
            || KnownExpiry(known, connection.Token) == expiry
        )
        {
            return;
        }

        await UpdateFileAsync(
                (records, _) =>
                {
                    // looked at again under the lock: the token may have been replaced since the test
                    var index = records.FindIndex(entry => Same(entry.Name, connection.Endpoint.Name));
                    if (index >= 0 && IsFor(records[index], connection))
                    {
                        records[index] = records[index] with
                        {
                            Expiry = expiry,
                            ExpiryFor = records[index].TokenEnv is null ? null : Fingerprint(connection.Token),
                        };
                    }
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>The stored expiry, unless it was read for another value of the record's environment variable.</summary>
    private static ScmTokenExpiry? KnownExpiry(Record record, string? token) =>
        record.TokenEnv is null || (token is { Length: > 0 } && record.ExpiryFor == Fingerprint(token))
            ? record.Expiry
            : null;

    /// <summary>
    /// Tells two values of an environment variable apart without storing either: half of a SHA-256, from which a random
    /// token cannot be found.
    /// </summary>
    private static string Fingerprint(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Utf8.GetBytes("harness scm token " + token)).AsSpan(0, 16));

    public string? ChoiceFor(string repository)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        return LoadAll().Choices.GetValueOrDefault(PhysicalKey(repository));
    }

    public async Task SetChoiceAsync(string repository, string? name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        var key = PhysicalKey(repository);
        await UpdateFileAsync(
                (records, choices) =>
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        choices.Remove(key);
                        return;
                    }

                    var record = records.FirstOrDefault(entry => Same(entry.Name, name.Trim()))
                        ?? throw new ScmConfigurationException(
                            $"No SCM is named '{name.Trim()}' (configured: "
                                + (records.Count is 0 ? "none" : string.Join(", ", records.Select(entry => entry.Name)))
                                + ")."
                        );
                    choices[key] = record.Name;
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>A stored repository key as written: a full path without a trailing separator.</summary>
    private static string RepositoryKey(string repository) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));

    /// <summary>
    /// The key of a repository named by a caller: its common git directory in its physical, on-disk spelling, the way
    /// <see cref="GitRepository" /> reports it, so a path through a symbolic link (macOS's /var for /private/var, a
    /// linked checkout) or in another case on Windows names the same repository. A directory that cannot be resolved
    /// keeps its full path.
    /// </summary>
    private static string PhysicalKey(string repository)
    {
        var full = RepositoryKey(repository);
        try
        {
            return Directory.Exists(full)
                ? Path.TrimEndingDirectorySeparator(GitRepository.PhysicalDirectory(full))
                : full;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return full;
        }
    }

    public ScmConnection Resolve(string name)
    {
        var record = Load().FirstOrDefault(entry => Same(entry.Name, name))
            ?? throw new ScmConfigurationException($"No SCM is named '{name}'.");
        var token = Token(record); // throws, naming the fix, when a stored token cannot be decrypted
        if (token is { Length: > 0 })
        {
            return new ScmConnection(Endpoint(record), token);
        }

        var missing = record.TokenEnv is { } variable
            ? $"SCM '{record.Name}' reads its token from the environment variable {variable}, which is not set."
            : $"SCM '{record.Name}' has no token; set one with 'harness scm set {record.Name} --token-stdin'.";
        throw new ScmConfigurationException(missing);
    }

    public ScmFileState Inspect()
    {
        var (keysExist, keysOwnerOnly, keysDetail) = Protector.Inspect();
        if (!File.Exists(FilePath))
        {
            return new ScmFileState(
                FilePath,
                false,
                "",
                null,
                "",
                Protector.KeyDirectory,
                keysExist,
                keysOwnerOnly,
                keysDetail
            );
        }

        var error = "";
        try
        {
            _ = Load();
        }
        catch (ScmConfigurationException exception)
        {
            error = exception.Message;
        }

        var (ownerOnly, detail) = Permissions(FilePath);
        return new ScmFileState(
            FilePath,
            true,
            error,
            ownerOnly,
            detail,
            Protector.KeyDirectory,
            keysExist,
            keysOwnerOnly,
            keysDetail
        );
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private ScmEntry View(Record record)
    {
        string? token;
        string? error = null;
        try
        {
            token = Token(record);
        }
        catch (ScmConfigurationException exception)
        {
            (token, error) = (null, exception.Message);
        }

        return new ScmEntry(
            Endpoint(record),
            record.TokenEnv is null ? ScmTokenSource.Stored : ScmTokenSource.Environment,
            record.TokenEnv,
            ScmTokens.Mask(token),
            token is { Length: > 0 },
            record is { TokenEnv: null, Protected: null, Token: not null },
            error,
            KnownExpiry(record, token)
        );
    }

    /// <summary>The token a call would use: the variable's value, the plain token, or the stored one decrypted.</summary>
    private string? Token(Record record) =>
        record switch
        {
            { TokenEnv: { } variable } => _environment(variable)?.Trim(),
            { Token: { } plain } => plain,
            { Protected: { } payload } => Protector.Unprotect(payload, record.Name),
            _ => null,
        };

    private static ScmEndpoint Endpoint(Record record) =>
        new(record.Name, record.Kind, record.Url) { Aliases = record.Aliases };

    private List<Record> Load() => LoadAll().Records;

    /// <summary>The SCMs, and the SCM chosen per repository (keyed by common git directory, as paths compare).</summary>
    private (List<Record> Records, Dictionary<string, string> Choices) LoadAll()
    {
        string text;
        try
        {
            text = StorageFiles.ReadText(FilePath, Utf8);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return ([], new Dictionary<string, string>(PathIdentity.Comparer));
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new ScmConfigurationException($"Cannot read {FilePath}: {exception.Message}", exception);
        }

        return Parse(text);
    }

    private (List<Record> Records, Dictionary<string, string> Choices) Parse(string text)
    {
        TomlTable document;
        try
        {
            document = TomlSerializer.Deserialize(text, ConfigurationTomlContext.Default.TomlTable)!;
        }
        catch (Exception exception) when (exception is TomlException or InvalidOperationException or FormatException)
        {
            // Tomlyn's messages quote source positions, not values; still keep them short.
            throw new ScmConfigurationException(
                $"{FilePath} is not valid TOML: {FirstLine(exception.Message)}",
                exception
            );
        }

        List<Record> records = [];
        if (document.TryGetValue("scm", out var section))
        {
            if (section is not TomlTable tables)
            {
                throw new ScmConfigurationException($"{FilePath}: 'scm' must be a table of [scm.<name>] tables.");
            }

            foreach (var (name, value) in tables)
            {
                records.Add(ParseEntry(name, value as TomlTable));
                if (records.Count(entry => Same(entry.Name, name)) > 1)
                {
                    throw new ScmConfigurationException($"{FilePath}: the SCM name '{name}' appears twice.");
                }
            }
        }

        return (records, ParseChoices(document));
    }

    /// <summary>
    /// The <c>[project."&lt;common git dir&gt;"]</c> tables: the SCM chosen for each repository on this machine. A
    /// choice naming no configured SCM is kept, so resolution can report it instead of silently matching another.
    /// </summary>
    private Dictionary<string, string> ParseChoices(TomlTable document)
    {
        var choices = new Dictionary<string, string>(PathIdentity.Comparer);
        if (!document.TryGetValue("project", out var section))
        {
            return choices;
        }

        if (section is not TomlTable projects)
        {
            throw new ScmConfigurationException(
                $"{FilePath}: 'project' must be a table of [project.\"<repository>\"] tables."
            );
        }

        foreach (var (repository, value) in projects)
        {
            if (value is not TomlTable table || !table.TryGetValue("scm", out var name) || name is not string chosen)
            {
                throw new ScmConfigurationException(
                    $"{FilePath}: [project.\"{repository}\"] must have scm = \"<name>\"."
                );
            }

            if (chosen.Trim().Length > 0)
            {
                choices[RepositoryKey(repository)] = chosen.Trim();
            }
        }

        return choices;
    }

    private Record ParseEntry(string name, TomlTable? table)
    {
        string Where(string message) => $"{FilePath}: [scm.{name}] {message}";
        if (table is null)
        {
            throw new ScmConfigurationException(Where("must be a table."));
        }

        string? Text(string key) =>
            table.TryGetValue(key, out var value)
                ? value as string ?? throw new ScmConfigurationException(Where($"'{key}' must be a string."))
                : null;
        string? Stored(string key) => table.TryGetValue(key, out var value) ? value as string : null;
        IReadOnlyList<string>? Texts(string key) =>
            table.TryGetValue(key, out var value) switch
            {
                false => null,
                true when value is TomlArray items && items.All(item => item is string) => [.. items.Cast<string>()],
                true => throw new ScmConfigurationException(Where($"'{key}' must be an array of strings.")),
            };
        try
        {
            var token = Text("token");
            var encrypted = Text("token_protected");
            var variable = Text("token_env");
            var payload = string.IsNullOrWhiteSpace(encrypted) ? null : encrypted.Trim();
            var url = ScmEntryRules.BaseUrl(Text("url") ?? throw new ScmConfigurationException("'url' is missing."));
            return new Record(
                ScmEntryRules.Name(name),
                ScmEntryRules.Kind(Text("type") ?? throw new ScmConfigurationException("'type' is missing.")),
                url,
                // an encrypted token wins over a plain one left beside it; the next write drops the plain one
                payload is null
                && !string.IsNullOrWhiteSpace(token)
                    ? token.Trim()
                    : null,
                string.IsNullOrWhiteSpace(variable) ? null : ScmEntryRules.Variable(variable.Trim()),
                payload
            )
            {
                Aliases = ScmEntryRules.Aliases(Texts("aliases"), url),
                // harness stores it only beside these two: next to a plain token it is a replaced token's. A value it
                // cannot read is an unknown date, not a broken file.
                Expiry =
                    payload is not null || !string.IsNullOrWhiteSpace(variable)
                        ? ScmTokenExpiry.Parse(Stored("token_expires"))
                        : null,
                ExpiryFor = Stored("token_expires_for"),
            };
        }
        catch (ScmConfigurationException exception)
            when (!exception.Message.StartsWith(FilePath, StringComparison.Ordinal))
        {
            throw new ScmConfigurationException(Where(exception.Message), exception);
        }
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();

    /// <summary>
    /// Applies an edit to the SCMs and the repositories' choices under the lock and writes the file; returns the
    /// records as saved (tokens encrypted).
    /// </summary>
    private async Task<List<Record>> UpdateFileAsync(
        Action<List<Record>, Dictionary<string, string>> edit,
        CancellationToken cancellationToken
    )
    {
        await using var lease = await LockAsync(cancellationToken).ConfigureAwait(false);
        var (records, choices) = LoadAll();
        edit(records, choices);
        await WriteAsync(records, choices, cancellationToken).ConfigureAwait(false);
        return records;
    }

    /// <summary>
    /// The lock every write holds. A token's renewal can hold it for longer than others wait for it: they fail, with
    /// nothing changed.
    /// </summary>
    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        StorageFiles.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        try
        {
            return await AtomicMachineFile.LockAsync(FilePath + ".lock", cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            throw new ScmConfigurationException(
                $"{FilePath} is being changed by another harness process, perhaps renewing a token; nothing was changed. "
                    + $"Try again in a minute. ({FirstLine(exception.Message)})",
                exception
            );
        }
    }

    /// <summary>
    /// Replaces the file, under the lock, and leaves <paramref name="records" /> as saved (tokens encrypted).
    /// </summary>
    private async Task WriteAsync(
        List<Record> records,
        Dictionary<string, string> choices,
        CancellationToken cancellationToken
    )
    {
        // every stored token leaves this method encrypted, the ones read in plain text included; under the lock, so
        // only one process at a time may create the first key. A write also tightens a key folder others could open.
        if (records.Any(record => record.TokenEnv is null && (record.Token ?? record.Protected) is not null))
        {
            Protector.EnsureKeyDirectory();
        }

        for (var index = 0; index < records.Count; index++)
        {
            if (records[index] is { TokenEnv: null, Protected: null, Token: { } plain })
            {
                records[index] = records[index] with { Protected = Protector.Protect(plain) };
            }
        }

        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (new FileStream(temporary, options))
            { /* Created empty and restricted below before any token is written. */
            }

            PrivateExportFiles.OwnerOnly(temporary);
            await File.WriteAllBytesAsync(temporary, Utf8.GetBytes(Render(records, choices)), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            StorageFiles.Replace(temporary, FilePath);
            PrivateExportFiles.OwnerOnly(FilePath);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>A record as saved: encrypted, with its plain token still in hand, so showing it decrypts nothing.</summary>
    private ScmEntry Saved(List<Record> records, string name) => View(records.First(entry => Same(entry.Name, name)));

    internal static string Render(IEnumerable<Record> records, IReadOnlyDictionary<string, string>? choices = null)
    {
        var builder = new StringBuilder();
        builder.Append(
            "# harness SCM connections, written by 'harness scm' and harness ui.\n"
                + "# Tokens are encrypted with the keys in scm-keys/ beside this file: back up and move both together.\n"
                + "# Keep it private (readable only by you) and out of repositories.\n"
        );
        foreach (var record in records)
        {
            builder.Append(CultureInfo.InvariantCulture, $"\n[scm.{Key(record.Name)}]\n");
            builder.Append(CultureInfo.InvariantCulture, $"type = {Quote(ScmKinds.Name(record.Kind))}\n");
            builder.Append(CultureInfo.InvariantCulture, $"url = {Quote(record.Url.AbsoluteUri.TrimEnd('/'))}\n");
            if (record.Aliases.Count > 0)
            {
                builder.Append(
                    CultureInfo.InvariantCulture,
                    $"aliases = [{string.Join(", ", record.Aliases.Select(alias => Quote(alias.Text)))}]\n"
                );
            }

            if (record.TokenEnv is { } variable)
            {
                builder.Append(CultureInfo.InvariantCulture, $"token_env = {Quote(variable)}\n");
            }
            else if (record.Protected is { } payload)
            {
                builder.Append(CultureInfo.InvariantCulture, $"token_protected = {Quote(payload)}\n");
            }
            else if (record.Token is not null)
            {
                throw new InvalidOperationException(
                    $"SCM '{record.Name}': a token must be encrypted before it is written."
                );
            }

            if (record.Expiry is { } expiry)
            {
                builder.Append(CultureInfo.InvariantCulture, $"token_expires = {Quote(expiry.ToString())}\n");
                if (record.ExpiryFor is { } value)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"token_expires_for = {Quote(value)}\n");
                }
            }
        }

        // the SCM chosen per repository on this machine ('harness scm use', harness ui)
        foreach (
            var (repository, name) in (choices ?? new Dictionary<string, string>()).OrderBy(
                choice => choice.Key,
                StringComparer.Ordinal
            )
        )
        {
            builder.Append(CultureInfo.InvariantCulture, $"\n[project.{Quote(repository)}]\n");
            builder.Append(CultureInfo.InvariantCulture, $"scm = {Quote(name)}\n");
        }

        return builder.ToString();
    }

    private static string Key(string name) => name.Contains('.', StringComparison.Ordinal) ? Quote(name) : name;

    private static string Quote(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var character in value)
        {
            builder.Append(
                character switch
                {
                    '"' => "\\\"",
                    '\\' => "\\\\",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    _ when char.IsControl(character) => string.Create(
                        CultureInfo.InvariantCulture,
                        $"\\u{(int)character:X4}"
                    ),
                    _ => character.ToString(),
                }
            );
        }

        return builder.Append('"').ToString();
    }

    /// <summary>Whether only the current user may read the file (or folder), and what else may when not.</summary>
    internal static (bool? OwnerOnly, string Detail) Permissions(string path, bool directory = false)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                const UnixFileMode Others =
                    UnixFileMode.GroupRead
                    | UnixFileMode.GroupWrite
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead
                    | UnixFileMode.OtherWrite
                    | UnixFileMode.OtherExecute;
                var want = directory ? "700" : "600";
                return (mode & Others) is 0
                    ? (true, "")
                    : (false, $"mode {Convert.ToString((int)mode, 8)} lets group or others access it (want {want})");
            }

            var others = OtherWindowsAccounts(path, directory);
            return others.Count is 0 ? (true, "") : (false, "also readable by " + string.Join(", ", others));
        }
        catch (Exception exception)
            when (exception
                    is IOException
                        or UnauthorizedAccessException
                        or InvalidOperationException
                        or PlatformNotSupportedException
            )
        {
            return (null, "cannot read its permissions: " + exception.Message);
        }
    }

    /// <summary>The accounts other than the current user that the file's ACL allows any access.</summary>
    [SupportedOSPlatform("windows")]
    private static List<string> OtherWindowsAccounts(string path, bool directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User;
        List<string> others = [];
        FileSystemSecurity security = directory
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        foreach (
            var rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
        )
        {
            if (rule.AccessControlType is AccessControlType.Allow && rule.IdentityReference != user)
            {
                others.Add(Account(rule.IdentityReference));
            }
        }

        return others.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static string Account(IdentityReference identity)
    {
        try
        {
            return identity.Translate(typeof(NTAccount)).Value;
        }
        catch (Exception exception) when (exception is IdentityNotMappedException or SystemException)
        {
            return identity.Value;
        }
    }

    /// <param name="Token">The token in plain text: just entered, or read from a file written before encryption.</param>
    /// <param name="Protected">The token as stored, encrypted by <see cref="ScmTokenProtector" />.</param>
    internal sealed record Record(
        string Name,
        ScmKind Kind,
        Uri Url,
        string? Token,
        string? TokenEnv,
        string? Protected
    )
    {
        /// <summary>The aliases, validated and normalised.</summary>
        public IReadOnlyList<ScmAlias> Aliases { get; init; } = [];

        /// <summary>When the token expires; null when unknown.</summary>
        public ScmTokenExpiry? Expiry { get; init; }

        /// <summary>The environment variable's value <see cref="Expiry" /> is about, as a fingerprint.</summary>
        public string? ExpiryFor { get; init; }
    }
}
