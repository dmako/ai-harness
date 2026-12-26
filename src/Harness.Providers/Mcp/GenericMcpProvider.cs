using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Memory;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Core.Telemetry;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

public partial class GenericMcpProvider
    : IVersionedProvider,
        IProviderWarmup,
        IProviderWake,
        IProviderCallSource,
        IComplexityProvider
{
    private readonly ProviderConfiguration _configuration;
    private readonly IProviderProcessFactory _factory;
    private readonly SharedServerOptions? _shared;
    private readonly string _root;
    private readonly string _canonicalRoot;
    private readonly bool _linked;
    private readonly McpSupervisor _supervisor;
    private readonly Dictionary<string, Plan> _plans;
    private readonly Dictionary<string, CapabilityMapping> _walks;
    private readonly Dictionary<string, string?> _environment;
    private readonly NotIndexedMemo? _notIndexed;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private Loaded? _loaded;
    private string _project = "";

    /// <summary>A walk asks for this many answers per hop; more would only be cut by the walk's own limit.</summary>
    private const int WalkLimit = 200;

    /// <summary>The most calls one walk makes, so a wide fan-out cannot keep a search busy.</summary>
    private const int WalkCalls = ProviderLimits.WalkCalls;

    public GenericMcpProvider(
        string name,
        ProviderConfiguration configuration,
        string root,
        IProviderProcessFactory factory,
        IReadOnlyDictionary<string, string?>? environment = null,
        McpRestartPolicy? policy = null,
        TimeProvider? timeProvider = null,
        bool? linkedWorktree = null,
        NotIndexedMemo? notIndexed = null
    )
    {
        Name = name;
        _configuration = configuration;
        _factory = factory;
        _notIndexed = notIndexed;
        _root = Path.GetFullPath(root);
        _canonicalRoot = Canonical(_root);
        _linked = linkedWorktree ?? IsLinked(_root);
        _environment = ProcessEnvironment(environment, configuration.Env, _root);
        _shared = configuration.Shared ? SharedOptions(name, configuration, _root, _environment) : null;
        _walks = configuration
            .Capabilities.Where(pair => pair.Value.Walk.Length > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        _plans = configuration
            .Capabilities.Where(pair => pair.Value.Walk.Length is 0)
            .ToDictionary(
                pair => pair.Key,
                pair => new Plan(
                    new[] { pair.Value }
                        .Concat(pair.Value.Chain)
                        .Select(mapping => new Call(
                            mapping,
                            Pattern(mapping.Pattern),
                            Pattern(mapping.Miss),
                            mapping.Pattern.Length > 0 ? Pattern(mapping.Truncated) : null
                        ))
                        .ToArray(),
                    pair.Value.Combine.Length is 0 ? "first" : pair.Value.Combine
                ),
                StringComparer.Ordinal
            );
        _supervisor = new(
            factory,
            new(
                name,
                new(configuration.Command, configuration.Args)
                {
                    WorkingDirectory = configuration.Dir is "project" ? _root : "",
                    Environment = _environment,
                    Shared = _shared,
                }
            )
            {
                CallTimeout =
                    configuration.TimeoutMs > 0
                        ? TimeSpan.FromMilliseconds(configuration.TimeoutMs)
                        : TimeSpan.FromSeconds(30),
            },
            policy,
            timeProvider
        );
        _supervisor.Restarted = LoadOnRestart;
    }

    public string Name { get; }
    public string ServerVersion => _supervisor.ServerVersion;

    /// <summary>Where loads, slow calls and failures about a limit are recorded (TASK-0243); none when null.</summary>
    public ProviderObservations? Observations { get; init; }

    private Action<ProviderResult, ProviderRequest>? _callObserver;

    public void SetCallObserver(Action<ProviderResult, ProviderRequest>? observer) =>
        Volatile.Write(ref _callObserver, observer);

    /// <summary>
    /// A call harness makes itself, reported to the call observer as <c>harness:</c><paramref name="kind"/> with
    /// <paramref name="query"/> (TASK-0265): its duration, answer size and failure.
    /// </summary>
    private async Task<CallToolResult> ReportedAsync(string kind, string query, Task<CallToolResult> call)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var result = await call.ConfigureAwait(false);
            var text = McpMapping.Text(result);
            Report(
                kind,
                query,
                started,
                result.IsError is true ? text : "",
                false,
                Encoding.UTF8.GetByteCount(text),
                held: Held(result)
            );
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Report(kind, query, started, error.Message, error is TimeoutException, 0);
            throw;
        }
    }

    private void Report(
        string kind,
        string query,
        long started,
        string error,
        bool timedOut,
        int bytes,
        IReadOnlyList<ProviderItem>? items = null,
        bool truncated = false,
        TimeSpan held = default
    )
    {
        if (Volatile.Read(ref _callObserver) is not { } observer)
        {
            return;
        }

        var capability = ProviderCallResults.Internal + kind;
        try
        {
            observer(
                new ProviderResult
                {
                    Provider = Name,
                    Capability = capability,
                    Items = items ?? [],
                    Truncated = truncated,
                    Latency = System.Diagnostics.Stopwatch.GetElapsedTime(started) - held,
                    Held = held,
                    Bytes = bytes,
                    TimedOut = timedOut,
                    Error = error.Length > 0 ? new InvalidOperationException(error) : null,
                },
                new ProviderRequest(capability, query)
            );
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Statistics never fail the call they describe.
        }
    }

    /// <summary>A tool call, its duration and failure recorded when <see cref="ProviderObservations.Worth"/>.</summary>
    private async Task<CallToolResult> ObservedAsync(string tool, Task<CallToolResult> call)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var result = await call.ConfigureAwait(false);
            Observe(tool, started, result.IsError is true ? McpMapping.Text(result) : "", false, Held(result));
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Observe(tool, started, error.Message, error is TimeoutException);
            throw;
        }
    }

    private void Observe(string tool, long started, string error, bool timedOut, TimeSpan held = default)
    {
        if (Observations is null)
        {
            return;
        }

        var observed = new ProviderObservedCall(
            DateTimeOffset.UtcNow,
            tool,
            (long)(System.Diagnostics.Stopwatch.GetElapsedTime(started) - held).TotalMilliseconds,
            error.Length is 0 && !timedOut,
            timedOut,
            error
        );
        if (ProviderObservations.Worth(observed, tool == _configuration.Load?.Tool))
        {
            Observations.Record(Name, _root, observed);
        }
    }

    public static IProvider Build(
        string name,
        ProviderConfiguration configuration,
        string root,
        IProviderProcessFactory factory,
        IReadOnlyDictionary<string, string?>? environment = null,
        McpRestartPolicy? policy = null,
        TimeProvider? timeProvider = null,
        bool? linkedWorktree = null,
        NotIndexedMemo? notIndexed = null,
        ProviderObservations? observations = null,
        ProviderWorkspaces? workspaces = null
    ) =>
        configuration.Refresh is null
            ? new GenericMcpProvider(
                name,
                configuration,
                root,
                factory,
                environment,
                policy,
                timeProvider,
                linkedWorktree,
                notIndexed
            )
            {
                Observations = observations,
                Workspaces = workspaces,
            }
            : new Refreshing(
                name,
                configuration,
                root,
                factory,
                environment,
                policy,
                timeProvider,
                linkedWorktree,
                notIndexed
            )
            {
                Observations = observations,
                Workspaces = workspaces,
            };

    public IReadOnlyList<CapabilityInfo> Capabilities() =>
        _plans
            .Select(pair => (pair.Key, Plan: pair.Value))
            .Concat(
                _walks
                    .Where(pair => _plans.ContainsKey(pair.Value.Walk))
                    .Select(pair => (pair.Key, Plan: _plans[pair.Value.Walk]))
            )
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new CapabilityInfo(
                pair.Key,
                Name,
                "medium",
                "medium",
                _configuration.Freshness is "indexed" ? "indexed" : "live",
                Core.Providers.Capabilities.IsPackage(pair.Key) ? "external" : "project",
                pair.Plan.Calls[0].Mapping.Evidence
            ))
            .ToArray();

    /// <summary>The server's environment: harness's own for providers, then the pack's env with {root} filled in.</summary>
    private static Dictionary<string, string?> ProcessEnvironment(
        IReadOnlyDictionary<string, string?>? environment,
        IReadOnlyDictionary<string, string> env,
        string root
    )
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in environment ?? new Dictionary<string, string?>())
        {
            result[key] = value;
        }

        foreach (var (key, value) in env)
        {
            result[key] = value.Replace("{root}", root, StringComparison.Ordinal);
        }

        return result;
    }

    public async ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default)
    {
        if (!probe)
        {
            return _supervisor.Health();
        }

        if (StoppedSharedServer() is { } stopped)
        {
            return stopped;
        }

        try
        {
            var client = await _supervisor.ClientAsync(cancellationToken).ConfigureAwait(false);
            var tools = (await client.ListToolsAsync(cancellationToken).ConfigureAwait(false))
                .Select(tool => tool.Name)
                .ToHashSet(StringComparer.Ordinal);
            var missing = _plans
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .SelectMany(pair =>
                    pair.Value.Calls.Where(call => !tools.Contains(call.Mapping.Tool))
                        .Select(call => pair.Key + " -> " + call.Mapping.Tool)
                )
                .Concat(_configuration.Load is { } load && !tools.Contains(load.Tool) ? ["load -> " + load.Tool] : [])
                .ToArray();
            if (missing.Length > 0)
            {
                return new(
                    "degraded",
                    "mapped tools not offered by the server: " + string.Join(", ", missing),
                    "correct providers." + Name + ".capabilities.<capability>.tool in the harness config"
                );
            }

            var health = _supervisor.Health();
            var detail =
                health.Detail
                + string.Create(CultureInfo.InvariantCulture, $"; {_plans.Count} capability mapping(s) verified");
            if (_configuration.Resolve is not null)
            {
                detail += "; project " + await ResolveProjectAsync(cancellationToken).ConfigureAwait(false);
            }

            return health with
            {
                Detail = detail,
            };
        }
        catch (ProviderNotIndexedException error)
        {
            // Nothing is wrong with the provider: it runs, only this repository is not in its index (TASK-0324).
            return new("not_indexed", error.Message, error.Fix);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new(
                "unavailable",
                CredentialRedactor.Redact(error.Message),
                CodebaseMemoryRuntime.HintFor(
                    error.Message,
                    "check that the configured command starts on its own and speaks MCP over stdio"
                )
            );
        }
    }

    public async Task<ProviderResult> ExecuteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken = default
    )
    {
        if (_walks.TryGetValue(request.Capability, out var walk))
        {
            return await WalkAsync(request, walk, cancellationToken).ConfigureAwait(false);
        }

        return await AskAsync(request, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What every question's calls need first: the project resolved and the workspace loaded, as the values
    /// <c>{project}</c> and <c>{load}</c>; or the result of a question that is not asked or cannot be.
    /// </summary>
    private async Task<(Dictionary<string, string> Values, ProviderResult? Result)> PrepareAsync(
        ProviderRequest request,
        CancellationToken cancellationToken
    )
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        if (
            request.Capability is Core.Providers.Capabilities.ArchDeadCode
            && _configuration.Load is not null
            && Volatile.Read(ref _loaded) is null
            && !await HoldsWorkspaceAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            // Dead code is asked only of a server that holds the workspace, as complexity is (TASK-0274).
            return (
                values,
                new()
                {
                    Skipped = true,
                    Error = Failure("", "no running server holds the workspace; a later sync reads the dead code"),
                }
            );
        }

        if (_configuration.Resolve is not null)
        {
            values["project"] = await ResolveProjectAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_configuration.Load is { } load)
        {
            try
            {
                values["load"] = await LoadAsync(load, cancellationToken).ConfigureAwait(false);
                ReadinessInBackground();
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return (
                    values,
                    new()
                    {
                        Error = error as ProviderException ?? Failure(load.Tool, error.Message, inner: error),
                        TimedOut = error is TimeoutException,
                    }
                );
            }
        }

        return (values, null);
    }

    /// <summary>One capability's question; a walk's hop is part of the walk's question, open already.</summary>
    private async Task<ProviderResult> AskAsync(ProviderRequest request, bool hop, CancellationToken cancellationToken)
    {
        if (!_plans.TryGetValue(request.Capability, out var plan))
        {
            throw new UnsupportedCapabilityException();
        }

        var limit = request.Limit > 0 ? request.Limit : 20;
        var values = Values(request, limit);
        var (prepared, unasked) = await PrepareAsync(request, cancellationToken).ConfigureAwait(false);
        if (unasked is not null)
        {
            return unasked;
        }

        foreach (var (key, value) in prepared)
        {
            values[key] = value;
        }

        await using var question = hop
            ? null
            : await QuestionAsync(request.Capability, cancellationToken).ConfigureAwait(false);
        var emptyOnMiss = EmptyOnMiss(request.Capability);
        var answers = new Answers();
        foreach (var call in plan.Calls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = call.Mapping.Overloads is { } overloads
                ? await NamedCallAsync(request, call, overloads, values, limit, cancellationToken).ConfigureAwait(false)
                : await ExecuteCallAsync(request, call, values, limit, cancellationToken).ConfigureAwait(false);
            if (answers.Add(part, call, plan.Calls.Count > 1, emptyOnMiss) is { } failed)
            {
                return failed;
            }

            if (part.Result.Error is null && plan.Combine is "first")
            {
                break;
            }
        }
        var output = answers.Output;
        if (answers.Unanswered(emptyOnMiss))
        {
            output = output with { Error = Failure("", "no answer: " + string.Join("; ", answers.Misses)) };
        }

        return output with
        {
            Items = answers.Items.Take(limit).ToArray(),
            Truncated = output.Truncated || answers.Items.Count > limit,
        };
    }

    /// <summary>Code and architecture questions answer a miss with no items instead of an error.</summary>
    private static bool EmptyOnMiss(string capability) =>
        capability.StartsWith("code.", StringComparison.Ordinal)
        || Core.Providers.Capabilities.IsArchitecture(capability);

    /// <summary>The plan's calls combined: their items, text and summary, and the misses of a chain.</summary>
    private sealed class Answers
    {
        private bool _answered;
        private bool _allMatched = true;
        internal ProviderResult Output { get; private set; } = new();
        internal List<ProviderItem> Items { get; } = [];
        internal List<string> Misses { get; } = [];

        /// <summary>
        /// Adds a call's part; a failed call of a chain is a miss, while a single call's failure is the result
        /// (without an error when it matched the miss pattern and an empty answer is fine).
        /// </summary>
        internal ProviderResult? Add(Part part, Call call, bool chain, bool emptyOnMiss)
        {
            Output = Output with
            {
                Bytes = checked(Output.Bytes + part.Result.Bytes),
                Held = Output.Held + part.Result.Held,
                TimedOut = Output.TimedOut || part.Result.TimedOut,
            };
            if (part.Miss)
            {
                _allMatched &= part.Matched;
            }

            if (part.Result.Error is not { } error)
            {
                Answer(part.Result);
                return null;
            }

            if (chain)
            {
                Misses.Add(call.Mapping.Tool + ": " + McpMapping.FirstLine(ErrorMessage(error)));
                return null;
            }
            return Output with { Error = part.Miss && part.Matched && emptyOnMiss ? null : error };
        }

        /// <summary>No call answered, unless every call missed by pattern and an empty answer is fine.</summary>
        internal bool Unanswered(bool emptyOnMiss) => !_answered && !(emptyOnMiss && _allMatched && Misses.Count > 0);

        private void Answer(ProviderResult result)
        {
            _answered = true;
            Items.AddRange(result.Items);
            Output = Output with
            {
                Truncated = Output.Truncated || result.Truncated,
                Note = Output.Note.Length > 0 ? Output.Note : result.Note,
                TimedOut = Output.TimedOut || result.TimedOut,
                Text = Output.Text + (Output.Text.Length > 0 && result.Text.Length > 0 ? "\n\n" : "") + result.Text,
                Summary = Output.Summary ?? result.Summary,
            };
        }

        private static string ErrorMessage(Exception error) =>
            error is ProviderException provider ? provider.Detail : error.Message;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _supervisor.DisposeAsync().ConfigureAwait(false);
        _loadGate.Dispose();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The load step's value for the running server process: asked once per process (a restarted server has lost
    /// what the last one loaded), one load at a time.
    /// </summary>
    private async Task<string> LoadAsync(LoadMapping mapping, CancellationToken cancellationToken)
    {
        var solution = SolutionOf(mapping);
        var client = await _supervisor.ClientAsync(cancellationToken).ConfigureAwait(false);
        if (
            Volatile.Read(ref _loaded) is { } loaded
            && ReferenceEquals(loaded.Client, client)
            && loaded.Solution == solution
        )
        {
            return loaded.Value;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            client = await _supervisor.ClientAsync(cancellationToken).ConfigureAwait(false);
            if (
                Volatile.Read(ref _loaded) is { } current
                && ReferenceEquals(current.Client, client)
                && current.Solution == solution
            )
            {
                return current.Value;
            }

            var previous = Workspaces?.Read(Name, _root);
            await CloseUnneededAsync(mapping, client, previous, solution, cancellationToken).ConfigureAwait(false);
            if (solution is null)
            {
                var failure = Failure(
                    mapping.Tool,
                    "no single .slnx, .sln or .csproj to load in " + _root,
                    $"name it in providers.{Name}.load.args"
                );
                RecordWorkspace(new() { State = "failed", Detail = failure.Detail });
                throw failure;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["root"] = _root };
            if (solution.Length > 0)
            {
                values["solution"] = solution;
            }

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            RecordWorkspace(
                new()
                {
                    State = "loading",
                    Solution = solution,
                    Projects = previous?.Projects ?? 0,
                }
            );
            string value;
            try
            {
                var result = await ObservedAsync(
                        mapping.Tool,
                        ReportedAsync(
                            "workspace.load",
                            solution,
                            client.CallToolAsync(
                                mapping.Tool,
                                McpMapping.Arguments(mapping.Args, values),
                                cancellationToken
                            )
                        )
                    )
                    .ConfigureAwait(false);
                if (result.IsError is true)
                {
                    throw McpMapping.ToolError(Name, mapping.Tool, result);
                }

                value = McpMapping.String(McpMapping.Lookup(McpMapping.Body(result), mapping.Value));
                if (value.Length is 0)
                {
                    throw Failure(
                        mapping.Tool,
                        $"its answer has no \"{mapping.Value}\"",
                        $"check providers.{Name}.load.value"
                    );
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                RecordWorkspace(
                    new()
                    {
                        State = "failed",
                        Solution = solution,
                        Ms = Elapsed(started),
                        Detail = error is ProviderException provider ? provider.Detail : error.Message,
                    }
                );
                throw;
            }

            RecordLoaded(previous, solution, value, Elapsed(started));
            Volatile.Write(ref _loaded, new(client, value, solution));
            return value;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// A walk (code.impact): the walked capability asked for the query, then for each member it answered, hop by hop up
    /// to the mapping's depth; each member once, at the hop it was first reached, within the request's path.
    /// </summary>
    private async Task<ProviderResult> WalkAsync(
        ProviderRequest request,
        CapabilityMapping walk,
        CancellationToken cancellationToken
    )
    {
        var (prepared, unasked) = await PrepareAsync(request, cancellationToken).ConfigureAwait(false);
        if (unasked is not null)
        {
            return unasked;
        }

        await using var question = await QuestionAsync(request.Capability, cancellationToken).ConfigureAwait(false);
        var start = await WalkStartAsync(request, walk, prepared, cancellationToken).ConfigureAwait(false);
        if (start.Failure is not null)
        {
            return start.Failure;
        }

        var limit = request.Limit > 0 ? request.Limit : 20;
        var depth = walk.Depth > 0 ? walk.Depth : 4;
        var bytes = 0;
        var timedOut = false;
        var calls = 0;
        List<ProviderItem> items = [];
        List<string> frontier = start.Full
            ? [request.Query]
            : [.. start.Symbols.Select(symbol => symbol.Name).Distinct(StringComparer.Ordinal)];
        var seen = frontier.Select(SymbolName.Unparametrized).ToHashSet(StringComparer.Ordinal);
        for (var hop = 1; hop <= depth && frontier.Count > 0; hop++)
        {
            List<string> next = [];
            foreach (var target in frontier)
            {
                if (++calls > WalkCalls)
                {
                    return Walked(true);
                }

                var asked = System.Diagnostics.Stopwatch.GetTimestamp();
                var answer = await AskAsync(new(walk.Walk, target, Limit: WalkLimit), true, cancellationToken)
                    .ConfigureAwait(false);
                Report(
                    "impact.hop",
                    target,
                    asked,
                    answer.Error?.Message ?? "",
                    answer.TimedOut,
                    answer.Bytes,
                    answer.Items,
                    answer.Truncated
                );
                bytes = checked(bytes + answer.Bytes);
                timedOut |= answer.TimedOut;
                if (answer.Error is not null)
                {
                    if (hop is 1)
                    {
                        return answer with { Bytes = bytes };
                    }

                    continue;
                }

                foreach (var item in answer.Items)
                {
                    var member = SymbolName.Unparametrized(
                        item.QualifiedName is { Length: > 0 } name ? name : item.Name ?? ""
                    );
                    if (member.Length is 0 || !seen.Add(member))
                    {
                        continue;
                    }

                    next.Add(member);
                    if (!request.Covers(item.Path ?? ""))
                    {
                        continue;
                    }

                    if (items.Count == limit)
                    {
                        return Walked(true);
                    }

                    items.Add(
                        item with
                        {
                            Depth = hop,
                            Label = string.IsNullOrEmpty(item.Label) ? "calls" : item.Label,
                        }
                    );
                }
            }
            frontier = next;
        }
        return Walked(false);

        ProviderResult Walked(bool truncated) =>
            new()
            {
                Items = items,
                Bytes = bytes,
                Truncated = truncated || start.Cut,
                Note = start.Note,
                TimedOut = timedOut,
            };
    }

    /// <summary>
    /// The shared server's identity: the provider, its command line, working directory, environment and the project
    /// root, so a changed configuration or another worktree gets a server of its own.
    /// </summary>
    internal static SharedServerOptions SharedOptions(
        string name,
        ProviderConfiguration configuration,
        string root,
        IReadOnlyDictionary<string, string?> environment
    )
    {
        var identity = new StringBuilder()
            .Append(name)
            .Append('\0')
            .Append(configuration.Command)
            .Append('\0')
            .AppendJoin('\u0001', configuration.Args)
            .Append('\0')
            .Append(configuration.Dir)
            .Append('\0')
            .Append(Canonical(root))
            .Append('\0');
        foreach (var (key, value) in environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            identity.Append(key).Append('=').Append(value).Append('\u0001');
        }

        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToString()));
        return new(Convert.ToHexStringLower(hash.AsSpan(0, 16)), name, root)
        {
            LoadTool = configuration.Load?.Tool ?? "",
            Idle = TimeSpan.FromMinutes(configuration.IdleMinutes > 0 ? configuration.IdleMinutes : 120),
            MemoryLimit = configuration.MemoryMb * 1024L * 1024L,
        };
    }

    /// <summary>
    /// The call made for each symbol the overloads call lists, with the symbol's handle in place of the query, their
    /// items together; the call as configured when it lists none (one symbol, or a miss or failure the call itself
    /// then answers), unless <paramref name="answer"/> is its answer already.
    /// </summary>
    private async Task<Part> OverloadedCallAsync(
        ProviderRequest request,
        Call call,
        OverloadMapping overloads,
        IReadOnlyDictionary<string, string> values,
        int limit,
        Part? answer,
        CancellationToken cancellationToken
    )
    {
        var handles = await OverloadsAsync(overloads, values, cancellationToken).ConfigureAwait(false);
        if (handles.Count is 0)
        {
            return answer
                ?? await ExecuteCallAsync(request, call, values, limit, cancellationToken).ConfigureAwait(false);
        }

        return await EachAsync(request, call, overloads, handles, values, limit, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The call made for each symbol by its handle, in place of every argument that uses the name.</summary>
    private async Task<Part> EachAsync(
        ProviderRequest request,
        Call call,
        OverloadMapping overloads,
        IReadOnlyList<string> handles,
        IReadOnlyDictionary<string, string> values,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var args = call
            .Mapping.Args.Where(argument =>
                !(
                    argument.Value.ValueKind is JsonValueKind.String
                    && argument.Value.GetString()!.Contains("{query}", StringComparison.Ordinal)
                )
            )
            .ToDictionary(StringComparer.Ordinal);
        args[overloads.Arg] = HarnessJson.SerializeToElement("{overload}");
        var each = call with { Mapping = call.Mapping with { Args = args } };
        var output = new ProviderResult();
        List<ProviderItem> items = [];
        Part? failed = null;
        var answered = false;
        foreach (var handle in handles)
        {
            var part = await ExecuteCallAsync(
                    request,
                    each,
                    new Dictionary<string, string>(values, StringComparer.Ordinal) { ["overload"] = handle },
                    limit,
                    cancellationToken
                )
                .ConfigureAwait(false);
            output = output with
            {
                Bytes = checked(output.Bytes + part.Result.Bytes),
                TimedOut = output.TimedOut || part.Result.TimedOut,
            };
            if (part.Result.Error is not null)
            {
                failed ??= part;
                continue;
            }

            answered = true;
            items.AddRange(part.Result.Items);
            output = output with { Truncated = output.Truncated || part.Result.Truncated };
        }

        return answered || failed is null
            ? new(output with { Items = items })
            : failed with
            {
                Result = failed.Result with { Bytes = output.Bytes, TimedOut = output.TimedOut },
            };
    }

    /// <summary>The most pages of symbols a paged overloads call is asked for.</summary>
    private const int OverloadPages = 20;

    /// <summary>
    /// The handles of the symbols the overloads call lists, every page of a paged list (up to
    /// <see cref="OverloadPages"/>); none when it does not list them or fails.
    /// </summary>
    private async Task<IReadOnlyList<string>> OverloadsAsync(
        OverloadMapping mapping,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken
    )
    {
        try
        {
            List<string> handles = [];
            var offset = "";
            for (var page = 0; page < OverloadPages; page++)
            {
                var args = McpMapping.Arguments(mapping.Args, values);
                if (offset.Length > 0)
                {
                    args[mapping.Page] = long.Parse(offset, NumberStyles.Integer, CultureInfo.InvariantCulture);
                }

                var result = await ObservedAsync(
                        mapping.Tool,
                        ReportedAsync(
                            "overloads",
                            string.Join(" ", values.Values),
                            _supervisor.CallToolAsync(mapping.Tool, args, cancellationToken)
                        )
                    )
                    .ConfigureAwait(false);
                if (result.IsError is true)
                {
                    // a later page that fails keeps the symbols listed before it
                    return handles.Distinct(StringComparer.Ordinal).ToArray();
                }

                var body = McpMapping.Body(result);
                var listed = McpMapping.Collect(body, mapping.Items);
                if (!listed.Found)
                {
                    break;
                }

                handles.AddRange(
                    listed
                        .Entries.Select(entry => McpMapping.String(entry.Field(mapping.Value)))
                        .Where(handle => handle.Length > 0)
                );
                var next = mapping.Next.Length > 0 ? McpMapping.String(McpMapping.Lookup(body, mapping.Next)) : "";
                if (!long.TryParse(next, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) || next == offset)
                {
                    break;
                }

                offset = next;
            }

            return handles.Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The capability's own call reports what is wrong with the server or the name.
            return [];
        }
    }

    private async Task<Part> ExecuteCallAsync(
        ProviderRequest request,
        Call call,
        IReadOnlyDictionary<string, string> values,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var mapping = call.Mapping;
        CallToolResult result;
        try
        {
            var arguments = McpMapping.Arguments(mapping.Args, values);
            // architecture findings are harness's own work, every other capability answers a question
            var answer = Core.Providers.Capabilities.IsArchitecture(request.Capability)
                ? BackgroundCallAsync(mapping.Tool, arguments, cancellationToken)
                : _supervisor.CallToolAsync(mapping.Tool, arguments, cancellationToken);
            result = await ObservedAsync(mapping.Tool, answer).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return CallFailed(call, error);
        }
        var text = McpMapping.Text(result);
        var output = new ProviderResult { Bytes = Encoding.UTF8.GetByteCount(text), Held = Held(result) };
        if (result.IsError is true)
        {
            return new(
                output with
                {
                    Error = McpMapping.ToolError(Name, mapping.Tool, result),
                },
                true,
                call.Miss?.IsMatch(text) is true
            );
        }

        if (call.Miss?.IsMatch(text) is true)
        {
            return new(output with { Error = Failure(mapping.Tool, McpMapping.FirstLine(text)) }, true, true);
        }

        if (
            request.Capability
            is Core.Providers.Capabilities.PackageInfo
                or Core.Providers.Capabilities.PackageTypeDefinition
        )
        {
            return new(output with { Text = text });
        }

        try
        {
            if (call.Extraction is { } pattern)
            {
                var entries = McpMapping.PatternEntries(pattern, text).ToArray();
                var fields = new CapabilityMapping
                {
                    Fields = pattern
                        .GetGroupNames()
                        .Where(name => !int.TryParse(name, out _))
                        .ToDictionary(name => name, StringComparer.Ordinal),
                    Kind = mapping.Kind,
                };
                output = output with { Truncated = call.Truncated?.IsMatch(text) is true };
                return Items(request, call, entries, fields, output, limit);
            }

            return BodyPart(request, call, McpMapping.Body(result), output, limit);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or RegexMatchTimeoutException)
        {
            return new(output with { Error = Failure(mapping.Tool, error.Message, inner: error) });
        }
    }

    /// <summary>A call that threw; it missed when its message matches the miss pattern.</summary>
    private Part CallFailed(Call call, Exception error)
    {
        var matched = call.Miss?.IsMatch(error.Message) is true;
        return new(
            new()
            {
                Error = Failure(call.Mapping.Tool, error.Message, inner: error),
                TimedOut = error is TimeoutException,
            },
            matched,
            matched
        );
    }

    /// <summary>An overview's summary, the body's error field, or the items listed at the mapped path.</summary>
    private Part BodyPart(ProviderRequest request, Call call, JsonElement body, ProviderResult output, int limit)
    {
        var mapping = call.Mapping;
        if (request.Capability is Core.Providers.Capabilities.Overview)
        {
            return new(output with { Summary = Summary(body) });
        }

        var message = mapping.Error.Length > 0 ? McpMapping.String(McpMapping.Lookup(body, mapping.Error)) : "";
        if (message.Length > 0)
        {
            return new(output with { Error = Failure(mapping.Tool, message) });
        }

        output = output with
        {
            Truncated =
                mapping.Truncated.Length > 0
                && McpMapping.Lookup(body, mapping.Truncated).ValueKind is JsonValueKind.True,
        };
        var collected = McpMapping.Collect(body, mapping.Items);
        if (!collected.Found)
        {
            return new(
                output with
                {
                    Error = Failure(
                        mapping.Tool,
                        $"response has no list at \"{mapping.Items}\" (check providers.{Name}.capabilities.{request.Capability}.items)"
                    ),
                }
            );
        }

        return Items(request, call, collected.Entries, mapping, output, limit);
    }

    private static Dictionary<string, JsonElement> Summary(JsonElement body) =>
        body.ValueKind is JsonValueKind.Object
            ? body.EnumerateObject()
                .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal)
            : new Dictionary<string, JsonElement> { ["result"] = body };

    /// <summary>
    /// The entries as items within the request's path, up to limit (one more marks it truncated); mapped entries
    /// must match the where filter.
    /// </summary>
    private Part Items(
        ProviderRequest request,
        Call call,
        IReadOnlyList<McpMapping.Entry> entries,
        CapabilityMapping fields,
        ProviderResult output,
        int limit
    )
    {
        var items = new List<ProviderItem>();
        foreach (var entry in entries)
        {
            if (call.Extraction is null && !McpMapping.Matches(entry, call.Mapping.Where))
            {
                continue;
            }

            var item = McpMapping.Item(entry, fields, request.Capability, _root) with
            {
                Provider = Name,
                Tool = call.Mapping.Tool,
            };
            if (!request.Covers(item.Path ?? ""))
            {
                continue;
            }

            if (items.Count == limit)
            {
                return new(output with { Items = items, Truncated = true });
            }

            items.Add(item);
        }
        return new(output with { Items = items });
    }

    private Dictionary<string, string> Values(ProviderRequest request, int limit)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["query"] = request.Query,
            ["query_name"] = McpMapping.LastSegment(request.Query),
            ["query_regex"] = McpMapping.QuoteMeta(request.Query),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
            ["limit_more"] = ((long)limit + 1).ToString(CultureInfo.InvariantCulture),
            ["path"] = request.Path,
            ["root"] = _root,
            ["package"] = request.Package,
            ["version"] = request.Version,
            ["type"] = request.Type,
            ["target"] = request.Target,
            ["target_name"] = McpMapping.LastSegment(request.Target),
        };
        if (request.Budget > 0)
        {
            values["budget"] = request.Budget.ToString(CultureInfo.InvariantCulture);
        }

        if (request.Path.Length > 0)
        {
            var absolute = Path.GetFullPath(request.Path, _root);
            var relative = Path.GetRelativePath(_root, absolute);
            if (
                Path.IsPathRooted(relative)
                || relative is ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            )
            {
                throw new ArgumentException(
                    "Provider request path must stay inside the project root.",
                    nameof(request)
                );
            }

            values["abs_path"] = absolute;
        }
        return values;
    }

    private async Task<string> ResolveProjectAsync(CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _project);
        if (cached.Length > 0)
        {
            return cached;
        }

        var mapping = _configuration.Resolve!;
        // A remembered 'not known' spares starting the provider only to hear it again (TASK-0103).
        var fingerprint = _notIndexed is null ? "" : NotIndexedMemo.Fingerprint(Identity(), IndexDirectory());
        if (_notIndexed?.Recall(Name, _canonicalRoot, fingerprint) is { } remembered)
        {
            var since = remembered.At.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            var note =
                $"{remembered.Message} (answered {since}; asked again once its index or configuration changes, or after a day)";
            throw new ProviderNotIndexedException(note, Failure("", note, remembered.Fix));
        }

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

        var entries = McpMapping.Collect(McpMapping.Body(result), mapping.Items).Entries;
        foreach (var entry in entries)
        {
            var root = McpMapping.String(entry.Field(mapping.Match));
            var value = McpMapping.String(entry.Field(mapping.Value));
            // The provider may record another spelling of the same path (C:/ for c:\ on Windows).
            if (
                root.Length > 0
                && value.Length > 0
                && string.Equals(Canonical(root), _canonicalRoot, PathIdentity.Comparison)
            )
            {
                Volatile.Write(ref _project, value);
                _notIndexed?.Forget(Name, _canonicalRoot);
                return value;
            }
        }
        var message = _linked
            ? $"this worktree is not indexed by {Name} ({_root}); live providers answered"
            : $"this repository is not known to {Name} ({_root})";
        var worktreeFix = _configuration.IndexWorktrees
            ? "run 'harness sync' here to index it"
            : $"to index worktrees too, set providers.{Name}.index_worktrees = true and run 'harness sync' here";
        var fix = _linked ? worktreeFix : mapping.Fix.Replace("{root}", _root, StringComparison.Ordinal);
        _notIndexed?.Remember(Name, _canonicalRoot, fingerprint, message, fix);
        throw new ProviderNotIndexedException(message, Failure("", message, fix));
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

    protected async Task<RefreshResult> RefreshCoreAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (_configuration.Resolve is not null)
        {
            try
            {
                _ = await ResolveProjectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProviderNotIndexedException error) when (!(_linked && _configuration.IndexWorktrees))
            {
                return new(true, error.Message);
            }
            catch (ProviderNotIndexedException)
            { /* Explicit worktree indexing is allowed to create its index. */
            }
        }
        var mapping = _configuration.Refresh!;
        if (await WorkspaceRefreshAsync(mapping, request, cancellationToken).ConfigureAwait(false) is { } reloaded)
        {
            return reloaded;
        }

        var arguments = mapping.Args.ToDictionary(
            pair => pair.Key,
            pair =>
                pair.Value.ValueKind is JsonValueKind.String
                    ? pair.Value.GetString() switch
                    {
                        "{full}" => (object?)request.Full,
                        "{changed}" => request.Changed?.ToArray() ?? [],
                        { } value => value.Replace("{root}", _root, StringComparison.Ordinal),
                        _ => pair.Value.Clone(),
                    }
                    : pair.Value.Clone(),
            StringComparer.Ordinal
        );
        var result = await ObservedAsync(
                mapping.Tool,
                ReportedAsync(
                    "index.refresh",
                    request.Full ? "full" : string.Join(" ", request.Changed?.Take(5) ?? []),
                    _supervisor.CallToolAsync(mapping.Tool, arguments, cancellationToken)
                )
            )
            .ConfigureAwait(false);
        var text = McpMapping.Text(result);
        if (Pattern(mapping.Skip)?.IsMatch(text) is true)
        {
            return new(true, McpMapping.FirstLine(text));
        }

        if (result.IsError is true)
        {
            throw McpMapping.ToolError(Name, mapping.Tool, result);
        }

        var detail = McpMapping.FirstLine(text);
        return new(
            false,
            mapping.Tool
                + ": "
                + (Encoding.UTF8.GetByteCount(detail) > 160 ? McpMapping.Utf8Prefix(detail, 157, "...") : detail)
        );
    }

    /// <summary>
    /// A failure of this provider; codebase-memory refusing to start next to Codex's sandbox ACLs carries its
    /// explanation as the hint (TASK-0282).
    /// </summary>
    private ProviderException Failure(string tool, string message, string hint = "", Exception? inner = null) =>
        new(
            Name,
            CredentialRedactor.Redact(message),
            tool,
            CredentialRedactor.Redact(hint.Length is 0 ? CodebaseMemoryRuntime.HintFor(message, "") : hint),
            inner
        );

    private static Regex? Pattern(string pattern) =>
        pattern.Length is 0
            ? null
            : new(
                pattern.Replace("(?P<", "(?<", StringComparison.Ordinal),
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                TimeSpan.FromSeconds(1)
            );

    private static string Canonical(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try
        {
            return new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return full;
        }
    }

    private static bool IsLinked(string root)
    {
        try
        {
            return File.ReadAllText(Path.Combine(root, ".git"))
                .Replace(Path.DirectorySeparatorChar, '/')
                .Contains("/worktrees/", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal sealed record Call(CapabilityMapping Mapping, Regex? Extraction, Regex? Miss, Regex? Truncated);

    internal sealed record Plan(IReadOnlyList<Call> Calls, string Combine);

    internal sealed record Part(ProviderResult Result, bool Miss = false, bool Matched = false);

    private sealed record Loaded(McpProcessClient Client, string Value, string Solution);

    private sealed class Refreshing(
        string name,
        ProviderConfiguration configuration,
        string root,
        IProviderProcessFactory factory,
        IReadOnlyDictionary<string, string?>? environment,
        McpRestartPolicy? policy,
        TimeProvider? timeProvider,
        bool? linkedWorktree,
        NotIndexedMemo? notIndexed
    )
        : GenericMcpProvider(
            name,
            configuration,
            root,
            factory,
            environment,
            policy,
            timeProvider,
            linkedWorktree,
            notIndexed
        ),
            IProviderRefresher
    {
        public Task<RefreshResult> RefreshAsync(
            RefreshRequest request,
            CancellationToken cancellationToken = default
        ) => RefreshCoreAsync(request, cancellationToken);
    }
}
