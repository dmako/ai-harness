using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The building blocks every view uses (TASK-0148): sections loading on their own, dialogs and forms, toasts, live
/// updates by project and kind, the write path, and the link affordances.
/// </summary>
public sealed class SharedBehaviourTests
{
    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task LongDialogContentScrollsWhileActionsStayVisible(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            var layer = new DialogLayer { DataContext = services.Dialogs };
            var window = Ui.Show(layer, width, 600);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var open = services.Dialogs.ConfirmAsync(
                new ConfirmDialog
                {
                    Title = "Long content",
                    Message = string.Join("\n", Enumerable.Repeat("A long line of content", 100)),
                }
            );
            await Ui.UntilAsync(() => services.Dialogs.IsOpen);
            Ui.Settle();
            var dialog = layer.FindControl<Border>("Dialog")!;
            var scroll = layer.FindControl<ScrollViewer>("DialogScroll")!;
            var accept = layer.FindControl<Button>("Accept")!;
            dialog.Bounds.Width.Should().BeApproximately(Math.Min(width - 32, 520), 2);
            dialog.Bounds.Height.Should().BeLessThanOrEqualTo(window.Bounds.Height);
            scroll.Extent.Height.Should().BeGreaterThan(scroll.Viewport.Height);
            var before = accept.TranslatePoint(new Point(0, accept.Bounds.Height), window)!.Value.Y;
            before.Should().BeLessThanOrEqualTo(window.Bounds.Height);
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
            Ui.Settle();
            accept
                .TranslatePoint(new Point(0, accept.Bounds.Height), window)!
                .Value.Y.Should()
                .BeApproximately(before, 1);
            services.Dialogs.Current!.Cancel();
            await open;
            window.Close();
        });

    [Fact]
    public Task ASlowOrFailingSectionNeverHoldsUpTheOthers() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/fast"] = """{"text":"fast answer"}""";
            api.Answers["/api/slow"] = """{"text":"slow answer"}""";
            var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates["/api/slow"] = slow.Task;
            api.Failures["/api/broken"] = HttpStatusCode.InternalServerError;
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            TestSection[] sections =
            [
                new(services, "Fast", "/api/fast"),
                new(services, "Slow", "/api/slow"),
                new(services, "Broken", "/api/broken"),
            ];
            var window = Page(sections);
            var loads = sections.Select(s => s.LoadAsync()).ToArray();

            await Ui.UntilAsync(() => sections[0].HasContent && sections[2].HasError);
            sections[0].Text.Should().Be("fast answer");
            sections[1].Loading.Should().BeTrue("the slow one is still loading while the others are shown");
            sections[2].Error.Should().Contain("500");
            var views = window.GetVisualDescendants().OfType<SectionView>().ToArray();
            views[1].FindControl<StackPanel>("Loading")!.IsVisible.Should().BeTrue();
            views[2].FindControl<Border>("Failure")!.IsVisible.Should().BeTrue();

            api.Failures.Clear();
            api.Answers["/api/broken"] = """{"text":"fixed"}""";
            await sections[2].RetryCommand.ExecuteAsync(null);
            sections[2].Text.Should().Be("fixed");
            sections[2].HasError.Should().BeFalse();
            slow.SetResult();
            await Task.WhenAll(loads);
            sections[1].Text.Should().Be("slow answer");
            window.Close();
        });

    [Fact]
    public Task EscCancelsAndEnterAcceptsAConfirmation() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            var window = Ui.Show(new DialogLayer { DataContext = services.Dialogs }, 800, 600);

            var first = services.Dialogs.ConfirmAsync(
                new ConfirmDialog
                {
                    Title = "Delete TASK-0001?",
                    Danger = true,
                    AcceptLabel = "Delete",
                }
            );
            await Ui.UntilAsync(() => window.FocusManager.GetFocusedElement() is Button { Name: "Accept" });
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            (await first).Should().BeFalse();
            services.Dialogs.IsOpen.Should().BeFalse();

            var second = services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
            await Ui.UntilAsync(() => services.Dialogs.IsOpen);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            (await second).Should().BeTrue();
            window.Close();
        });

    [Fact]
    public Task ADialogShowsTheFocusRingOnlyWhenOpenedFromTheKeyboard() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            var layer = new DialogLayer { DataContext = services.Dialogs };
            var window = Ui.Show(layer, 800, 600);
            var accept = layer.FindControl<Button>("Accept")!;
            FocusRing? Ring() => window.GetVisualDescendants().OfType<FocusRing>().FirstOrDefault();

            // opened after a click: focused, but no ring (a browser's :focus-visible after a mouse click)
            window.MouseDown(new Point(4, 4), MouseButton.Left);
            window.MouseUp(new Point(4, 4), MouseButton.Left);
            var clicked = services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
            await Ui.UntilAsync(() => window.FocusManager.GetFocusedElement() == accept);
            accept.Classes.Should().NotContain(":focus-visible");
            Ring().Should().BeNull();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            (await clicked).Should().BeFalse();

            // opened from the keyboard: the accent ring, 2 px outside the button and following its corners
            window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
            var typed = services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
            await Ui.UntilAsync(() => window.FocusManager.GetFocusedElement() == accept && Ring() is not null);
            accept.Classes.Should().Contain(":focus-visible");
            var ring = Ring()!;
            ring.TryFindResource("Accent", ring.ActualThemeVariant, out var accent).Should().BeTrue();
            ring.BorderBrush.Should().Be(accent);
            ring.BorderThickness.Should().Be(new Thickness(2));
            ring.Margin.Should().Be(new Thickness(-4));
            ring.CornerRadius.TopLeft.Should().Be(accept.CornerRadius.TopLeft + 4);
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            (await typed).Should().BeFalse();
            window.Close();
        });

    [Fact]
    public Task PickerKeysDoNotSubmitOrCancelTheContainingDialog() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            var layer = new DialogLayer { DataContext = services.Dialogs };
            layer.DataTemplates.Add(
                new FuncDataTemplate<RenameForm>(
                    (_, _) =>
                        new ComboBox
                        {
                            Name = "Picker",
                            ItemsSource = new[] { "one", "two" },
                            SelectedIndex = 0,
                        }
                )
            );
            var window = Ui.Show(layer, 800, 600);
            var result = services.Dialogs.ShowAsync(new RenameForm(services) { Title = "Choose" });
            await Ui.UntilAsync(() => window.FocusManager.GetFocusedElement() is ComboBox { Name: "Picker" });
            var picker = layer.GetVisualDescendants().OfType<ComboBox>().Single();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            services.Dialogs.IsOpen.Should().BeTrue();
            if (!picker.IsDropDownOpen)
            {
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            }
            picker.IsDropDownOpen.Should().BeTrue();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Ui.Settle();
            picker.IsDropDownOpen.Should().BeFalse();
            services.Dialogs.IsOpen.Should().BeTrue();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            (await result).Should().BeNull();
            window.Close();
        });

    [Fact]
    public Task AFormFocusesItsFirstFieldChecksItShowsTheReviewAndKeepsARefusal() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Failures["/api/rename"] = HttpStatusCode.BadRequest;
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            var layer = new DialogLayer { DataContext = services.Dialogs };
            layer.DataTemplates.Add(
                new FuncDataTemplate<RenameForm>(
                    (_, _) =>
                        new TextBox
                        {
                            Name = "NameField",
                            [!TextBox.TextProperty] = new Binding(nameof(RenameForm.Name)),
                        }
                )
            );
            var window = Ui.Show(layer, 800, 600);
            var form = new RenameForm(services) { Title = "Rename", AcceptLabel = "Rename" };

            var result = services.Dialogs.ShowAsync(form);
            await Ui.UntilAsync(() => window.FocusManager.GetFocusedElement() is TextBox { Name: "NameField" });

            await form.AcceptCommand.ExecuteAsync(null);
            form.Error.Should().Be("Give a name.");
            form.Name = "harness";
            await form.AcceptCommand.ExecuteAsync(null);
            form.Reviewing.Should().BeTrue();
            form.ReviewText.Should().Be("The project will be named harness.");
            api.Posts.Should().BeEmpty("the review comes before anything is sent");

            await form.AcceptCommand.ExecuteAsync(null);
            form.Error.Should().Be("fixture failure 400");
            services.Dialogs.IsOpen.Should().BeTrue("a refused write keeps the form open");

            api.Failures.Clear();
            await form.AcceptCommand.ExecuteAsync(null);
            (await result).Should().Be("harness");
            api.Posts.Should().HaveCount(2, "the refused write and the one that went through");
            window.Close();
        });

    [Fact]
    public Task ASuccessToastGoesQuicklyAFailureStaysWithItsDetail() =>
        Ui.RunAsync(async () =>
        {
            var toasts = new ToastService(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(800));
            var window = Ui.Show(new ToastLayer { DataContext = toasts }, 800, 600);
            toasts.Show("Done");
            toasts.Fail("Not done", "writes need the X-Harness-UI: 1 header");
            Dispatcher.UIThread.RunJobs();
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Contain("writes need the X-Harness-UI: 1 header");

            await Task.Delay(400);
            await Ui.UntilAsync(() => toasts.Items.Count is 1);
            toasts.Items.Single().Bad.Should().BeTrue();
            await Ui.UntilAsync(() => toasts.Items.Count is 0);
            window.Close();
        });

    [Fact]
    public Task LiveChangesAreCoalescedSpacedAndReachOnlyTheSectionsTheyConcern() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http, fastLive: true);
            var tasks = new TestSection(services, "p1 tasks", null, "p1", ["tasks"]);
            var knowledge = new TestSection(services, "p1 knowledge", null, "p1", ["knowledge"]);
            var other = new TestSection(services, "p2 tasks", null, "p2", ["tasks"]);
            var applyTimes = new List<long>();
            services.Live.Applied += (_, _) => applyTimes.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            foreach (var s in new[] { tasks, knowledge, other })
            {
                s.Follow(services.Live);
            }

            for (var i = 0; i < 5; i++)
            {
                services.Live.Changed(Change("p1", "tasks"));
            }
            await Ui.UntilAsync(() => services.Live.Applies is 1);
            tasks.Loads.Should().Be(1, "five changes in a burst are one reload");
            knowledge.Loads.Should().Be(0);
            other.Loads.Should().Be(0);

            services.Live.Changed(Change("p1", "knowledge"));
            await Ui.UntilAsync(() => services.Live.Applies is 2);
            System
                .Diagnostics.Stopwatch.GetElapsedTime(applyTimes[0], applyTimes[1])
                .Should()
                .BeGreaterThan(TimeSpan.FromMilliseconds(400), "applies keep their gap");
            knowledge.Loads.Should().Be(1);
            tasks.Loads.Should().Be(1);

            services.Live.Changed(new LiveChange { Projects = ["p2"] });
            await Ui.UntilAsync(() => services.Live.Applies is 3);
            other.Loads.Should().Be(1, "a project changed without kinds is all of its kinds");
        });

    [Fact]
    public Task NothingAppliesWhileADialogIsOpen() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http, fastLive: true);
            var section = new TestSection(services, "p1", null, "p1", ["tasks"]);
            section.Follow(services.Live);
            var dialog = new ConfirmDialog { Title = "Open" };
            var open = services.Dialogs.ConfirmAsync(dialog);

            services.Live.Changed(Change("p1", "tasks"));
            await Task.Delay(500);
            Dispatcher.UIThread.RunJobs();
            section.Loads.Should().Be(0, "the form stays as it is while it is open");

            dialog.Cancel();
            await open;
            await Ui.UntilAsync(() => section.Loads is 1);
        });

    [Fact]
    public Task ADroppedStreamReconnectsAndRefreshesEverything() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http, fastLive: true);
            var section = new TestSection(services, "unrelated", null, "p9", ["tasks"]);
            section.Follow(services.Live);
            using var stop = new CancellationTokenSource();
            var follow = services.Live.FollowAsync(services.Api, stop.Token);
            await Ui.UntilAsync(() => services.Live.State is "live");

            api.Drop();
            await Ui.UntilAsync(() => api.Streams is 2 && services.Live.State is "live");
            await Ui.UntilAsync(() => section.Loads is 1);
            section.Loads.Should().Be(1, "after a reconnect everything is refreshed, even sections no change named");
            await stop.CancelAsync();
            await follow;
        });

    [Fact]
    public Task AWriteSendsTheHeadersSaysDoneAndReloadsWhatItChanged() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http, fastLive: true);
            var section = new TestSection(services, "p1", null, "p1", ["tasks"]);
            var untouched = new TestSection(services, "p1 knowledge", null, "p1", ["knowledge"]);
            section.Follow(services.Live);
            untouched.Follow(services.Live);

            await services.WriteAsync(
                "/api/projects/p1/rename",
                new Dictionary<string, string> { ["title"] = "T" },
                TestJson.Default.DictionaryStringString,
                Change("p1", "tasks"),
                CancellationToken.None
            );

            var post = api.Posts.Should().ContainSingle().Subject;
            post.Ui.Should().Be("1");
            post.Origin.Should().Be("http://127.0.0.1:17477");
            post.Body.Should().Be("""{"title":"T"}""");
            services.Toasts.Items.Should().ContainSingle(t => t.Text == "Done" && !t.Bad);
            await Ui.UntilAsync(() => section.Loads is 1);
            untouched.Loads.Should().Be(0, "the write changed none of its kinds");

            api.Failures["/api/projects/p1/rename"] = HttpStatusCode.Forbidden;
            await FluentActions
                .Awaiting(() =>
                    services.WriteAsync(
                        "/api/projects/p1/rename",
                        new Dictionary<string, string>(),
                        TestJson.Default.DictionaryStringString,
                        Change("p1", "tasks"),
                        CancellationToken.None
                    )
                )
                .Should()
                .ThrowAsync<HarnessApiException>();
            services.Toasts.Items.Should().Contain(t => t.Bad && t.Detail!.Contains("403", StringComparison.Ordinal));
        });

    [Fact]
    public Task LinksOfferOpenInNewTabAndCopyAndMiddleClickOpens() =>
        Ui.RunAsync(async () =>
        {
            var opened = new List<Uri>();
            var previous = Links.Opener;
            Links.Opener = (_, uri) =>
            {
                opened.Add(uri);
                return Task.CompletedTask;
            };
            try
            {
                var link = new HyperlinkButton
                {
                    Content = "TASK-0001",
                    NavigateUri = new Uri("http://127.0.0.1:17477/#/p/x/work/tasks/TASK-0001"),
                };
                var chip = new Button { Classes = { "copychip" }, Content = "workspace:main" };
                Links.SetCopy(chip, "workspace:main");
                var window = Ui.Show(new StackPanel { Children = { link, chip } }, 400, 200);
                var clipboard = window.Clipboard ?? throw new InvalidOperationException("No clipboard");

                var items = link.ContextMenu!.Items.OfType<MenuItem>().ToArray();
                items.Select(i => (string?)i.Header).Should().Equal("Open in new tab", "Copy link", "Copy text");
                link.Focus();
                window.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, null);
                await Ui.UntilAsync(() => link.ContextMenu.IsOpen);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                await Ui.UntilAsync(() => !link.ContextMenu.IsOpen);
                items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                items[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Ui.UntilAsync(() => opened.Count is 1);
                (await clipboard.TryGetTextAsync()).Should().Be(link.NavigateUri.ToString());
                items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                (await clipboard.TryGetTextAsync()).Should().Be("TASK-0001");

                var center = link.TranslatePoint(
                    new Point(link.Bounds.Width / 2, link.Bounds.Height / 2),
                    window
                )!.Value;
                window.MouseDown(center, MouseButton.Middle);
                window.MouseUp(center, MouseButton.Middle);
                await Ui.UntilAsync(() => opened.Count is 2);

                chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Ui.UntilAsync(() => chip.Classes.Contains("copied"));
                (await clipboard.TryGetTextAsync()).Should().Be("workspace:main");
                window.Close();
            }
            finally
            {
                Links.Opener = previous;
            }
        });

    private static LiveChange Change(string project, string kind) =>
        new()
        {
            Projects = [project],
            Kinds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [project] = [kind] },
        };

    private static Window Page(IEnumerable<SectionViewModel> sections)
    {
        var panel = new StackPanel();
        foreach (var section in sections)
        {
            panel.Children.Add(new SectionView { DataContext = section });
        }
        var window = Ui.Show(panel, 800, 600);
        window.DataTemplates.Add(
            new FuncDataTemplate<TestSection>(
                (_, _) => new TextBlock { [!TextBlock.TextProperty] = new Binding(nameof(TestSection.Text)) }
            )
        );
        return window;
    }

    /// <summary>A section showing one field of a JSON answer, counting its loads.</summary>
    private sealed partial class TestSection(
        UiServices services,
        string title,
        string? path,
        string? project,
        IReadOnlyList<string>? kinds
    ) : SectionViewModel(title, project, kinds)
    {
        public TestSection(UiServices services, string title, string path)
            : this(services, title, path, null, null) { }

        public string? Text { get; private set; }
        public int Loads { get; private set; }

        protected override async Task LoadCoreAsync(CancellationToken token)
        {
            Loads++;
            if (path is not null)
            {
                Text = (await services.Api.ReadAsync(path, token)).GetProperty("text").GetString();
                OnPropertyChanged(nameof(Text));
            }
        }
    }

    /// <summary>A form with one field, a review, and a write.</summary>
    private sealed class RenameForm(UiServices services) : FormDialog<string>
    {
        public string Name { get; set; } = "";

        protected override string? Validate() => Name.Length is 0 ? "Give a name." : null;

        protected override string? Review() => $"The project will be named {Name}.";

        protected override async Task<string> SendAsync(CancellationToken token)
        {
            await services.Api.PostAsync(
                "/api/rename",
                new Dictionary<string, string> { ["name"] = Name },
                TestJson.Default.DictionaryStringString,
                token
            );
            return Name;
        }
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class TestJson : JsonSerializerContext;
