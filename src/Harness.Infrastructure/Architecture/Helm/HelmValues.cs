using System.Text;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// A chart ready to be rendered: the dependencies that take part (switched-off ones are gone, aliases applied) and the
/// values of the chart and all of them. The values can hold secrets: they are not logged or cached.
/// </summary>
internal sealed record HelmPrepared(
    HelmChart Chart,
    Dictionary<string, object?> Values,
    IReadOnlyList<HelmDependency> Dependencies
);

/// <summary>
/// Layers values as Helm does: a chart's own <c>values.yaml</c>, what its parents set for it, then the chosen value
/// files in order. Tables merge, everything else replaces, and null takes a default away.
/// </summary>
internal sealed class HelmValues(HelmBudget budget)
{
    private const string Global = "global";

    private readonly List<HelmDependency> _dependencies = [];

    /// <summary>Loads a chart with the archives, value files and limits of a request.</summary>
    public static HelmPrepared Prepare(
        AnalysisRepository repository,
        HelmChartReader reader,
        HelmRenderRequest request,
        HelmBudget budget
    )
    {
        var chart = request.Packed is { } packed
            ? reader.Unpack(packed) with
            {
                Supplied = false,
            }
            : reader.Load(request.Chart);
        List<HelmChart> supplied = [.. request.Archives.Select(reader.Unpack)];
        var layering = new HelmValues(budget);
        Dictionary<string, object?> chosen = new(StringComparer.Ordinal);
        foreach (var file in request.ValueFiles)
        {
            chosen = layering.Over(chosen, HelmChartReader.About(file, () => Read(repository, file, budget)));
        }

        foreach (var layer in request.Layers)
        {
            chosen = layering.Over(chosen, Read(repository, chart, layer, budget));
            if (layer.Parameters.Count > 0)
            {
                chosen = layering.Copy(chosen);
                foreach (var parameter in layer.Parameters)
                {
                    parameter.Apply(chosen, budget);
                }
            }
        }

        var active = layering.Activate(Supply(chart, supplied, 0), chosen, "", "");
        active = layering.Import(active);
        return new(active, layering.Coalesce(active, chosen), layering._dependencies);
    }

    private static Dictionary<string, object?> Read(
        AnalysisRepository repository,
        HelmChart chart,
        HelmLayer layer,
        HelmBudget budget
    )
    {
        Dictionary<string, object?> none = new(StringComparer.Ordinal);
        if (layer.Text is { } text)
        {
            try
            {
                return HelmYamlReader.Table(Encoding.UTF8.GetBytes(text), budget);
            }
            catch (HelmException error) when (error.Kind is not HelmFailureKinds.Limit)
            {
                // the reason can quote the text
                throw HelmException.Unknown("the values in the application are not YAML that harness can read");
            }
        }

        if (layer.File is { } file)
        {
            return layer.Optional && !repository.Files.Contains(file)
                ? none
                : HelmChartReader.About(file, () => Read(repository, file, budget));
        }

        if (layer.Inside is not { } inside || inside is "values.yaml")
        {
            return layer.Values ?? none;
        }

        if (chart.Files.TryGetValue(inside, out var content))
        {
            return HelmChartReader.About(inside, () => HelmYamlReader.Table(content, budget));
        }

        return layer.Optional
            ? none
            : throw new HelmException(HelmFailureKinds.Chart, "the chart has no such value file") { File = inside };
    }

    private static Dictionary<string, object?> Read(AnalysisRepository repository, string file, HelmBudget budget)
    {
        byte[] content;
        try
        {
            content = repository.ReadBytes(file, "", budget.Limits.FileBytes);
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            throw HelmException.Unknown("harness cannot read the value file");
        }

        budget.Bytes(content.Length);
        return HelmYamlReader.Table(content is [0xEF, 0xBB, 0xBF, ..] ? content[3..] : content, budget);
    }

    /// <summary>Adds the supplied charts where a declared one is missing; one in the chart's own folder wins.</summary>
    private static HelmChart Supply(HelmChart chart, List<HelmChart> supplied, int depth)
    {
        // a chart may declare itself: the depth ends that, as Helm's limit on nested charts does
        if (supplied.Count is 0 || depth > 30)
        {
            return chart;
        }

        List<HelmChart> charts = [.. chart.Subcharts];
        foreach (var declared in chart.Declared)
        {
            if (
                !charts.Exists(one => one.Name.Equals(declared.Dependency.Name, StringComparison.Ordinal))
                && declared.Find(supplied) is { } found
            )
            {
                charts.Add(found);
            }
        }

        return chart with
        {
            Subcharts = [.. charts.Select(one => Supply(one, supplied, depth + 1))],
        };
    }

