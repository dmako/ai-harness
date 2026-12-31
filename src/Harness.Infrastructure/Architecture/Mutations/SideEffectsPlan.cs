using System.Globalization;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>One type to ask about.</summary>
/// <param name="Target">Where it is declared.</param>
/// <param name="Counted">
/// The types (by full name) whose callers are to be counted again; empty when the file changed and all is asked.
/// </param>
internal sealed record MutationQuestion(MutationTarget Target, IReadOnlyList<string> Counted);

/// <summary>
/// What a project's side effects still need (TASK-0338): the files whose content changed since their types were asked,
/// and the types whose callers a changed file may be. Making one stores what waits; <see cref="Save"/> adds the answers
/// to what is stored by then, so a sync that comes meanwhile keeps its say about what waits, and nothing answered is
/// asked again.
/// </summary>
internal sealed class SideEffectsPlan
{
    private readonly Lock _gate = new();
    private readonly CallerIndex _index;
    private readonly string _commit;
    private readonly Dictionary<string, List<TypeMutations>> _answers = new(PathIdentity.Comparer);
    private readonly Dictionary<string, int> _left;

    /// <summary>
    /// How many questions about a type whose callers are counted again are open: types of one short name in a file are
    /// told apart only by their answers.
    /// </summary>
    private readonly Dictionary<(string Path, string Type), int> _unanswered;
    private List<(MutationQuestion Question, IReadOnlyList<TypeMutations> Answers)> _fresh = [];

    private SideEffectsPlan(MutationStore store, string source, string commit, CallerIndex index)
    {
        (_index, _commit) = (index, commit);
        Measurement = store.Update(stored => Planned(stored, source));
        Kept = Measurement.Files.Count;
        Questions = [.. Changed(), .. Recounted()];
        _left = Questions
            .Where(question => question.Counted.Count is 0)
            .CountBy(question => question.Target.Path, PathIdentity.Comparer)
            .ToDictionary(PathIdentity.Comparer);
        _unanswered = Questions
            .SelectMany(question => question.Counted.Select(type => (question.Target.Path, type)))
            .CountBy(type => type)
            .ToDictionary();
    }

    /// <summary>What is stored: the answers so far, and what waits.</summary>
    public MutationMeasurement Measurement { get; private set; }

    /// <summary>How many files needed no question about themselves.</summary>
    public int Kept { get; }

    /// <summary>What to ask: the types of the changed files first, then those whose callers are counted again.</summary>
    public IReadOnlyList<MutationQuestion> Questions { get; }

    /// <summary>How many questions are only about callers.</summary>
    public int Recounts => Questions.Count(question => question.Counted.Count > 0);

    /// <summary>Null when no provider answers here and none ever did.</summary>
    public static SideEffectsPlan? Of(
        MutationStore store,
        IMutationProvider? provider,
        string root,
        string commit,
        AnalysisRepository repository
    ) =>
        (provider?.MutationsSource ?? store.Load()?.Source ?? "") is { Length: > 0 } source
            ? new(store, source, commit, CallerIndex.Read(root, repository))
            : null;

    /// <summary>Takes the answers to some questions, asked together; <see cref="Save"/> stores them.</summary>
    public void Answered(IReadOnlyList<MutationQuestion> asked, IReadOnlyList<TypeMutations> answers)
    {
        lock (_gate)
        {
            foreach (var question in asked)
            {
                _fresh.Add(
                    (
                        question,
                        asked.Count is 1
                            ? answers
                            :
                            [
                                .. answers.Where(answer =>
                                    PathIdentity.Comparer.Equals(answer.Path, question.Target.Path)
                                    && CalledType.ShortName(answer.Type) == question.Target.Name
                                ),
                            ]
                    )
                );
            }
        }
    }

    /// <summary>Stores the answers so far, with why the rest waits and whether that is a failure.</summary>
    public MutationMeasurement Save(MutationStore store, string? waiting, bool failed)
    {
        List<(MutationQuestion Question, IReadOnlyList<TypeMutations> Answers)> fresh;
        lock (_gate)
        {
            (fresh, _fresh) = (_fresh, []);
        }

        if (fresh.Count > 0)
        {
            // after the answers: a file unchanged now had not changed when they were given
            _index.Look();
        }

        return Measurement = store.Update(stored => Merged(stored ?? Measurement, fresh, waiting, failed));
    }

