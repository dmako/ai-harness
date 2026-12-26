using System.Globalization;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary><c>.Files</c>, or what a pattern picked of it: only what was loaded with the chart, never the disk.</summary>
internal sealed class HelmFiles(IEnumerable<KeyValuePair<string, byte[]>> files, HelmBudget budget) : GoObject
{
    private readonly SortedDictionary<string, byte[]> _files = new(
        files.ToDictionary(StringComparer.Ordinal),
        GoJson.Bytes.Order
    );

    public override string TypeName => "engine.files";

    public override string Kind => "map";

    public int Count => _files.Count;

    public IEnumerable<KeyValuePair<string, byte[]>> Entries => _files;

    public override object Plain =>
        _files.ToDictionary(entry => entry.Key, entry => (object?)entry.Value, StringComparer.Ordinal);

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value)
    {
        value = name switch
        {
            "Get" => GoText.Decode(Bytes(Name(name, arguments))),
            "GetBytes" => Bytes(Name(name, arguments)),
            "Lines" => Lines(Name(name, arguments)),
            "Glob" => new HelmFiles(Glob(Name(name, arguments)), budget),
            "AsConfig" => Config(name, arguments, bytes => GoText.Decode(bytes)),
            "AsSecrets" => Config(name, arguments, Convert.ToBase64String),
            _ when arguments.Length > 0 => throw HelmException.Chart($"{name} is not a method but has arguments"),
            _ => Bytes(name),
        };
        return true;
    }

    private byte[] Bytes(string file)
    {
        var bytes = _files.GetValueOrDefault(file, []);
        budget.Charge(bytes.Length);
        return bytes;
    }

    private GoTypedList Lines(string file)
    {
        var text = GoText.Decode(Bytes(file));
        return text.Length is 0
            ? GoTypedList.Strings([])
            : GoTypedList.Strings(HelmFunctions.Split(text.TrimSuffix("\n"), "\n", -1, budget));
    }

    private IEnumerable<KeyValuePair<string, byte[]>> Glob(string pattern)
    {
        // a pattern Helm cannot read matches everything
        var glob = HelmGlob.Compile(pattern, budget);
        return _files.Where(entry => glob is null || glob.IsMatch(entry.Key));
    }

    private string Config(string method, object?[] arguments, Func<byte[], string> text)
    {
        Expect(method, arguments, 0);
        Dictionary<string, object?> table = new(StringComparer.Ordinal);
        foreach (var (path, bytes) in _files)
        {
            budget.Charge(bytes.Length * 2L);
            var name = path[(path.AsSpan().LastIndexOf('/') + 1)..];
            if (table.ContainsKey(name))
            {
                // Go walks its map in no fixed order, so Helm keeps either
                throw HelmException.Unsupported($"{method} of two files with the same name");
            }

            table[name] = text(bytes);
        }

        return GoYaml.Write(table, budget) ?? "";
    }
}

/// <summary><c>.Capabilities.APIVersions</c>: a list that can be asked whether it has a version.</summary>
internal sealed class GoVersions(IEnumerable<string> versions) : GoTypedList("string", versions)
{
    public bool Has(object?[] arguments) =>
        arguments is [string version] ? Contains(version) : throw HelmException.Chart("APIVersions.Has takes one text");
}

/// <summary>What Helm offers a template besides values and files, as <c>helm template</c> has it without a cluster.</summary>
internal static class HelmObjects
{
    /// <summary>The Helm release whose behaviour and defaults the renderer follows.</summary>
    public const string HelmVersion = "v3.22.2";

    private const string KubeMinor = "37";
    public const string KubeVersion = "v1." + KubeMinor + ".0";