    /// <summary>Drops switched-off dependencies, applies aliases, and notes how each declared one stands.</summary>
    private HelmChart Activate(HelmChart chart, Dictionary<string, object?> values, string path, string place)
    {
        HelmBudget.Stack();
        if (chart.Declared.Count is 0)
        {
            return chart;
        }

        // what is in charts/ without being declared takes part all the same
        List<HelmChart> charts =
        [
            .. chart.Subcharts.Where(one => !chart.Declared.Any(declared => declared.Find([one]) is not null)),
        ];
        charts.AddRange(
            chart
                .Declared.Select(declared =>
                    declared.Find(chart.Subcharts) is { } found ? found with { Name = declared.Key } : null
                )
                .OfType<HelmChart>()
        );
        var known = Coalesce(chart with { Subcharts = charts }, values);
        HashSet<string> off = new(StringComparer.Ordinal);
        foreach (var declared in chart.Declared)
        {
            var enabled = Enabled(declared.Dependency, known, path);
            _dependencies.Add(
                enabled
                    ? declared.Stand(chart.Subcharts, place)
                    : declared.Stand(chart.Subcharts, place) with
                    {
                        State = HelmDependencyStates.Disabled,
                    }
            );
            if (!enabled)
            {
                off.Add(declared.Key);
            }
        }

        return chart with
        {
            Declared = [.. chart.Declared.Where(declared => !off.Contains(declared.Key))],
            Subcharts =
            [
                .. charts
                    .Where(one => !off.Contains(one.Name))
                    .Select(one =>
                        Activate(
                            one,
                            known,
                            $"{path}{one.Name}.",
                            $"{place}{(place.Length > 0 ? "/" : "")}charts/{one.Name}"
                        )
                    ),
            ],
        };
    }

    /// <summary>The first condition that is a boolean decides; without one, the tags; otherwise it takes part.</summary>
    private static bool Enabled(HelmDependency dependency, Dictionary<string, object?> values, string path)
    {
        foreach (var condition in (dependency.Condition ?? "").Trim().Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (At(values, path + condition) is bool enabled)
            {
                return enabled;
            }
        }

        var tags = values.GetValueOrDefault("tags") as Dictionary<string, object?>;
        List<bool> set = [.. dependency.Tags.Select(tag => tags?.GetValueOrDefault(tag)).OfType<bool>()];
        return set.Count is 0 || set.Contains(true);
    }

    private static object? At(Dictionary<string, object?> values, string path)
    {
        object? value = values;
        foreach (var part in path.Split('.'))
        {
            value = (value as Dictionary<string, object?>)?.GetValueOrDefault(part);
        }

        return value;
    }

    /// <summary>
    /// Takes over what charts import from their dependencies, deepest first, as defaults of the importing chart.
    /// Helm does this for every chart that declares a dependency, and keeps the nulls for the layers to come.
    /// </summary>
    private HelmChart Import(HelmChart chart)
    {
        HelmBudget.Stack();
        chart = chart with { Subcharts = [.. chart.Subcharts.Select(Import)] };
        if (chart.Declared.Count is 0)
        {
            return chart;
        }

        var values = Coalesce(chart, new(StringComparer.Ordinal), keepNull: true);
        Dictionary<string, object?> imported = new(StringComparer.Ordinal);
        foreach (var declared in chart.Declared)
        {
            foreach (var import in declared.Imports)
            {
                if (At(values, $"{declared.Key}.{import.Child}") is not Dictionary<string, object?> table)
                {
                    continue;
                }

                var target = Copy(table);
                foreach (var part in import.Parent.Split('.', StringSplitOptions.RemoveEmptyEntries).Reverse())
                {
                    target = new(StringComparer.Ordinal) { [part] = target };
                }

                Fill(imported, target, keepNull: true);
            }
        }

        Fill(values, imported, keepNull: true);
        return chart with { Defaults = values };
    }

    /// <summary>The values a chart renders with, each subchart's under its name.</summary>
    private Dictionary<string, object?> Coalesce(
        HelmChart chart,
        Dictionary<string, object?> values,
        bool keepNull = false
    )
    {
        var result = Copy(values);
        Layer(chart, result, keepNull);
        return result;
    }

