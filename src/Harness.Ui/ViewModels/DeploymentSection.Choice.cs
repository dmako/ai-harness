using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Navigation;

namespace Harness.Ui.ViewModels;

/// <summary>Something to show: a chart, an application, a folder of manifests, or all of them as the overview.</summary>
public sealed record DeployedPick(DeployedFrom From, string Name, string Detail)
{
    public string Label => Detail.Length > 0 ? $"{Name}, {Detail}" : Name;
}

public sealed partial class DeploymentSection
{
    /// <summary>How the root of a repository is written in an address.</summary>
    private const string Root = ".";

    /// <summary>Takes the choices the address names; those it does not name stay as they are.</summary>
    public void Show(Route route)
    {
        if (Wished(route, _choice) is { } wished)
        {
            Choose(wished);
        }
        else if (HasContent)
        {
            Readdress();
        }
    }

    /// <summary>What an address, or the text that is kept for the project, asks for; null when it names nothing.</summary>
    private static Choice? Wished(Route route, Choice now)
    {
        if (route.Option("application") is { } application)
        {
            return new(new(DeployedKind.Application, application), null);
        }
        if (route.Option("manifests") is { } folder)
        {
            return new(new(DeployedKind.Manifests, folder is Root ? "" : folder), null);
        }
        if (route.Option("show") is "overview")
        {
            return new(new(DeployedKind.Overview, ""), null);
        }
        var chart = route.Option("chart");
        var environment = route.Option("environment");
        var compare = route.Option("compare");
        if (chart is null && environment is null && compare is null)
        {
            return null;
        }
        var same = chart is null || chart == now.Chart;
        return new(
            new(DeployedKind.Chart, chart ?? now.Chart, environment ?? (same ? now.From.Environment : null)),
            compare
        );
    }

    private void Choose(Choice wanted)
    {
        if (wanted == _choice)
        {
            return;
        }
        _choice = wanted;
        if (!HasContent)
        {
            return; // settled once it is known what there is
        }
        Settle();
        if (_choice != _drawn)
        {
            _ = DrawAsync();
        }
    }

    /// <summary>
    /// Makes the choice one that exists: what is gone gives way to what is shown first, a chart's environment to the
    /// chart's own values, with a word about it. Then the combos, the address and what is remembered follow.
    /// </summary>
    private void Settle()
    {
        Notice = null;
        var wished = _choice.From;
        var gone = wished is { Kind: not DeployedKind.None, Id: not null } && !IsHere(wished);
        if (gone || wished.Id is null || wished.Kind is DeployedKind.None)
        {
            var chart = wished.Kind is DeployedKind.Chart && _charts.Count > 0;
            _choice = (chart, gone) switch
            {
                (true, false) => _choice with { From = FirstChart() with { Environment = wished.Environment } },
                (true, true) => new(FirstChart(), null),
                _ => new(First(), null),
            };
        }
        if (gone && _choice.From.Kind is not DeployedKind.None)
        {
            Notice = $"There is no {Words(wished)} any more, so this is {NameOf(_choice.From)}.";
        }
        var environments = _charts.FirstOrDefault(one => one.Chart.Path == _choice.Chart)?.Environments ?? [];
        if (_choice.Chart is not null)
        {
            SettleEnvironment(environments);
        }
        Offer(environments);
        if (_choice.From.Kind is not DeployedKind.None)
        {
            _services.Host.Preferences.Set(Preference(ProjectId!), OptionsOf(_choice with { Compare = null }, true));
        }
        Readdress();
    }

    private void SettleEnvironment(IReadOnlyList<HelmEnvironment> environments)
    {
        var environment = environments.FirstOrDefault(one => one.Id == _choice.From.Environment);
        if (environment is null)
        {
            environment = environments.Count > 0 ? environments[0] : null;
            if (_choice.From.Environment is { } gone && environment is not null)
            {
                Notice = $"There is no environment “{gone}” any more, so this is {environment.Name}.";
            }
        }
        var compare = environments.FirstOrDefault(one => one.Id == _choice.Compare && one.Id != environment?.Id);
        if (_choice.Compare is { } missing && compare is null && missing != environment?.Id)
        {
            Notice = $"{Notice} There is no environment “{missing}” to compare with.".TrimStart();
        }
        _choice = new(_choice.From with { Environment = environment?.Id }, compare?.Id);
    }