    /// <summary>The versions Helm knows without asking a cluster, recorded from it.</summary>
    private static readonly string[] Versions =
    [
        "v1",
        "admissionregistration.k8s.io/v1",
        "admissionregistration.k8s.io/v1alpha1",
        "admissionregistration.k8s.io/v1beta1",
        "internal.apiserver.k8s.io/v1alpha1",
        "apps/v1",
        "apps/v1beta1",
        "apps/v1beta2",
        "authentication.k8s.io/v1",
        "authentication.k8s.io/v1alpha1",
        "authentication.k8s.io/v1beta1",
        "authorization.k8s.io/v1",
        "authorization.k8s.io/v1beta1",
        "autoscaling/v1",
        "autoscaling/v2",
        "batch/v1",
        "batch/v1beta1",
        "certificates.k8s.io/v1",
        "certificates.k8s.io/v1beta1",
        "certificates.k8s.io/v1alpha1",
        "coordination.k8s.io/v1alpha2",
        "coordination.k8s.io/v1beta1",
        "coordination.k8s.io/v1",
        "discovery.k8s.io/v1",
        "discovery.k8s.io/v1beta1",
        "events.k8s.io/v1",
        "events.k8s.io/v1beta1",
        "extensions/v1beta1",
        "flowcontrol.apiserver.k8s.io/v1",
        "flowcontrol.apiserver.k8s.io/v1beta1",
        "flowcontrol.apiserver.k8s.io/v1beta2",
        "flowcontrol.apiserver.k8s.io/v1beta3",
        "lifecycle.k8s.io/v1alpha1",
        "networking.k8s.io/v1",
        "networking.k8s.io/v1beta1",
        "node.k8s.io/v1",
        "node.k8s.io/v1alpha1",
        "node.k8s.io/v1beta1",
        "policy/v1",
        "policy/v1beta1",
        "rbac.authorization.k8s.io/v1",
        "rbac.authorization.k8s.io/v1beta1",
        "rbac.authorization.k8s.io/v1alpha1",
        "resource.k8s.io/v1",
        "resource.k8s.io/v1beta2",
        "resource.k8s.io/v1beta1",
        "resource.k8s.io/v1alpha3",
        "scheduling.k8s.io/v1alpha3",
        "scheduling.k8s.io/v1beta1",
        "scheduling.k8s.io/v1",
        "storage.k8s.io/v1beta1",
        "storage.k8s.io/v1",
        "storage.k8s.io/v1alpha1",
        "storagemigration.k8s.io/v1",
        "storagemigration.k8s.io/v1beta1",
        "apiextensions.k8s.io/v1beta1",
        "apiextensions.k8s.io/v1",
    ];

    public static GoStruct Capabilities() =>
        new(
            "*chartutil.Capabilities",
            [
                new("KubeVersion", "KubeVersion", new HelmKubeVersion(KubeVersion, "1", KubeMinor), false),
                new("APIVersions", "APIVersions", new GoVersions(Versions), false),
                new(
                    "HelmVersion",
                    "HelmVersion",
                    new GoStruct(
                        "version.BuildInfo",
                        [
                            new("Version", "version", HelmVersion),
                            new("GitCommit", "git_commit", GoStruct.Left),
                            new("GitTreeState", "git_tree_state", GoStruct.Left),
                            new("GoVersion", "go_version", GoStruct.Left),
                        ]
                    ),
                    false
                ),
            ]
        );

    public static Dictionary<string, object?> Release(string name, string space) =>
        new(StringComparer.Ordinal)
        {
            ["Name"] = name,
            ["Namespace"] = space,
            ["IsUpgrade"] = false,
            ["IsInstall"] = true,
            ["Revision"] = 1L,
            ["Service"] = "Helm",
        };

