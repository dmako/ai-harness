using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Highlighting;

namespace Harness.Ui.ViewModels;

/// <summary>A fact of a resource: its name and what it is.</summary>
public sealed record FactRow(string Label, string Value);

/// <summary>A resource linked to the selected one: how, and which.</summary>
public sealed record LinkedRow(string Id, string How, string Name, string Kind)
{
    public string AccessibleName => $"{How} {Kind} {Name}";
}

/// <summary>A field that differs between the two environments compared.</summary>
public sealed record FieldRow(string Path, string From, string To);

/// <summary>
/// The selected resource beside the graph: its facts, the keys it holds, what it uses and what uses it, where it is
/// written, what differs, and its YAML. The same controls serve one resource after another.
/// </summary>
public sealed partial class DeployedPanel : ObservableObject
{
    /// <summary>Lines of YAML shown at once: a text of thousands takes seconds to lay out in the browser.</summary>
    public const int YamlLines = 200;

    /// <summary>A longer line is shown up to here; what is copied has it whole.</summary>
    private const int YamlWidth = 400;

    private string[] _lines = [];

    /// <summary>Goes on from one part to the next, so a block of text across the border keeps its colour.</summary>
    private CodeTextReader _reader = new(null);

    public ObservableCollection<FactRow> Facts { get; } = [];
    public Capped<LinkedRow> Uses { get; } = new(8);
    public Capped<LinkedRow> UsedBy { get; } = new(8);
    public Capped<FieldRow> Fields { get; } = new(8);

    /// <summary>What is shown comes from an application or plain manifests, so there is no chart to speak of.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileHead))]
    public partial bool Plain { get; set; }

    public string FileHead => Plain ? "File" : "Template";

    /// <summary>The YAML in parts of <see cref="YamlLines"/> lines, as many as were asked for.</summary>
    public ObservableCollection<CodeText> Yaml { get; } = [];

    [ObservableProperty]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    public partial string Line { get; private set; } = "";

    /// <summary>Why the chart has no text for it, or null for one it declares.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOrigin))]
    public partial string? Origin { get; private set; }