    private bool IsHere(DeployedFrom from) =>
        from.Kind switch
        {
            DeployedKind.Chart => _charts.Any(one => one.Chart.Path == from.Id),
            DeployedKind.Application => _applications.Any(one => one.Id == from.Id),
            DeployedKind.Manifests => _folders.Any(one => one.Path == from.Id),
            DeployedKind.Overview => HasOverview,
            _ => false,
        };

    /// <summary>
    /// The overview is worth a page once there is an application or a folder of manifests, and something beside it: a
    /// repository with nothing but charts has its charts to choose, as before.
    /// </summary>
    private bool HasOverview =>
        _applications.Count + _folders.Count > 0 && _applications.Count + _folders.Count + _charts.Count > 1;

    /// <summary>
    /// What is shown when nothing was asked for: the chart, unless the repository is more about its applications (one
    /// chart beside many of them) or has none.
    /// </summary>
    private DeployedFrom First()
    {
        if (_charts.Count > 0 && _charts.Count >= _applications.Count)
        {
            return FirstChart();
        }
        if (HasOverview)
        {
            return new(DeployedKind.Overview, "");
        }
        return (_applications, _folders) switch
        {
            ([var one, ..], _) => new(DeployedKind.Application, one.Id),
            (_, [var one, ..]) => new(DeployedKind.Manifests, one.Path),
            _ => default,
        };
    }

    private DeployedFrom FirstChart() =>
        new(
            DeployedKind.Chart,
            (_charts.FirstOrDefault(one => one.Chart is { Library: false, Error: null }) ?? _charts[0]).Chart.Path
        );

    private static string Words(DeployedFrom gone) =>
        gone.Kind switch
        {
            DeployedKind.Chart => $"chart in “{Place(gone.Id!)}”",
            DeployedKind.Application => $"application “{gone.Id}”",
            DeployedKind.Manifests => $"manifest in “{Place(gone.Id!)}”",
            _ => "overview",
        };

    private string NameOf(DeployedFrom from) =>
        from.Kind switch
        {
            DeployedKind.Chart => _charts.First(one => one.Chart.Path == from.Id).Chart.Name,
            DeployedKind.Application => _applications.First(one => one.Id == from.Id).Name,
            DeployedKind.Manifests => Place(from.Id!),
            _ => "the overview",
        };

    private static string Place(string folder) => folder.Length > 0 ? folder : "the repository's root";

    /// <summary>Fills the combos with what there is and sets them to the choice.</summary>
    private void Offer(IReadOnlyList<HelmEnvironment> environments)
    {
        _taking = true;
        DeployedPick[] picks =
        [
            .. HasOverview
                ? [new DeployedPick(new(DeployedKind.Overview, ""), "Overview", "all of it")]
                : Array.Empty<DeployedPick>(),
            .. _applications.Select(one => new DeployedPick(
                new(DeployedKind.Application, one.Id),
                one.Name,
                one.IsSet ? "an ApplicationSet" : "an application"
            )),
            .. _charts.Select(one => new DeployedPick(
                new(DeployedKind.Chart, one.Chart.Path),
                one.Chart.Name.Length > 0 ? one.Chart.Name : Place(one.Chart.Path),
                (HasOverview ? "the chart in " : "")
                    + (one.Chart.Library ? $"{Place(one.Chart.Path)}, a library" : Place(one.Chart.Path))
            )),
            .. _folders.Select(one => new DeployedPick(
                new(DeployedKind.Manifests, one.Path),
                Place(one.Path),
                Shell.Plural(one.Resources, "manifest")
            )),
        ];
        var names = environments.ToDictionary(one => one.Id, one => one.Name, StringComparer.Ordinal);
        EnvironmentPick[] settings =
        [
            .. environments.Select(one => new EnvironmentPick(one.Id, one.Name, Detail(one))),
        ];
        if (!Picks.SequenceEqual(picks))
        {
            Picks = picks;
        }
        if (!Environments.SequenceEqual(settings))
        {
            Environments = settings;
        }
        EnvironmentPick[] others =
            settings.Length > 0
                ? [new("", "nothing", ""), .. settings.Where(one => one.Id != _choice.From.Environment)]
                : [];
        if (!Comparisons.SequenceEqual(others))
        {
            Comparisons = others;
        }
        var chosen = _choice.From with { Environment = null };
        Picked = Picks.FirstOrDefault(one => one.From == chosen);
        Environment = Environments.FirstOrDefault(one => one.Id == _choice.From.Environment);
        Compare = Comparisons.FirstOrDefault(one => one.Id == (_choice.Compare ?? ""));
        PickLabel = _applications.Count + _folders.Count > 0 ? "Show" : "Chart";
        _taking = false;

        string Detail(HelmEnvironment one) =>
            one.Kind switch
            {
                "defaults" => "the chart's own values",
                "layer" => "a layer over " + names.GetValueOrDefault(one.Over ?? "", one.Over ?? "the chart's values"),
                _ => "",
            };
    }