    private void Layer(HelmChart chart, Dictionary<string, object?> values, bool keepNull)
    {
        HelmBudget.Stack();
        foreach (var (key, preset) in Copy(chart.Defaults))
        {
            if (!values.TryGetValue(key, out var value))
            {
                values[key] = preset;
            }
            else if (value is null && !keepNull)
            {
                values.Remove(key);
            }
            else if (value is Dictionary<string, object?> table && preset is Dictionary<string, object?> defaults)
            {
                // nulls for a subchart stay until the subchart's own defaults are layered under them
                Fill(
                    table,
                    defaults,
                    keepNull || chart.Subcharts.Any(one => one.Name.Equals(key, StringComparison.Ordinal))
                );
            }
        }

        foreach (var subchart in chart.Subcharts)
        {
            if (!values.TryGetValue(subchart.Name, out var own))
            {
                values[subchart.Name] = own = new Dictionary<string, object?>(StringComparer.Ordinal);
            }

            if (own is not Dictionary<string, object?> table)
            {
                throw HelmException.Chart(
                    $"the values set '{subchart.Name}' to something that is not a table, but it is the name of a dependency"
                );
            }

            ShareGlobals(values, table);
            Layer(subchart, table, keepNull);
        }
    }

    /// <summary>A parent's globals reach every subchart, over the subchart's own.</summary>
    private void ShareGlobals(Dictionary<string, object?> parent, Dictionary<string, object?> child)
    {
        if (!child.TryGetValue(Global, out var own))
        {
            own = new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        if (
            own is not Dictionary<string, object?> target
            || (parent.TryGetValue(Global, out var given) && given is not Dictionary<string, object?>)
        )
        {
            return;
        }

        foreach (var (key, value) in given as Dictionary<string, object?> ?? [])
        {
            switch (value, target.GetValueOrDefault(key))
            {
                case (Dictionary<string, object?> table, var present):
                    var shared = Copy(table);
                    if (present is Dictionary<string, object?> under)
                    {
                        Fill(shared, under, keepNull: true);
                    }
                    else if (target.ContainsKey(key))
                    {
                        break;
                    }

                    target[key] = shared;
                    break;
                case (_, Dictionary<string, object?>):
                    break;
                default:
                    target[key] = value;
                    break;
            }
        }

        child[Global] = target;
    }

    /// <summary>
    /// Puts defaults under a table. A null in the table takes a default away; <paramref name="keepNull"/> leaves the
    /// null there, for the next layer.
    /// </summary>
    private static void Fill(Dictionary<string, object?> table, Dictionary<string, object?> defaults, bool keepNull)
    {
        HelmBudget.Stack();
        foreach (var (key, preset) in defaults)
        {
            if (!table.TryGetValue(key, out var value))
            {
                table[key] = preset;
            }
            else if (value is null && preset is not null && !keepNull)
            {
                table.Remove(key);
            }
            else if (value is Dictionary<string, object?> inner && preset is Dictionary<string, object?> under)
            {
                Fill(inner, under, keepNull);
            }
        }
    }

    /// <summary>A later value file over the earlier ones; a null replaces, and takes effect on the chart's defaults.</summary>
    private Dictionary<string, object?> Over(Dictionary<string, object?> below, Dictionary<string, object?> above)
    {
        HelmBudget.Stack();
        Dictionary<string, object?> result = new(below, StringComparer.Ordinal);
        foreach (var (key, value) in above)
        {
            budget.Value();
            result[key] =
                value is Dictionary<string, object?> table
                && below.GetValueOrDefault(key) is Dictionary<string, object?> under
                    ? Over(under, table)
                    : value;
        }

        return result;
    }

    /// <summary>A deep copy: YAML aliases share tables, and layering changes them in place.</summary>
    private Dictionary<string, object?> Copy(Dictionary<string, object?> table)
    {
        HelmBudget.Stack();
        Dictionary<string, object?> copy = new(table.Count, StringComparer.Ordinal);
        foreach (var (key, value) in table)
        {
            copy[key] = Copy(value);
        }

        return copy;
    }

    private object? Copy(object? value)
    {
        budget.Value();
        switch (value)
        {
            case Dictionary<string, object?> table:
                return Copy(table);
            case List<object?> list:
                HelmBudget.Stack();
                return list.ConvertAll(Copy);
            default:
                return value;
        }
    }
}