    /// <summary>
    /// What is stored, in the state of the files now: which files and which types' callers wait. A file or a caller back
    /// in the state it was asked in waits no more.
    /// </summary>
    private MutationMeasurement Planned(MutationMeasurement? stored, string source)
    {
        var known = stored?.Source == source;
        Dictionary<string, MutationFile> files = new(PathIdentity.Comparer);
        Dictionary<string, MutationWait> waits = new(PathIdentity.Comparer);
        foreach (var file in _index.Asked)
        {
            var wait = stored?.Waits?.GetValueOrDefault(file.Path);
            var last = stored?.Files.GetValueOrDefault(file.Path) ?? wait?.Last;
            if (known && last?.Hash == file.Hash)
            {
                files[file.Path] = InState(file.Path, last);
            }
            else
            {
                // another source's answers are shown until this one has answered, never taken as current
                if (!known && last is not null)
                {
                    last = last with { Hash = "" };
                }

                waits[file.Path] =
                    known && wait is not null && wait.Hash == file.Hash && ReferenceEquals(wait.Last, last)
                        ? wait
                        : new(file.Hash, last);
            }
        }

        return Changed(
            stored,
            new()
            {
                Source = source,
                Commit = _commit,
                MeasuredAt = stored?.MeasuredAt ?? "",
                Total = _index.Asked.Count,
                Waiting = stored?.Waiting,
                Failed = stored?.Failed ?? false,
                Files = files,
                Waits = waits,
            }
        );
    }

    /// <summary>A file's answers with the state its types' callers are in now.</summary>
    private MutationFile InState(string path, MutationFile file)
    {
        Dictionary<string, CallerState> callers = new(StringComparer.Ordinal);
        foreach (var type in file.Members.GroupBy(member => member.Type, StringComparer.Ordinal))
        {
            var asked = file.Callers?.GetValueOrDefault(type.Key)?.Asked ?? "";
            var now = _index.State(CalledType.Of(path, type.Key, [.. type]));
            callers[type.Key] = new(asked, asked == now ? null : now);
        }

        return Same(file.Callers, callers) ? file : file with { Callers = callers };
    }

    /// <summary>A question for every type of the files whose content changed.</summary>
    private IEnumerable<MutationQuestion> Changed() =>
        (Measurement.Waits?.Keys ?? [])
            .SelectMany(path => _index.File(path)!.Targets)
            .Select(target => new MutationQuestion(target, []));

    /// <summary>
    /// A question for every type whose callers are of an earlier state. One is enough for a partial type, and none is
    /// needed when a file of its own is asked anyway.
    /// </summary>
    private IEnumerable<MutationQuestion> Recounted()
    {
        HashSet<(string Type, string Part)> covered = [];
        foreach (var (path, wait) in Measurement.Waits ?? new Dictionary<string, MutationWait>())
        {
            covered.UnionWith(Parts(wait.Last).Where(part => PathIdentity.Comparer.Equals(part.Part, path)));
        }

        Dictionary<(string Path, int Line), (MutationTarget Target, List<string> Types)> asked = [];
        foreach (var (path, file) in Measurement.Files)
        {
            foreach (var type in Parts(file).GroupBy(part => part.Type, StringComparer.Ordinal))
            {
                if (!file.Outdated(type.Key) || type.Any(covered.Contains))
                {
                    continue;
                }

                covered.UnionWith(type);
                var targets = _index.File(path)!.Targets;
                var own = targets.Where(target => target.Name == CalledType.ShortName(type.Key)).ToArray();
                foreach (var target in own.Length > 0 ? own : targets)
                {
                    if (!asked.TryGetValue((path, target.Line), out var question))
                    {
                        asked[(path, target.Line)] = question = (target, []);
                    }

                    question.Types.Add(type.Key);
                }
            }
        }

        return asked.Values.Select(question => new MutationQuestion(question.Target, question.Types));
    }