    partial void OnPickedChanged(DeployedPick? value)
    {
        if (_taking || value is null || value.From == _choice.From with { Environment = null })
        {
            return;
        }
        if (value.From.Kind is not DeployedKind.Chart)
        {
            Choose(new(value.From, null));
            return;
        }
        // an environment of the same name is what someone comparing charts wants; without one, the chart's own values
        var there = _charts.First(one => one.Chart.Path == value.From.Id).Environments.Select(one => one.Id).ToArray();
        Choose(new(value.From with { Environment = Known(_choice.From.Environment) }, Known(_choice.Compare)));

        string? Known(string? id) => there.Contains(id) ? id : null;
    }

    partial void OnEnvironmentChanged(EnvironmentPick? value)
    {
        if (_taking || value is null || value.Id == _choice.From.Environment)
        {
            return;
        }
        // choosing the one compared with turns the comparison round
        var compare = _choice.Compare == value.Id ? _choice.From.Environment : _choice.Compare;
        Choose(new(_choice.From with { Environment = value.Id }, compare));
    }

    partial void OnCompareChanged(EnvironmentPick? value)
    {
        if (!_taking && value is not null)
        {
            Choose(_choice with { Compare = value.Id.Length > 0 ? value.Id : null });
        }
    }

    /// <summary>
    /// The address names what is chosen, so that it can be shared and survives a reload; the history gets no entry for
    /// it. After this turn: the shell may be in the middle of showing the address.
    /// </summary>
    private void Readdress() =>
        Dispatcher.UIThread.Post(() =>
        {
            var navigation = _services.Host.Navigation;
            if (
                Held
                || _choice.From is { Kind: DeployedKind.None } or { Kind: DeployedKind.Chart, Environment: null }
                || navigation.Current is not { Page: "project", View: "architecture", Item: "" or "deployment" } route
                || route.Id != ProjectId
            )
            {
                return;
            }
            var wanted = route with { Item = "deployment", Options = OptionsOf(_choice, Picks.Count > 1) };
            if (wanted.Href != route.Href)
            {
                navigation.Replace(wanted.Href);
            }
        });

    /// <summary>The choice as an address has it.</summary>
    /// <param name="named">Whether the chart is named; not in the address of a repository with a single one.</param>
    private static string OptionsOf(Choice choice, bool named) =>
        choice.From switch
        {
            { Kind: DeployedKind.Overview } => Route.OptionsOf(("show", "overview")),
            { Kind: DeployedKind.Application, Id: var id } => Route.OptionsOf(("application", id)),
            { Kind: DeployedKind.Manifests, Id: var folder } => Route.OptionsOf(
                ("manifests", folder is "" ? Root : folder)
            ),
            var chart => Route.OptionsOf(
                ("chart", named ? chart.Id : null),
                ("environment", chart.Environment),
                ("compare", choice.Compare)
            ),
        };

    /// <summary>The page of a choice, for a link to it.</summary>
    private string HrefOf(DeployedFrom from) => HrefOf(ProjectId!, from);

    private static string HrefOf(string project, DeployedFrom from) =>
        (
            Route.Home with
            {
                Page = "project",
                Id = project,
                View = "architecture",
                Item = "deployment",
                Options = OptionsOf(new(from, null), true),
            }
        ).Href;

    /// <summary>Goes to something else of this page, or of another project's; Back leads here again.</summary>
    [RelayCommand]
    private void Open(string href) => _services.Host.Navigation.Go(href);

    /// <summary>What is shown, and the environment a chart is compared with; null for none.</summary>
    private readonly record struct Choice(DeployedFrom From, string? Compare)
    {
        public string? Chart => From.Kind is DeployedKind.Chart ? From.Id : null;
    }
}
