using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;

namespace Harness.Ui.Controls;

/// <summary>
/// Shows <see cref="Content"/> by the DataTemplate of its type, as a ContentControl does, but keeps the controls built
/// for anything still in <see cref="Kept"/>, hidden, instead of dropping them (TASK-0018). Going back to a page or a view
/// shown a moment ago then shows the same controls again instead of building them anew, which on the browser's
/// interpreter took seconds for a large Board (doc/architecture/ui-performance.md). A hidden control is neither measured
/// nor drawn. Its sections hold live reloads while hidden (<see cref="SectionViewModel.Held"/>) and reload what they
/// missed once shown again.
/// </summary>
public sealed class KeptContent : Panel
{
    public static readonly StyledProperty<object?> ContentProperty = AvaloniaProperty.Register<KeptContent, object?>(
        nameof(Content)
    );

    public static readonly StyledProperty<IEnumerable?> KeptProperty = AvaloniaProperty.Register<
        KeptContent,
        IEnumerable?
    >(nameof(Kept));

    private readonly Dictionary<object, Control> _built = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Control, SectionViewModel[]> _held = [];
    private INotifyCollectionChanged? _watched;

    /// <summary>What is shown.</summary>
    public object? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    /// <summary>What may be shown again soon: the controls built for these are kept; others are dropped once hidden.</summary>
    public IEnumerable? Kept
    {
        get => GetValue(KeptProperty);
        set => SetValue(KeptProperty, value);
    }

    /// <summary>The control showing <see cref="Content"/>.</summary>
    public Control? Shown { get; private set; }

    /// <summary>How many controls were built here, for tests: a kept one shown again is not built anew.</summary>
    public int Builds { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty)
        {
            Show(change.NewValue);
        }
        else if (change.Property == KeptProperty)
        {
            _watched?.CollectionChanged -= KeptChanged;
            _watched = change.NewValue as INotifyCollectionChanged;
            _watched?.CollectionChanged += KeptChanged;
            Prune();
        }
    }

    private void KeptChanged(object? sender, NotifyCollectionChangedEventArgs e) => Prune();

    private void Show(object? content)
    {
        var previous = Shown;
        Control? next = null;
        var returning = false;
        if (content is not null)
        {
            returning = _built.TryGetValue(content, out next);
            if (!returning)
            {
                next = Build(content);
                if (next is not null)
                {
                    _built[content] = next;
                    // in the tree before it gets its data: what it shows inside finds its templates above it
                    Children.Add(next);
                    next.DataContext = content;
                }
            }
        }
        if (previous is not null && previous != next)
        {
            Hold(previous);
            previous.IsVisible = false;
        }
        Shown = next;
        if (next is not null)
        {
            next.IsVisible = true;
            if (returning)
            {
                // once it is laid out again: whatever it missed while hidden reloads
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (Shown == next)
                        {
                            Release(next);
                        }
                    },
                    DispatcherPriority.Background
                );
            }
        }
        Prune();
    }

    private Control? Build(object content)
    {
        if (this.FindDataTemplate(content) is { } template)
        {
            Builds++;
            return template.Build(content);
        }
        if (content is Control control)
        {
            return control;
        }
        // its template is above a page not in the tree yet: built once it is
        _waiting = !((ILogical)this).IsAttachedToLogicalTree;
        return _waiting ? null : new TextBlock { Text = content.ToString() };
    }

    private bool _waiting;

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        if (_waiting)
        {
            _waiting = false;
            Show(Content);
        }
    }

    // drops what is neither shown nor kept
    private void Prune()
    {
        var kept = Kept?.Cast<object>().ToHashSet(ReferenceEqualityComparer.Instance) ?? [];
        foreach (var (content, control) in _built.ToArray())
        {
            if (control != Shown && !kept.Contains(content))
            {
                _built.Remove(content);
                _held.Remove(control);
                Children.Remove(control);
            }
        }
    }

    /// <summary>Holds the live reloads of the sections <paramref name="root"/> shows while it is hidden.</summary>
    private void Hold(Control root)
    {
        if (_held.ContainsKey(root))
        {
            return;
        }
        var sections = root.GetVisualDescendants()
            .OfType<SectionView>()
            .Select(v => v.DataContext)
            .OfType<SectionViewModel>()
            .Distinct()
            .ToArray();
        foreach (var section in sections)
        {
            section.Hold();
        }
        _held[root] = sections;
    }

    /// <summary>Shown again: its sections take live reloads again, and reload once if they missed one.</summary>
    private void Release(Control root)
    {
        foreach (var paused in root.GetSelfAndVisualDescendants().OfType<IPausedWhileHidden>())
        {
            paused.Resume();
        }
        if (_held.Remove(root, out var sections))
        {
            foreach (var section in sections)
            {
                section.Release();
            }
        }
    }
}

/// <summary>
/// A control that stops its own animation while it cannot be seen (a page kept hidden by <see cref="KeptContent"/>)
/// and starts it again when shown.
/// </summary>
public interface IPausedWhileHidden
{
    /// <summary>Shown again: what was paused while hidden runs again.</summary>
    void Resume();
}
