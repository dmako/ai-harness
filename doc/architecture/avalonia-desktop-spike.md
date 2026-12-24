# Avalonia desktop host

`Harness.Ui.Desktop` runs the shared Avalonia UI in a native window. The release publishes it as `harness-ui-app` (`harness-ui-app.exe` on Windows), a windowed app without a console.

## Connecting to harness ui

The host connects to `http://127.0.0.1:17477` by default. Like `harness ui`, it uses `HARNESS_UI_ADDR` when set. To override either default, pass an address as the first argument, for example `harness-ui-app 127.0.0.1:17478` or `dotnet run --project src/Harness.Ui.Desktop -- 127.0.0.1:17478`. The address is configured rather than discovered by scanning ports.

The app first asks `GET /api/version` (`Harness.Ui/Hosting/UiProbe`, TASK-0295), which costs the server nothing:

- A harness ui answers: the app uses it. A release before 0.21 has no such endpoint; it is known by its own 404 answer (`unknown endpoint`, with the headers harness ui always sends), not by its project list, which can take many seconds.
- The connection is made but no answer comes: the app says so after 4 s and keeps waiting for that same request, up to 60 s. It does not ask again meanwhile, because a probe that gives up makes a busy server start over.
- Another program answers: the app reports it.
- The connection is refused, or not made within 3 s: nothing listens. If the address is local, the app starts `harness ui --no-open --addr <address>` itself (TASK-0214), waits up to 60 s for its answer and stops it when its window closes. It runs the `harness` beside its own executable, or else the first one on PATH. If that process exits but another harness ui has the port by then, the app uses that one.

`UiProbe` uses nothing of the UI, so another project can compile the file too, as `Harness.Integration` does.

The window's navigation and preferences live in memory for as long as the window is open. Links that open a new page open in the browser.

The native window uses the shared application logo; Windows executables also embed it as an ICO. A macOS app bundle or Linux desktop launcher would need its own platform packaging and icon metadata, if those packages are ever produced.

## Start screen

The app opens with the web page's splash (`Harness.Ui/Views/StartupView`, TASK-0296): the logo whose rays light up one by one, the breathing glow, the name, and under them what the app is doing. The drawing and timings are those of `Harness.Ui.Browser/wwwroot` (`index.html`, `main.css`, `main.js`); keep `SplashMark` and `SplashTimeline` in step with them.

- It covers the main view, which loads underneath, until the first view has loaded: as in the browser, the wait for the page's sections is capped at `UiStartup.ReadyCap` (3 s). It shows for at least 1.1 s, then fades over 0.35 s. If the first load fails, it goes too, and the shell says why and offers Retry.
- A failed connection stops the light and shows the reason, the command and the server's last output as selectable text.
- The movement is composition animations: they run on the render thread, so building the main view does not stop them, they lay nothing out, and they end when the splash is taken away.
- With reduced motion the finished logo is still and goes without a fade, and the rest of the UI leaves its motion out too. The app reads the setting on Windows (Settings › Accessibility › Visual effects › Animation effects). On macOS and Linux it is not read, so the UI moves: macOS needs AppKit through the Objective-C runtime, and Linux a desktop-specific settings service.

## Release

Every release ships the app as its own archive, `ui-app/harness-ui-app-VERSION-OS-ARCH` (TASK-0219; see [releases](../releases.md)). The archive is published as trimmed Native AOT for `win-x64`, `linux-x64`, `linux-arm64` and `osx-arm64`. Each runtime is built on its own host, like the CLI tools, and `src/Harness.Ui.Desktop/packages.publish.lock.json` locks that publish graph.

Native AOT on Windows reports two Avalonia DirectComposition methods with non-blittable parameters that "will always throw". Both are MicroCom vtable entries for *implementing* `IDCompositionDevice` and `IDCompositionDesktopDevice` in managed code. Avalonia never implements them: it calls the system's DirectComposition through its proxies, so these entries are never reached. The release script accepts exactly these two and fails on any other trim or AOT warning in the app.

`harness-ui-app ADDRESS --smoke` is the release smoke check. It prints `harness-ui-app: window` when the window opens. It then prints either `harness-ui-app: ui` once the UI has loaded (exit 0) or `harness-ui-app: failed: …` (exit 3), and exits. If the UI has not loaded after 90 s (the 60 s a started harness ui may take, with room for the rest), it prints `harness-ui-app: timeout` and exits with 4.

A local `dotnet publish src/Harness.Ui.Desktop -c Release -r win-x64 -p:PublishProfile=Release` builds the same executable. It needs the native toolchain for the target platform.