    /// <summary>How it differs from the other environment, in a sentence.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChange))]
    public partial string? Change { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeys))]
    public partial string? Keys { get; private set; }

    [ObservableProperty]
    public partial string KeysHead { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsSecret { get; private set; }

    /// <summary>The template's path as the chart has it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFile), nameof(HasPacked))]
    public partial string? File { get; private set; }

    /// <summary>The template in the repository as path:line, to open it; null when it is in a packed chart.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlace), nameof(HasPacked))]
    public partial string? Place { get; private set; }

    /// <summary>What stands in for the YAML: that it is read, or why it could not be.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasYamlNote))]
    public partial string? YamlNote { get; set; }

    /// <summary>The whole YAML as answered, for Copy.</summary>
    [ObservableProperty]
    public partial string? YamlText { get; private set; }

    public bool HasLinks => Uses.HasRows || UsedBy.HasRows;
    public bool HasOrigin => Origin is not null;
    public bool HasChange => Change is not null;
    public bool HasKeys => Keys is not null;
    public bool HasFile => File is { Length: > 0 };
    public bool HasPlace => Place is not null;
    public bool HasPacked => HasFile && !HasPlace;
    public bool HasYaml => _lines.Length > 0;
    public bool HasYamlNote => YamlNote is not null;
    public bool HasMoreYaml => _lines.Length > Yaml.Count * YamlLines;

    public string MoreYamlLabel
    {
        get
        {
            var left = _lines.Length - (Yaml.Count * YamlLines);
            return left <= YamlLines
                ? $"Show {Shell.Plural(left, "more line")}"
                : $"Show {YamlLines} of {left.ToString(CultureInfo.InvariantCulture)} more lines";
        }
    }

    /// <summary>Shows a resource without its YAML, which is read after it.</summary>
    public void Show(
        DeployedResource resource,
        string? change,
        IReadOnlyList<LinkedRow> uses,
        IReadOnlyList<LinkedRow> usedBy,
        IReadOnlyList<FieldRow> fields,
        bool fresh
    )
    {
        Name = resource.Name;
        Line = string.Join(
            " · ",
            new[]
            {
                resource.Kind,
                resource.ApiVersion,
                resource.Namespace is { Length: > 0 } space ? "namespace " + space : "",
            }.Where(part => part.Length > 0)
        );
        Change = change;
        Uses.Show(uses, fresh);
        UsedBy.Show(usedBy, fresh);
        Fields.Show(fields, fresh);
        OnPropertyChanged(nameof(HasLinks));
        Describe(resource);
        if (fresh)
        {
            Write(null);
        }
    }

    /// <summary>What the resource itself says, apart from its links.</summary>
    public void Describe(DeployedResource resource)
    {
        Origin = resource.Origin switch
        {
            "external" when Plain =>
                "It is named here but not declared: something else has to put it into the cluster.",
            "external" => "The chart names it but does not declare it: something else has to put it into the cluster.",
            "made" when Plain => "Not written anywhere: another resource creates it in the cluster.",
            "made" => "Not written in the chart: another resource creates it in the cluster.",
            _ => null,
        };
        IsSecret = resource.Kind is "Secret";
        KeysHead = $"Keys ({resource.Keys.Count.ToString(CultureInfo.InvariantCulture)})";
        Keys = resource.Keys.Count > 0 ? string.Join('\n', resource.Keys) : null;
        File = resource.File;
        Place = resource.Path is { Length: > 0 } path ? path + ":1" : null;
        Lists.Sync(Facts, FactsOf(resource));
    }

    /// <summary>Shows the YAML, its first lines; null while there is none.</summary>
    public void Write(ResourceText? text)
    {
        YamlText = text?.Yaml;
        _lines = text is null ? [] : text.Yaml.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        YamlNote = text is { Cut: true } ? "It is longer than harness answers: the end is missing." : null;
        _reader = new(CodeLanguages.Find("yaml"));
        Yaml.Clear();
        MoreYaml();
    }

    [RelayCommand]
    private void MoreYaml()
    {
        if (HasMoreYaml)
        {
            Yaml.Add(_reader.Read(_lines.Skip(Yaml.Count * YamlLines).Take(YamlLines), YamlWidth));
        }
        foreach (var name in new[] { nameof(HasYaml), nameof(HasMoreYaml), nameof(MoreYamlLabel) })
        {
            OnPropertyChanged(name);
        }
    }

    private static IEnumerable<FactRow> FactsOf(DeployedResource one)
    {
        if (one.Replicas is { Length: > 0 } replicas)
        {
            yield return new("Replicas", replicas);
        }
        if (one.Type is { Length: > 0 } type)
        {
            yield return new("Type", type);
        }
        if (one.Schedule is { Length: > 0 } schedule)
        {
            yield return new("Schedule", schedule);
        }
        if (one.Storage is { Length: > 0 } storage)
        {
            yield return new("Storage", storage);
        }
        if (one.Images.Count > 0)
        {
            yield return new(
                one.Images.Count is 1 ? "Image" : "Images",
                one.Images.Count is 1 ? one.Images[0].Image : string.Join('\n', one.Images.Select(ImageOf))
            );
        }
        if (one.Ports.Count > 0)
        {
            yield return new(one.Ports.Count is 1 ? "Port" : "Ports", string.Join('\n', one.Ports.Select(PortOf)));
        }
        if (one.Hosts.Count > 0)
        {
            yield return new(one.Hosts.Count is 1 ? "Host" : "Hosts", string.Join('\n', one.Hosts));
        }
        if (one.Hook is { Length: > 0 } hook)
        {
            yield return new("Helm hook", hook);
        }
        if (!one.Known)
        {
            yield return new("Kind", "not known to harness, so its links may be missing");
        }
    }

    private static string ImageOf(DeployedImage image) =>
        $"{image.Image} ({image.Container}{(image.Init ? ", runs first" : "")})";

    private static string PortOf(DeployedPort port)
    {
        var target = port.Target is { Length: > 0 } to && to != port.Port ? " to " + to : "";
        var name = port.Name is { Length: > 0 } called ? $" ({called})" : "";
        var protocol = port.Protocol is "" or "TCP" ? "" : " " + port.Protocol;
        return port.Port + target + protocol + name;
    }
}
