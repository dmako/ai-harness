using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Harness.Ui.Controls;

/// <summary>
/// What a canvas page lacks of a browser's links (TASK-0144): every HyperlinkButton gets a context menu with Open in
/// new tab and Copy link, and a middle click opens it in a new tab (Links.Menu, set for all by Styles/Buttons.axaml).
/// Button.copychip with Links.Copy copies its text and shows that it did; a Button with Links.Open opens an outside
/// address, with the same context menu. Opening goes through
/// <see cref="Opener"/>, the host's launcher (a new tab in the browser), and copying through <see cref="Copier"/>,
/// the window's clipboard; tests replace both.
/// </summary>
public static class Links
{
    public static readonly AttachedProperty<bool> MenuProperty = AvaloniaProperty.RegisterAttached<
        HyperlinkButton,
        bool
    >("Menu", typeof(Links));

    public static readonly AttachedProperty<string?> CopyProperty = AvaloniaProperty.RegisterAttached<Button, string?>(
        "Copy",
        typeof(Links)
    );

    public static readonly AttachedProperty<Uri?> OpenProperty = AvaloniaProperty.RegisterAttached<Button, Uri?>(
        "Open",
        typeof(Links)
    );

    static Links()
    {
        OpenProperty.Changed.AddClassHandler<Button>(
            (button, e) =>
            {
                button.Click -= OpenClick;
                if (e.NewValue is Uri)
                {
                    button.Click += OpenClick;
                    button.ContextMenu ??= MenuFor(button, () => GetOpen(button));
                }
            }
        );
        MenuProperty.Changed.AddClassHandler<HyperlinkButton>(
            (link, e) =>
            {
                if (e.NewValue is true)
                {
                    link.ContextMenu = Menu(link);
                    link.AddHandler(InputElement.PointerPressedEvent, MiddleClick, RoutingStrategies.Tunnel);
                }
            }
        );
        CopyProperty.Changed.AddClassHandler<Button>(
            (button, e) =>
            {
                button.Click -= CopyClick;
                if (e.NewValue is string)
                {
                    button.Click += CopyClick;
                }
            }
        );
    }

    /// <summary>Opens a link in a new tab (the browser) or the default browser (desktop); tests record it.</summary>
    public static Func<TopLevel?, Uri, Task> Opener { get; set; } =
        async (top, uri) =>
        {
            if (top?.Launcher is { } launcher)
            {
                await launcher.LaunchUriAsync(uri);
            }
        };

    /// <summary>Puts a text on the window's clipboard, false when it has none; tests replace it.</summary>
    public static Func<TopLevel?, string, Task<bool>> Copier { get; set; } =
        async (top, text) =>
        {
            if (top?.Clipboard is not { } clipboard)
            {
                return false;
            }
            await clipboard.SetTextAsync(text);
            return true;
        };

    public static bool GetMenu(HyperlinkButton link) => link.GetValue(MenuProperty);

    public static void SetMenu(HyperlinkButton link, bool value) => link.SetValue(MenuProperty, value);

    public static Uri? GetOpen(Button button) => button.GetValue(OpenProperty);

    public static void SetOpen(Button button, Uri? value) => button.SetValue(OpenProperty, value);

    public static string? GetCopy(Button button) => button.GetValue(CopyProperty);

    public static void SetCopy(Button button, string? value) => button.SetValue(CopyProperty, value);

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard of <paramref name="from"/>'s window; false when there is none.
    /// </summary>
    public static Task<bool> CopyAsync(Visual from, string text) => Copier(TopLevel.GetTopLevel(from), text);

    /// <summary><see cref="CopyAsync"/> for a caller that says how it ended: a refusal is false, not thrown.</summary>
    public static async Task<bool> TryCopyAsync(Visual from, string text)
    {
        try
        {
            return await CopyAsync(from, text);
        }
        catch (Exception)
        {
            // what a clipboard throws depends on the platform: a browser's refusal, a desktop's locked clipboard
            return false;
        }
    }

    private static ContextMenu Menu(HyperlinkButton link) => MenuFor(link, () => link.NavigateUri);

    /// <summary>Open in new tab and Copy link for any control that stands for <paramref name="uri"/>.</summary>
    public static ContextMenu MenuFor(Control owner, Func<Uri?> uri)
    {
        owner.RemoveHandler(InputElement.KeyDownEvent, OpenMenuFromKeyboard);
        owner.AddHandler(InputElement.KeyDownEvent, OpenMenuFromKeyboard, RoutingStrategies.Tunnel);
        var open = new MenuItem { Header = "Open in new tab" };
        Avalonia.Automation.AutomationProperties.SetName(open, "Open in new tab");
        open.Click += async (_, _) =>
        {
            if (uri() is { } target)
            {
                await Opener(TopLevel.GetTopLevel(owner), target);
            }
        };
        var copy = new MenuItem { Header = "Copy link" };
        Avalonia.Automation.AutomationProperties.SetName(copy, "Copy link");
        copy.Click += async (_, _) =>
        {
            if (uri() is { } target)
            {
                await CopyAsync(owner, target.ToString());
            }
        };
        var copyText = new MenuItem { Header = "Copy text" };
        Avalonia.Automation.AutomationProperties.SetName(copyText, "Copy text");
        copyText.Click += async (_, _) =>
        {
            var text = owner is ContentControl { Content: string content }
                ? content
                : string.Join(
                    " ",
                    owner
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(t.Text))
                        .Select(t => t.Text)
                );
            if (text.Length > 0)
            {
                await CopyAsync(owner, text);
            }
        };
        return new ContextMenu { Items = { open, copy, copyText } };
    }

    private static void OpenMenuFromKeyboard(object? sender, KeyEventArgs e)
    {
        if (
            sender is Control { ContextMenu: { } menu } owner
            && (e.Key is Key.Apps || (e.Key is Key.F10 && (e.KeyModifiers & KeyModifiers.Shift) != 0))
        )
        {
            menu.Open(owner);
            e.Handled = true;
        }
    }

    /// <summary>A middle click on <paramref name="owner"/> opens <paramref name="uri"/> in a new tab.</summary>
    public static void MiddleClickOpens(Control owner, Func<Uri?> uri)
    {
        ArgumentNullException.ThrowIfNull(owner);
        owner.AddHandler(
            InputElement.PointerPressedEvent,
            async (_, e) =>
            {
                if (
                    e.GetCurrentPoint(owner).Properties.PointerUpdateKind is PointerUpdateKind.MiddleButtonPressed
                    && uri() is { } target
                )
                {
                    e.Handled = true;
                    await Opener(TopLevel.GetTopLevel(owner), target);
                }
            },
            RoutingStrategies.Tunnel
        );
    }

    private static async void MiddleClick(object? sender, PointerPressedEventArgs e)
    {
        if (
            sender is HyperlinkButton { NavigateUri: { } uri } link
            && e.GetCurrentPoint(link).Properties.PointerUpdateKind is PointerUpdateKind.MiddleButtonPressed
        )
        {
            e.Handled = true;
            await Opener(TopLevel.GetTopLevel(link), uri);
        }
    }

    private static async void OpenClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button && GetOpen(button) is { } uri)
        {
            await Opener(TopLevel.GetTopLevel(button), uri);
        }
    }

    private static async void CopyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { } button || GetCopy(button) is not { } text)
        {
            return;
        }
        await CopyAsync(button, text);
        button.Classes.Add("copied");
        DispatcherTimer.RunOnce(() => button.Classes.Remove("copied"), TimeSpan.FromMilliseconds(1600));
    }
}
