using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Projects;
using Harness.Core.Providers;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

/// <summary>The repository's project in the provider's index: found once, remembered and checked (TASK-0323).</summary>
public partial class GenericMcpProvider
{
    private readonly Regex? _unknownProject;
    private string _project = "";

    private async Task<string> ResolveProjectAsync(CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _project);
        if (cached.Length > 0)
        {
            return cached;
        }

        var remembered = _configuration.Resolve!.Check is null ? "" : ProjectNames?.Recall(Name, _canonicalRoot) ?? "";
        if (remembered.Length > 0)
        {
            if (await IsThisProjectAsync(remembered, cancellationToken).ConfigureAwait(false))
            {
                Volatile.Write(ref _project, remembered);
                return remembered;
            }

            ProjectNames?.Forget(Name, _canonicalRoot);
        }

        string[]? roots =
            _configuration.Resolve.IndexNames is ResolveMapping.NamedByRoot ? [_root, _canonicalRoot] : null;
        var fingerprint = _notIndexed is null ? "" : NotIndexedMemo.Fingerprint(Identity(), IndexDirectory(), roots);
        if (remembered.Length is 0)
        {
            // Said before the name was found, it says nothing of an index that was there since.
            RefuseNotKnown(fingerprint);
        }

        var name = await FindProjectAsync(cancellationToken).ConfigureAwait(false);
        if (name.Length is 0)
        {
            throw NotKnown(fingerprint);
        }

        Volatile.Write(ref _project, name);
        _notIndexed?.Forget(Name, _canonicalRoot);
        if (_configuration.Resolve.Check is not null)
        {
            ProjectNames?.Remember(Name, _canonicalRoot, name);
        }