    public static GoStruct Chart(HelmChart chart, bool root)
    {
        var metadata = chart.Metadata;
        return new(
            "struct { chart.Metadata; IsRoot bool }",
            [
                new("Name", "name", chart.Name),
                new("Home", "home", Text("home")),
                new("Sources", "sources", Strings(metadata.GetValueOrDefault("sources"))),
                new("Version", "version", chart.Version),
                new("Description", "description", Text("description")),
                new("Keywords", "keywords", Strings(metadata.GetValueOrDefault("keywords"))),
                new("Maintainers", "maintainers", Maintainers(metadata.GetValueOrDefault("maintainers"))),
                new("Icon", "icon", Text("icon")),
                new("APIVersion", "apiVersion", Text("apiVersion")),
                new("Condition", "condition", Text("condition")),
                new("Tags", "tags", Text("tags")),
                new("AppVersion", "appVersion", Text("appVersion")),
                new("Deprecated", "deprecated", metadata.GetValueOrDefault("deprecated") is true),
                new("Annotations", "annotations", Annotations(metadata.GetValueOrDefault("annotations"))),
                new("KubeVersion", "kubeVersion", Text("kubeVersion")),
                new("Dependencies", "dependencies", chart.Declared.Count is 0 ? GoTypedList.None() : GoStruct.Left),
                new("Type", "type", Text("type")),
                new("Metadata", "Metadata", GoStruct.Left) { Hidden = true },
                new("IsRoot", "IsRoot", root, false),
            ]
        );

        string Text(string key) => HelmObjects.Text(metadata.GetValueOrDefault(key));
    }

    private static string Text(object? value) =>
        value switch
        {
            string text => text,
            double number => HelmYamlReader.Number(number),
            bool flag => flag ? "true" : "false",
            _ => "",
        };

    private static GoTypedList Strings(object? value) =>
        value is List<object?> list ? GoTypedList.Strings(list.Select(Text)) : GoTypedList.None("string");

    private static GoStringMap Annotations(object? value) =>
        new(
            (value as Dictionary<string, object?> ?? []).Select(entry =>
                KeyValuePair.Create(entry.Key, (object?)Text(entry.Value))
            )
        );

    private static GoTypedList Maintainers(object? value) =>
        value is List<object?> list
            ? new(
                "*chart.Maintainer",
                list.OfType<Dictionary<string, object?>>()
                    .Select(one => new GoStruct(
                        "chart.Maintainer",
                        [
                            new("Name", "name", Text(one.GetValueOrDefault("name"))),
                            new("Email", "email", Text(one.GetValueOrDefault("email"))),
                            new("URL", "url", Text(one.GetValueOrDefault("url"))),
                        ]
                    ))
            )
            : GoTypedList.None("*chart.Maintainer");
}

/// <param name="passed">
/// It went through a function. Go then has only the struct and no pointer to it, which its methods String and GitVersion
/// need.
/// </param>
internal sealed class HelmKubeVersion(string version, string major, string minor, bool passed = false) : GoObject
{
    public override string TypeName => "chartutil.KubeVersion";

    public override string Text => passed ? $"{{{version} {major} {minor}}}" : version;

    /// <summary>Whether it prints as itself; a struct prints field by field instead.</summary>
    public bool Prints => !passed;

    public HelmKubeVersion Pass() => passed ? this : new(version, major, minor, passed: true);

    public override bool Equals(object? obj) => obj is HelmKubeVersion other && other.Version == Version;

    public override int GetHashCode() => Version.GetHashCode(StringComparison.Ordinal);

    private string Version => version;

    public override object Plain => new GoFields([new("Version", version), new("Major", major), new("Minor", minor)]);

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value)
    {
        value = name switch
        {
            "Version" => version,
            "GitVersion" or "String" when !passed => version,
            "Major" => major,
            "Minor" => minor,
            _ => null,
        };
        Expect(name, arguments, 0);
        return value is not null;
    }
}

/// <summary>What the function semver gives.</summary>
/// <param name="next">It comes from a method that raises a version, which gives no pointer.</param>
internal sealed class GoSemver(string original, NpmVersion version, bool next = false) : GoObject
{
    private readonly string _metadata = original.IndexOf('+', StringComparison.Ordinal) is >= 0 and var at
        ? original[(at + 1)..]
        : "";

    public override string TypeName => next ? "semver.Version" : "*semver.Version";

    public override string Kind => next ? "struct" : "ptr";

