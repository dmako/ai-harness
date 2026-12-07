// first-load timing for measurements: from navigation start to the first Board (window.harnessTimings)
globalThis.harnessTimings = { scriptStart: performance.now() };

// The splash is separate from Avalonia's host so it cannot be hidden underneath the canvas. It is in index.html, so it
// shows with the page's first paint, and it stays over the canvas until the shell says its first view has loaded
// (harnessLocation.ready): no empty shell and no sections' loading lines in between.
const splash = document.getElementById("startup");
let startupFailed = false;
const fail = (message) => {
  startupFailed = true;
  // the light stops where it is finished, and the words say why
  splash?.classList.add("failed");
  const text = document.getElementById("startup-message");
  text.textContent = message + " Reload the page to try again.";
  text.classList.remove("visually-hidden");
};
// long enough to see the light come up (v0.12: 1.1 s), never longer than the load; then it fades away
const splashMinimum = 1100;
const splashFade = 350;
const hideSplash = () => {
  if (!splash) return;
  const wait = Math.max(0, splashMinimum - performance.now());
  setTimeout(() => {
    splash.classList.add("done");
    const reduced = globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches === true;
    setTimeout(() => splash.remove(), reduced ? 0 : splashFade + 50);
  }, wait);
};

// what Program.cs imports through JSImport: the page's address and its history (the hash is the shell's route)
globalThis.harnessLocation = {
  href: () => globalThis.location.href,
  hash: () => globalThis.location.hash,
  push: (hash) => { if (globalThis.location.hash !== hash) history.pushState(null, "", hash); },
  replace: (hash) => { if (globalThis.location.hash !== hash) history.replaceState(null, "", hash); },
  back: () => history.back(),
  forward: () => history.forward(),
  mark: (name) => {
    globalThis.harnessTimings[name] ??= performance.now();
  },
  shown: (href) => { globalThis.harnessTimings.route = href; },
  // a page has loaded (per-page timing, TASK-0226): the first time each address settles, and its visual count
  pageReady: (href, visuals) => {
    const pages = (globalThis.harnessTimings.pages ??= {});
    pages[href] ??= { at: performance.now(), visuals };
  },
  reducedMotion: () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches === true,
  count: (name) => { globalThis.harnessTimings[name] = (globalThis.harnessTimings[name] || 0) + 1; },
  // the first view has loaded (no error) or could not (why): the splash goes once that view is painted, or says why
  ready: (error) => {
    if (startupFailed) return;
    if (error) {
      fail(`Harness could not load: ${String(error).replace(/\.$/, "")}.`);
      return;
    }
    globalThis.harnessTimings.ready ??= performance.now();
    requestAnimationFrame(() => requestAnimationFrame(hideSplash));
  },
};

// what BrowserPreferences imports: localStorage, which a private window may refuse
globalThis.harnessStore = {
  get: (key) => { try { return localStorage.getItem(key); } catch { return null; } },
  set: (key, value) => { try { localStorage.setItem(key, value); } catch { /* private window */ } },
};

try {
  const { dotnet } = await import("./_framework/dotnet.js");
  const runtime = await dotnet.withDiagnosticTracing(false).create();
  globalThis.harnessTimings.runtimeReady = performance.now();

  // Back, Forward and an edited address come back to the shell as hash changes
  const exports = await runtime.getAssemblyExports("Harness.Ui.Browser.dll");
  globalThis.addEventListener("keydown", (event) => {
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "f") {
      event.preventDefault();
      exports.Harness.Ui.Browser.Program.OpenFind();
    }
  }, true);
  const changed = () => exports.Harness.Ui.Browser.BrowserNavigation.HashChanged(globalThis.location.hash);
  globalThis.addEventListener("hashchange", changed);
  globalThis.addEventListener("popstate", changed);

  await runtime.runMain();
} catch (error) {
  fail("Harness could not start.");
  console.error(error);
}
