using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Controls;

namespace Harness.Ui.ViewModels;

public sealed partial class DeploymentSection
{
    /// <summary>
    /// The kinds there are, with their counts. Access and other resources are off until asked for, unless they are what
    /// differs; what was switched by hand stays so in every environment.
    /// </summary>
    private void Filter()
    {
        var kinds = _nodes
            .GroupBy(node => node.Resource.Kind, StringComparer.Ordinal)
            .Select(group =>
                (
                    Kind: group.Key,
                    Group: GroupOf(group.First().Resource),
                    Count: group.Count(),
                    Differs: group.Any(node => node.Change is not null)
                )
            )
            .OrderBy(one => one.Group)
            .ThenBy(one => one.Kind, StringComparer.Ordinal)
            .ToArray();
        // a chart's hundreds are read without them; a folder of few manifests is shown as it is
        var whole =
            _drawn?.Chart is null
            && (_nodes.Count <= Crowded || kinds.All(one => Groups[one.Group].Group is "access" or "other"));
        _taking = true;
        Lists.Sync(
            Chips,
            kinds,
            one => one.Kind,
            chip => chip.Key,
            one => new FilterChip(one.Kind, Label(one.Kind, one.Count), one.Count, Toggled) { On = On(one) },
            (chip, one) =>
            {
                chip.Label = Label(one.Kind, one.Count);
                chip.Count = one.Count;
                chip.On = On(one);
            }
        );
        _taking = false;
        OnPropertyChanged(nameof(HasChips));

        static string Label(string kind, int count) => $"{kind} {count.ToString(CultureInfo.InvariantCulture)}";

        bool On((string Kind, int Group, int Count, bool Differs) one) =>
            _kinds.TryGetValue(one.Kind, out var on)
                ? on
                : whole || one.Differs || Groups[one.Group].Group is not ("access" or "other");
    }

    private static int GroupOf(DeployedResource one)
    {
        var at = Array.FindIndex(Groups, group => group.Group == one.Group);
        return at < 0 ? Groups.Length - 1 : at;
    }

    private void Toggled(FilterChip chip)
    {
        if (_taking)
        {
            return;
        }
        _kinds[chip.Key] = chip.On;
        Draw();
    }

    [RelayCommand]
    private void AllKinds() => Switch(true);

    [RelayCommand]
    private void NoKinds() => Switch(false);

    private void Switch(bool on)
    {
        _taking = true;
        foreach (var chip in Chips)
        {
            _kinds[chip.Key] = chip.On = on;
        }
        _taking = false;
        Draw();
    }

    partial void OnOnlyDifferencesChanged(bool value) => Draw();

    /// <summary>The rows and lines of what the filter leaves.</summary>
    private void Draw()
    {
        var on = Chips.Where(chip => chip.On).Select(chip => chip.Key).ToHashSet(StringComparer.Ordinal);
        var only = OnlyDifferences && _comparison is not null;
        var linked = LinkedOf is { } root ? LinkedWith(root) : null;
        var shown = _nodes
            .Where(node => on.Contains(node.Resource.Kind) && (!only || node.Change is not null))
            .Where(node => linked is null || linked.Contains(node.Resource.Id))
            .ToArray();
        var ids = shown.Select(node => node.Resource.Id).ToHashSet(StringComparer.Ordinal);
        if (Selected is { } selected && !ids.Contains(selected))
        {
            Selected = null;
        }
        Big = shown.Length > Crowded;
        Edges =
        [
            .. (_deployment?.Links ?? [])
                .Where(link => ids.Contains(link.From) && ids.Contains(link.To))
                .Select(link => new GraphEdge(link.From, link.To, link.Optional)),
        ];
        Rows =
        [
            .. shown
                .GroupBy(node => GroupOf(node.Resource))
                .OrderBy(group => group.Key)
                .Select(
                    (group, index) =>
                        new GraphRow(
                            Groups[group.Key].Label,
                            [
                                .. group
                                    .OrderBy(node => node.Resource.Kind, StringComparer.Ordinal)
                                    .ThenBy(node => node.Resource.Name, StringComparer.Ordinal)
                                    .Select(node => NodeOf(node, Groups[group.Key].Role)),
                            ],
                            index % 2 is 0
                        )
                ),
        ];
        AllHidden = shown.Length is 0 && _nodes.Count > 0;
    }

    /// <summary>The resource, all it leads to and all that leads to it, over any number of links.</summary>
    private HashSet<string> LinkedWith(string root)
    {
        var links = _deployment?.Links ?? [];
        var to = links.ToLookup(link => link.From, link => link.To, StringComparer.Ordinal);
        var from = links.ToLookup(link => link.To, link => link.From, StringComparer.Ordinal);
        HashSet<string> all = new(StringComparer.Ordinal);
        foreach (var next in new[] { to, from })
        {
            HashSet<string> seen = new(StringComparer.Ordinal) { root };
            Queue<string> open = new([root]);
            while (open.TryDequeue(out var id))
            {
                foreach (var other in next[id].Where(seen.Add))
                {
                    open.Enqueue(other);
                }
            }
            all.UnionWith(seen);
        }
        return all;
    }

    /// <summary>Leaves only what the selected resource is linked with: how a chart of hundreds is read.</summary>
    [RelayCommand]
    private void ShowLinked()
    {
        LinkedOf = Selected;
        Draw();
    }