    /// <summary>Only public fields are copied and a version has none, so helm gives 0.0.0.</summary>
    public override GoObject Copied => new GoSemver("", HelmVersionRange.ReadVersion("0.0.0")!, next);

    public override bool Equals(object? obj) =>
        obj is GoSemver other && other.Text == Text && other.Original == original && other.Kind == Kind;

    public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);

    public override string Text => version.Text + (_metadata.Length > 0 ? "+" + _metadata : "");

    public override object Plain => Text;

    public static GoSemver? Parse(string text)
    {
        var trimmed = text is ['v', ..] ? text[1..] : text;
        return HelmVersionRange.IsVersion(trimmed) ? new(text, HelmVersionRange.ReadVersion(trimmed)!) : null;
    }

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value)
    {
        if (next)
        {
            throw HelmException.Unsupported($"{name} of a raised semantic version");
        }

        value = name switch
        {
            "IncMajor" => Raised(version.Major + 1, 0, 0),
            "IncMinor" => Raised(version.Major, version.Minor + 1, 0),
            "IncPatch" => Raised(version.Major, version.Minor, version.Patch + (version.Prerelease.Count > 0 ? 0 : 1)),
            "Major" => (ulong)version.Major,
            "Minor" => (ulong)version.Minor,
            "Patch" => (ulong)version.Patch,
            "Prerelease" => string.Join('.', version.Prerelease),
            "Metadata" => _metadata,
            "Original" => original,
            "String" => Text,
            "Compare" when arguments is [GoSemver other] => (long)Math.Sign(version.CompareTo(other.Version)),
            "Equal" when arguments is [GoSemver other] => version.CompareTo(other.Version) is 0,
            "GreaterThan" when arguments is [GoSemver other] => version.CompareTo(other.Version) > 0,
            "LessThan" when arguments is [GoSemver other] => version.CompareTo(other.Version) < 0,
            _ => throw HelmException.Unsupported($"{name} of a semantic version"),
        };
        if (name is not ("Compare" or "Equal" or "GreaterThan" or "LessThan"))
        {
            Expect(name, arguments, 0);
        }

        return true;
    }

    private static GoSemver Raised(long major, long minor, long patch)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        return new(text, HelmVersionRange.ReadVersion(text)!, next: true);
    }

    private NpmVersion Version => version;

    private string Original => original;
}

/// <summary>A moment, always in UTC: Helm takes the time zone of the machine, which would differ from one to the next.</summary>
internal sealed class GoTime(DateTime moment) : GoObject
{
    /// <summary>What <c>now</c> gives, so that a chart renders the same every time.</summary>
    public static readonly DateTime Placeholder = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public DateTime Moment { get; } = moment;

    public override string TypeName => "time.Time";

    public override string Text => GoDates.Format(Moment, "2006-01-02 15:04:05.999999999 -0700 MST");

    public override object Plain => GoDates.Format(Moment, "2006-01-02T15:04:05.999999999Z07:00");

    public override bool Equals(object? obj) => obj is GoTime other && other.Moment == Moment;

    public override int GetHashCode() => Moment.GetHashCode();

    public static long Seconds(DateTime moment) =>
        (long)Math.Floor((moment - DateTime.UnixEpoch).Ticks / (double)TimeSpan.TicksPerSecond);

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value)
    {
        if (name is "Format")
        {
            value = GoDates.Format(Moment, Name(name, arguments));
            return true;
        }

        value = name switch
        {
            "Unix" => new GoInt64(Seconds(Moment)),
            "UTC" or "Local" => this,
            "String" => Text,
            "Year" => (long)Moment.Year,
            "Day" => (long)Moment.Day,
            "Hour" => (long)Moment.Hour,
            "Minute" => (long)Moment.Minute,
            "Second" => (long)Moment.Second,
            "YearDay" => (long)Moment.DayOfYear,
            "IsZero" => Moment == DateTime.MinValue,
            _ => throw HelmException.Unsupported($"{name} of a time"),
        };
        Expect(name, arguments, 0);
        return true;
    }
}