    /// <summary>Each type with members in a file's answers and the files it is declared in.</summary>
    private static IEnumerable<(string Type, string Part)> Parts(MutationFile? file) =>
        (file?.Members ?? []).Select(member => (member.Type, member.Path)).Distinct();

    /// <summary>What is stored with the new answers in it.</summary>
    private MutationMeasurement Merged(
        MutationMeasurement stored,
        List<(MutationQuestion Question, IReadOnlyList<TypeMutations> Answers)> fresh,
        string? waiting,
        bool failed
    )
    {
        Dictionary<string, MutationFile> files = new(stored.Files, PathIdentity.Comparer);
        Dictionary<string, MutationWait> waits = new(
            stored.Waits ?? new Dictionary<string, MutationWait>(),
            PathIdentity.Comparer
        );
        foreach (var (question, answers) in fresh)
        {
            var path = question.Target.Path;
            if (question.Counted.Count > 0)
            {
                Recount(files, waits, question, answers);
                continue;
            }

            if (!_answers.TryGetValue(path, out var own))
            {
                _answers[path] = own = [];
            }

            own.AddRange(answers);
            // written meanwhile, its types may have been asked at places they are not at: it waits
            if (--_left[path] is 0 && !_index.Moved(path))
            {
                Take(files, waits, path, own);
            }
        }

        var measurement = stored with
        {
            Commit = fresh.Count > 0 ? _commit : stored.Commit,
            MeasuredAt =
                fresh.Count > 0 ? DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) : stored.MeasuredAt,
            Waiting = waiting,
            Failed = failed,
            Files = files,
            Waits = waits,
        };
        return Changed(stored, measurement);
    }

    /// <summary>Stores a file's answers once all its types are answered.</summary>
    private void Take(
        Dictionary<string, MutationFile> files,
        Dictionary<string, MutationWait> waits,
        string path,
        List<TypeMutations> answers
    )
    {
        var source = _index.File(path)!;
        var members = answers
            .SelectMany(answer => answer.Members)
            .DistinctBy(member => (member.Path, member.Line, member.Type, member.Name))
            .ToArray();
        var types = members.GroupBy(member => member.Type, StringComparer.Ordinal).ToArray();
        MutationFile file = new()
        {
            Hash = source.Hash,
            Types = source.Targets.Count,
            Cut = answers.Count(answer => answer.Cut),
            Members = members,
            Callers = types.ToDictionary(
                type => type.Key,
                type => Counted(CalledType.Of(path, type.Key, [.. type]), null),
                StringComparer.Ordinal
            ),
        };
        if (waits.TryGetValue(path, out var wait) && wait.Hash != source.Hash)
        {
            // a sync found the file changed since: these are its last answers now
            waits[path] = wait with { Last = file };
        }
        else if (waits.Remove(path) || files.ContainsKey(path))
        {
            files[path] = file;
        }
        else
        {
            // a sync found it gone
            return;
        }

        foreach (var type in types)
        {
            Spread(files, waits, path, new([type.Key], StringComparer.Ordinal), [.. type]);
        }
    }

    /// <summary>Puts the new counts of one question's types in the place of the last ones.</summary>
    private void Recount(
        Dictionary<string, MutationFile> files,
        Dictionary<string, MutationWait> waits,
        MutationQuestion question,
        IReadOnlyList<TypeMutations> answers
    )
    {
        var path = question.Target.Path;
        if (_index.Moved(path))
        {
            return;
        }

        var members = answers.SelectMany(answer => answer.Members).ToList();
        var types = answers
            .Select(answer => answer.Type)
            .Concat(members.Select(member => member.Type))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var type in question.Counted)
        {
            var left = _unanswered[(path, type)] = types.Contains(type) ? 0 : _unanswered[(path, type)] - 1;
            if (left is 0 && types.Add(type))
            {
                // Asked at every place it may be, the workspace does not know the type: it has no newer counts than
                // the last ones, which stay, and it is not asked again.
                members.AddRange(Last(path)?.Members.Where(member => member.Type == type) ?? []);
            }
        }

        if (Last(path) is { } file && file.Hash == _index.File(path)!.Hash)
        {
            var next = Replaced(path, file, types, members);
            if (files.ContainsKey(path))
            {
                files[path] = next;
            }
            else
            {
                waits[path] = waits[path] with { Last = next };
            }
        }

        Spread(files, waits, path, types, members);

        MutationFile? Last(string of) => files.GetValueOrDefault(of) ?? waits.GetValueOrDefault(of)?.Last;
    }

    /// <summary>
    /// Gives the other files of a partial type the same answers: each file's answers hold the members of all of them.
    /// </summary>
    private void Spread(
        Dictionary<string, MutationFile> files,
        Dictionary<string, MutationWait> waits,
        string path,
        HashSet<string> types,
        IReadOnlyList<MutatingMember> members
    )
    {
        var parts = members.Select(member => member.Path).Append(path).ToHashSet(PathIdentity.Comparer);
        foreach (var (other, file) in files.ToArray())
        {
            if (!PathIdentity.Comparer.Equals(other, path) && SharesType(file))
            {
                files[other] = Replaced(other, file, types, members);
            }
        }

        foreach (var (other, wait) in waits.ToArray())
        {
            if (!PathIdentity.Comparer.Equals(other, path) && wait.Last is { } last && SharesType(last))
            {
                waits[other] = wait with { Last = Replaced(other, last, types, members) };
            }
        }

        // two projects may each have a type of that name: the same one has a file in common
        bool SharesType(MutationFile file) =>
            file.Members.Any(member => types.Contains(member.Type) && parts.Contains(member.Path));
    }

    private MutationFile Replaced(
        string path,
        MutationFile file,
        HashSet<string> types,
        IReadOnlyList<MutatingMember> members
    )
    {
        Dictionary<string, CallerState> callers = new(
            file.Callers ?? new Dictionary<string, CallerState>(),
            StringComparer.Ordinal
        );
        foreach (var type in types)
        {
            MutatingMember[] before = [.. file.Members.Where(member => member.Type == type)];
            MutatingMember[] after = [.. members.Where(member => member.Type == type)];
            var current = callers.GetValueOrDefault(type);
            callers.Remove(type);
            if (after.Length > 0)
            {
                var asked = CalledType.Of(path, type, before);
                var now = current is null ? null : current.Now ?? current.Asked;
                // a later sync may have found another state, which these answers are not of
                callers[type] = Counted(CalledType.Of(path, type, after), now == _index.State(asked) ? null : now);
            }
        }

        return file with
        {
            Members = [.. file.Members.Where(member => !types.Contains(member.Type)), .. members],
            Callers = callers,
        };
    }

    /// <summary>
    /// The state answers just given are of: this plan's, or unknown when a file that may call the type was written
    /// while they were asked, whose old or new content they may count.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <param name="found">The state a sync found since, if it is another one.</param>
    private CallerState Counted(CalledType type, string? found)
    {
        var state = _index.State(type);
        var asked = _index.Moved(type) ? "" : state;
        var now = found ?? state;
        return new(asked, asked == now ? null : now);
    }

    /// <summary>
    /// The new measurement, or the stored one when nothing but its commit would change. Nothing waiting has no reason.
    /// </summary>
    private static MutationMeasurement Changed(MutationMeasurement? stored, MutationMeasurement next)
    {
        if (next.Waits is { Count: 0 })
        {
            next = next with { Waits = null };
        }

        if (next.Complete)
        {
            next = next with { Waiting = null, Failed = false };
        }

        return
            stored is not null
            && stored.Source == next.Source
            && stored.Total == next.Total
            && stored.Waiting == next.Waiting
            && stored.Failed == next.Failed
            && Same(stored.Files, next.Files)
            && Same(stored.Waits, next.Waits)
            ? stored
            : next;
    }

    /// <summary>Whether both hold the same values, not equal ones: what is unchanged is passed on as it is.</summary>
    private static bool Same<T>(IReadOnlyDictionary<string, T>? first, IReadOnlyDictionary<string, T>? second)
        where T : class =>
        (first?.Count ?? 0) == (second?.Count ?? 0)
        && (first ?? new Dictionary<string, T>()).All(pair =>
            second!.TryGetValue(pair.Key, out var other) && pair.Value.Equals(other)
        );
}