        return name;
    }

    /// <summary>
    /// Whether the remembered name still is this repository's in the index: the provider says the project's root. Any
    /// other answer (it is gone, it is another repository's, an older server knows no such call) has the project found
    /// again.
    /// </summary>
    private async Task<bool> IsThisProjectAsync(string name, CancellationToken cancellationToken)
    {
        var check = _configuration.Resolve!.Check!;
        try
        {
            var result = await ReportedAsync(
                    "project.check",
                    name,
                    _supervisor.CallToolAsync(
                        check.Tool,
                        McpMapping.Arguments(
                            check.Args,
                            new Dictionary<string, string> { ["root"] = _root, ["project"] = name }
                        ),
                        cancellationToken
                    ),
                    // the index was removed or renamed: nothing is broken, the project is found again
                    result => _unknownProject?.IsMatch(McpMapping.Text(result)) is true
                )
                .ConfigureAwait(false);
            return result.IsError is not true
                && IsThisRoot(McpMapping.String(McpMapping.Lookup(McpMapping.Body(result), check.Match)));
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (IOException) when (_supervisor.Health().State is "ready")
        {
            // The server refused the call and still runs; one that failed fails the question, and the name stays.
            return false;
        }
    }

    /// <summary>The provider may record another spelling of the same path (C:/ for c:\ on Windows).</summary>
    private bool IsThisRoot(string root) =>
        root.Length > 0 && string.Equals(Canonical(root), _canonicalRoot, PathIdentity.Comparison);

    /// <summary>The project's name in the provider's list of all of them; "" when it is not there.</summary>
    private async Task<string> FindProjectAsync(CancellationToken cancellationToken)
    {
        var mapping = _configuration.Resolve!;
        var result = await ReportedAsync(
                "project.resolve",
                _root,
                _supervisor.CallToolAsync(
                    mapping.Tool,
                    McpMapping.Arguments(mapping.Args, new Dictionary<string, string> { ["root"] = _root }),
                    cancellationToken
                )
            )
            .ConfigureAwait(false);
        if (result.IsError is true)
        {
            throw McpMapping.ToolError(Name, mapping.Tool, result);
        }

        return McpMapping
            .Collect(McpMapping.Body(result), mapping.Items)
            .Entries.Where(entry => IsThisRoot(McpMapping.String(entry.Field(mapping.Match))))
            .Select(entry => McpMapping.String(entry.Field(mapping.Value)))
            .FirstOrDefault(name => name.Length > 0)
            ?? "";
    }

    /// <summary>A remembered 'not known' spares starting the provider only to hear it again (TASK-0103).</summary>
    private void RefuseNotKnown(string fingerprint)
    {
        if (_notIndexed?.Recall(Name, _canonicalRoot, fingerprint) is { } remembered)
        {
            var since = remembered.At.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            var note =
                $"{remembered.Message} (answered {since}; asked again once its index or configuration changes, or after a day)";
            throw new ProviderNotIndexedException(note, Failure("", note, remembered.Fix));
        }
    }

    private ProviderNotIndexedException NotKnown(string fingerprint)
    {
        var message = _linked
            ? $"this worktree is not indexed by {Name} ({_root}); live providers answered"
            : $"this repository is not known to {Name} ({_root})";
        var worktreeFix = _configuration.IndexWorktrees
            ? "run 'harness sync' here to index it"
            : $"to index worktrees too, set providers.{Name}.index_worktrees = true and run 'harness sync' here";
        var fix = _linked
            ? worktreeFix
            : _configuration.Resolve!.Fix.Replace("{root}", _root, StringComparison.Ordinal);
        _notIndexed?.Remember(Name, _canonicalRoot, fingerprint, message, fix);
        return new(message, Failure("", message, fix));
    }

    /// <summary>Whether the answer says the provider does not know the project it was asked about.</summary>
    private bool ProjectIsUnknown(ProviderResult result) =>
        result is { Error: { } error, Skipped: false }
        && Volatile.Read(ref _project).Length > 0
        && _unknownProject?.IsMatch(error is ProviderException provider ? provider.Detail : error.Message) is true;

    private void ForgetProject()
    {
        Volatile.Write(ref _project, "");
        ProjectNames?.Forget(Name, _canonicalRoot);
    }

    /// <summary>What decides whether the provider can know this repository: how it starts and how it is asked.</summary>
    private string Identity()
    {
        var text = new StringBuilder()
            .Append(_configuration.Command)
            .Append('\n')
            .AppendJoin('\u001f', _configuration.Args)
            .Append('\n')
            .Append(_configuration.Dir)
            .Append('\n')
            .Append(_configuration.IndexWorktrees)
            .Append('\n');
        if (_configuration.Resolve is { } resolve)
        {
            text.Append(resolve.Tool).Append('\n').Append(resolve.Items).Append('\n').Append(resolve.Match);
            text.Append('\n').Append(resolve.Value).Append('\n').AppendJoin('\u001f', resolve.Index).Append('\n');
            Arguments(text, resolve.Args);
        }

        if (_configuration.Refresh is { } refresh)
        {
            text.Append(refresh.Tool).Append('\n').Append(refresh.Skip).Append('\n');
            Arguments(text, refresh.Args);
        }

        return text.ToString();

        static void Arguments(StringBuilder text, Dictionary<string, JsonElement> args)
        {
            foreach (var pair in args.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                text.Append(pair.Key).Append('=').Append(pair.Value.GetRawText()).Append('\n');
            }
        }
    }

    /// <summary>The first configured index directory that is set (<c>$NAME</c> an environment variable, <c>~</c> home).</summary>
    private string? IndexDirectory()
    {
        foreach (var entry in _configuration.Resolve?.Index ?? [])
        {
            var value = entry.StartsWith('$', StringComparison.Ordinal) ? Variable(entry[1..]) : entry;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal))
            {
                var home = Variable("HOME") is { Length: > 0 } set
                    ? set
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                value = Path.Combine(home, value.Length > 2 ? value[2..] : "");
            }

            return Path.GetFullPath(value);
        }

        return null;
    }

    private string? Variable(string name) =>
        _environment.TryGetValue(name, out var value) && value is not null
            ? value
            : Environment.GetEnvironmentVariable(name);
}