    [RelayCommand]
    private void ShowWhole()
    {
        LinkedOf = null;
        Draw();
        if (Selected is { } selected)
        {
            Reveal?.Invoke(selected);
        }
    }

    private static GraphNode NodeOf(Node node, string? role)
    {
        var one = node.Resource;
        var meta = one.Origin switch
        {
            "external" => one.Kind + ", from elsewhere",
            "made" => one.Kind + ", made in the cluster",
            _ => one.Kind,
        };
        var tip = one.Namespace is { Length: > 0 } space ? $"{one.Name}\n{meta} in {space}" : $"{one.Name}\n{meta}";
        return new(one.Id, one.Name, meta, node.Change?.State, tip, role, node.Change?.State);
    }

    partial void OnSelectedChanged(string? value)
    {
        Stop(ref _reading);
        if (value is not null && IsOverview)
        {
            Open(value);
        }
        else if (value is not null && _byId.ContainsKey(value))
        {
            ShowPanel(fresh: true);
            _ = ReadAsync();
        }
    }

    [RelayCommand]
    private void Unselect() => Selected = null;

    /// <summary>Selects a linked resource; one the filter hides has its kind switched on.</summary>
    [RelayCommand]
    private void Pick(LinkedRow row)
    {
        if (!_byId.TryGetValue(row.Id, out var node))
        {
            return;
        }
        if (OnlyDifferences && node.Change is null)
        {
            OnlyDifferences = false;
        }
        if (LinkedOf is { } root && !LinkedWith(root).Contains(row.Id))
        {
            LinkedOf = null;
            Draw();
        }
        if (Chips.FirstOrDefault(chip => chip.Key == node.Resource.Kind) is { On: false } chip)
        {
            chip.On = true;
        }
        Selected = row.Id;
        Reveal?.Invoke(row.Id);
    }

    private void ShowPanel(bool fresh)
    {
        var node = _byId[Selected!];
        var links = _deployment?.Links ?? [];
        LinkedRow Row(string id, string how, bool optional)
        {
            var one = _byId[id].Resource;
            return new(id, optional ? how + ", if there" : how, one.Name, one.Kind);
        }
        Panel.Show(
            node.Resource,
            ChangeLine(node),
            [
                .. links
                    .Where(one => one.From == Selected && _byId.ContainsKey(one.To))
                    .Select(one => Row(one.To, Out(one.Kind), one.Optional)),
            ],
            [
                .. links
                    .Where(one => one.To == Selected && _byId.ContainsKey(one.From))
                    .Select(one => Row(one.From, In(one.Kind), one.Optional)),
            ],
            [
                .. (node.Change?.Fields ?? []).Select(one => new FieldRow(
                    one.Path,
                    one.From ?? "not set",
                    one.To ?? "not set"
                )),
            ],
            fresh
        );
    }

    private string? ChangeLine(Node node)
    {
        if (_comparison is null)
        {
            return null;
        }
        var other = Compare?.Name;
        var secret = node.Resource.Kind is "Secret" ? " A Secret's values are not compared." : "";
        return node.Change switch
        {
            { State: "added" } => $"Added: {other} does not have it.",
            { State: "removed" } => $"Removed: only {other} has it. This is how it is there.",
            { Cut: true, Fields.Count: 0 } => $"Changed against {other}, in more than harness lists; compare the YAML.",
            { Cut: true } => $"Changed against {other}; these are the first differences.{secret}",
            { } => $"Changed against {other}.{secret}",
            null when node.Resource.Origin is "declared" => $"The same in {other}.{secret}",
            null => null,
        };
    }

    private static string Out(string kind) =>
        kind switch
        {
            "routes" => "routes to",
            _ => kind,
        };

    private static string In(string kind) =>
        kind switch
        {
            "routes" => "gets traffic from",
            "selects" => "selected by",
            "uses" => "used by",
            "scales" => "scaled by",
            "protects" => "protected by",
            "restricts" => "restricted by",
            "binds" => "bound by",
            "makes" => "made by",
            _ => kind,
        };

    /// <summary>The selected resource's YAML; one that is only in the other environment is read from there.</summary>
    private async Task ReadAsync()
    {
        Stop(ref _reading);
        if (Held || Selected is not { } id || _drawn is not { } drawn)
        {
            return;
        }
        var node = _byId[id];
        if (node.Resource.Origin is not "declared")
        {
            Panel.Write(null);
            return;
        }
        var removed = node.Change is { State: "removed" };
        var stop = _reading = new();
        var token = stop.Token;
        if (Panel.YamlText is null)
        {
            Panel.YamlNote = "Reading…";
        }
        try
        {
            var text = await _services.Api.DeployedResourceAsync(
                ProjectId!,
                removed ? drawn.From with { Environment = drawn.Compare } : drawn.From,
                removed ? node.Change!.FromId! : id,
                token
            );
            if (_reading == stop)
            {
                Panel.Write(text);
                if (removed)
                {
                    Panel.Describe(text.Resource);
                }
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (_reading == stop)
            {
                Panel.Write(null);
                Panel.YamlNote = "Could not read it: " + exception.Message;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { /* Another one was selected, or the page was left. */
        }
        finally
        {
            if (_reading == stop)
            {
                Stop(ref _reading);
            }
        }
    }
}
