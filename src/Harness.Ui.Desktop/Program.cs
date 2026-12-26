using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Harness.Ui;
using Harness.Ui.Api;
using Harness.Ui.Hosting;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Desktop;

internal static class Program
{
    /// <summary>The release smoke check: start, report how far it got on stdout, and exit (0 once the UI loaded).</summary>
    private const string SmokeFlag = "--smoke";

    /// <summary>
    /// The start's timeline: like <see cref="SmokeFlag"/>, but every step with its milliseconds since the process
    /// started, until the first page has loaded (doc/architecture/ui-performance.md).
    /// </summary>
    private const string TimingFlag = "--timing";

    /// <summary>Longer than <see cref="UiServer.StartTimeout"/> (60 s) and the first probe, with time left to load the UI.</summary>
    private static readonly TimeSpan SmokeTimeout = TimeSpan.FromSeconds(90);

    [STAThread]
    private static int Main(string[] args)
    {
        // an exception nothing handles ends the app: it leaves its stack in the log
        new CrashLog(CrashLog.DefaultPath()).Follow();
        var smoke = args.Contains(SmokeFlag, StringComparer.Ordinal);
        var timing = args.Contains(TimingFlag, StringComparer.Ordinal);
        args = [.. args.Where(a => a is not (SmokeFlag or TimingFlag))];
        if (timing)
        {
            Timed("main");
        }
        var address = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("HARNESS_UI_ADDR");
        address = string.IsNullOrWhiteSpace(address) ? "127.0.0.1:17477" : address;
        var server = new Uri(address.Contains("://", StringComparison.Ordinal) ? address : "http://" + address);
        using var http = new HttpClient { BaseAddress = server, Timeout = HarnessApi.Longest };
        // a harness ui already on the address is used; else the app starts one there and stops it when it closes
        using var handler = UiProbe.CreateHandler();
        using var ui = new UiServer(handler, new ServerProcessStarter());
        using var deadline =
            smoke || timing ? new Timer(_ => Exit("timeout", 4), null, SmokeTimeout, Timeout.InfiniteTimeSpan) : null;
        App.Startup = new UiStartup
        {
            Api = new HarnessApi(http) { Origin = server.GetLeftPart(UriPartial.Authority) },
            // the theme, the last visits and the other choices survive restarts (the browser keeps them in localStorage)
            Host = new UiHostContext
            {
                Server = server,
                // a check of the start is no visit: it leaves the user's file alone
                Preferences =
                    smoke || timing ? new InMemoryPreferences() : new FilePreferences(FilePreferences.DefaultPath()),
                PageSettled = timing ? _ => Settled() : null,

                ReducedMotion = SystemMotion.Reduced,
                // the start screen covers the UI until the first view has loaded: what moves waits until then
                Covered = true,
            },
            Connect = (status, token) => ui.ConnectAsync(server, status, token),
            Reached = Reporter(smoke, timing),
        };
        return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().StartWithClassicDesktopLifetime(args);

        void Exit(string reached, int code)
        {
            Console.Out.WriteLine("harness-ui-app: " + reached);
            Console.Out.Flush();
            ui.Stop();
            Environment.Exit(code);
        }
    }

    private static Action<string>? Reporter(bool smoke, bool timing)
    {
        if (timing)
        {
            return Time;
        }
        return smoke ? Smoke : null;
    }

    private static void Smoke(string reached)
    {
        if (reached is "server" or "shell" or "names")
        {
            return;
        }
        Console.Out.WriteLine("harness-ui-app: " + reached);
        Console.Out.Flush();
        if (reached is not "window")
        {
            Shutdown(reached is "ui" ? 0 : 3);
        }
    }

    private static void Time(string reached)
    {
        if (reached.StartsWith("failed", StringComparison.Ordinal))
        {
            Timed(reached);
            Shutdown(3);
            return;
        }
        AfterFrame(() => Timed(reached));
    }

    /// <summary>The first page has loaded: the timeline ends.</summary>
    private static void Settled()
    {
        AfterFrame(() =>
        {
            Timed("page");
            Shutdown(0);
        });
    }

    /// <summary>What was reached is on screen once the next frame has been laid out and drawn.</summary>
    private static void AfterFrame(Action then)
    {
        if (
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is
            { } window
        )
        {
            window.RequestAnimationFrame(_ => Dispatcher.UIThread.Post(then, DispatcherPriority.Background));
        }
    }

    private static void Timed(string reached)
    {
        using var process = Process.GetCurrentProcess();
        var at = (TimeProvider.System.GetUtcNow() - new DateTimeOffset(process.StartTime)).TotalMilliseconds;
        Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"harness-ui-app: {reached} {at:0} ms"));
        Console.Out.Flush();
    }

    private static void Shutdown(int code) =>
        Dispatcher.UIThread.Post(() =>
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown(code)
        );
}
