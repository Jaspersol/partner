using System.Diagnostics;
using Partner.Desktop;
using Partner.Desktop.Input;
using Partner.Desktop.Interop;
using Partner.Desktop.Perception;
using Partner.Desktop.Windows;
using Xunit;

namespace Partner.Desktop.Tests;

/// <summary>
/// The DOM path against a real browser: whether a page launched with a debug port reports its buttons,
/// whether their coordinates land inside the window, and whether pressing one reaches the page.
/// Opt-in on <c>PARTNER_DESKTOP_LIVE=1</c>, because it starts a browser.
/// </summary>
public sealed class CdpDomLiveTests
{
    private sealed class LiveDesktopFactAttribute : FactAttribute
    {
        public LiveDesktopFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("PARTNER_DESKTOP_LIVE") != "1")
            {
                Skip = "live desktop test: set PARTNER_DESKTOP_LIVE=1 to run (it starts a browser)";
            }
        }
    }

    private static string? BrowserPath()
    {
        var candidates = new[]
        {
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    [LiveDesktopFact]
    public async Task A_page_reports_its_buttons_and_one_of_them_can_be_pressed()
    {
        var browser = BrowserPath();
        Assert.True(browser is not null, "neither Chrome nor Edge is installed on this machine");

        var port = CdpRegistry.FreePort();
        var profile = Path.Combine(Path.GetTempPath(), "partner-cdp-live-" + Guid.NewGuid().ToString("N")[..8]);
        var page = Path.Combine(Path.GetTempPath(), "partner-cdp-live.html");

        await File.WriteAllTextAsync(page, """
            <!doctype html><meta charset="utf-8"><title>partner cdp live</title>
            <body style="margin:0;font:16px sans-serif">
              <h1 id="title">CDP live</h1>
              <button id="press" aria-keyshortcuts="Control+K" style="margin:40px;padding:12px 24px">提交</button>
              <input id="field" style="margin:40px;padding:8px">
              <div id="log">未点击</div>
              <script>
                document.getElementById('press').addEventListener('click', () => {
                  document.getElementById('log').textContent = '已点击';
                });
              </script>
            </body>
            """);

        using var browserProcess = Start(browser!, port, profile, page);

        try
        {
            var registry = new CdpRegistry();
            registry.Register(browserProcess.Id, port);

            var source = new CdpDomSource();
            var snapshot = await WaitForPageAsync(source, port);

            Assert.NotNull(snapshot);
            Assert.Contains(snapshot!.Elements, element => element.Name == "提交" && element.Role == "button");
            Assert.Contains(snapshot.Elements, element => element.Role == "textbox");

            // The coordinates handed to the model must be inside the window they name. The conversion is
            // viewport + client origin + device scale; leaving out any one of the three lands the point
            // somewhere plausible and wrong.
            var window = await WaitForWindowAsync(Path.GetFileNameWithoutExtension(browser!));
            Assert.NotNull(window);

            var clientOrigin = new NativeMethods.Point { X = 0, Y = 0 };
            Assert.True(NativeMethods.ClientToScreen(window!.Handle, ref clientOrigin));

            foreach (var record in snapshot.Elements)
            {
                var screen = CdpDomSource.ToScreen(record, clientOrigin.X, clientOrigin.Y, snapshot.DevicePixelRatio);
                Assert.True(
                    screen == screen.Intersect(new PixelRect(window.X, window.Y, window.Width, window.Height)),
                    $"{record.Name} mapped to {screen}, which is not inside the window it was read from");
            }

            // The press reaches the page, not a coordinate near it.
            var button = snapshot.Elements.First(element => element.Name == "提交");
            var withShortcuts = await source.ReadAsync(port, window.Title, includeShortcuts: true);
            Assert.Equal("Control+K", withShortcuts!.Elements.Single(element => element.Marker == button.Marker).AriaKeyShortcuts);
            var press = await source.ActAsync(port, button.Marker, window!.Title, CancellationToken.None);

            Assert.NotNull(press);
            Assert.True(press!.Ok, press.Detail);
            Assert.Equal("cdp.click", press.Method);

            await WaitForAsync(async () => (await EvaluateAsync(port, "document.getElementById('log').textContent")) == "已点击");

            await source.EvaluateAsync(port, "(location.reload(), true)", window.Title);
            CdpDomSource.CdpDomSnapshot? reloaded = null;
            await WaitForAsync(async () =>
            {
                reloaded = await source.ReadAsync(port, window.Title);
                return reloaded?.Elements.Any(element => element.Name == "提交" && element.Marker != button.Marker) == true;
            });
            var stale = await source.ActAsync(port, button.Marker, window.Title);
            Assert.Equal(DeliveryEvidence.NotDelivered, stale?.Evidence);
            Assert.Equal("cdp.stale", stale?.Method);
        }
        finally
        {
            try
            {
                if (!browserProcess.HasExited)
                {
                    browserProcess.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }

            try
            {
                Directory.Delete(profile, recursive: true);
            }
            catch (IOException)
            {
                // The browser may still be releasing it; the temp directory is not worth failing a test over.
            }
        }
    }

    private static Process Start(string browser, int port, string profile, string page, bool allowAutoplay = false)
    {
        // A dedicated profile: a real one is already in use by whatever the developer has open, and the
        // browser would hand the command line to that process instead of opening a port.
        var startInfo = new ProcessStartInfo(browser)
        {
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add($"--remote-debugging-port={port}");
        startInfo.ArgumentList.Add($"--user-data-dir={profile}");
        startInfo.ArgumentList.Add("--no-first-run");
        startInfo.ArgumentList.Add("--no-default-browser-check");
        startInfo.ArgumentList.Add("--disable-sync");
        if (allowAutoplay)
        {
            startInfo.ArgumentList.Add("--autoplay-policy=no-user-gesture-required");
            startInfo.ArgumentList.Add("--force-renderer-accessibility");
            startInfo.ArgumentList.Add("--disable-audio-output");
        }
        startInfo.ArgumentList.Add(page);

        return Process.Start(startInfo) ?? throw new InvalidOperationException("the browser did not start");
    }

    [LiveDesktopFact]
    public async Task Browser_media_resolves_controls_once_and_checks_page_shortcut_focus()
    {
        var browser = BrowserPath() ?? throw new InvalidOperationException("Chromium browser required");
        var port = CdpRegistry.FreePort();
        var directory = Directory.CreateTempSubdirectory("partner-cdp-media-");
        var profile = Path.Combine(directory.FullName, "profile");
        var page = Path.Combine(directory.FullName, "media.html");
        // A silent PCM file keeps playback and the timing oracle local.
        var wave = new byte[44 + 32000 * 3];
        using (var header = new BinaryWriter(new MemoryStream(wave)))
        {
            header.Write("RIFF"u8);
            header.Write(wave.Length - 8);
            header.Write("WAVEfmt "u8);
            header.Write(16);
            header.Write((short)1);
            header.Write((short)1);
            header.Write(16000);
            header.Write(32000);
            header.Write((short)2);
            header.Write((short)16);
            header.Write("data"u8);
            header.Write(wave.Length - 44);
        }
        var audioBytes = Convert.ToBase64String(wave);
        await File.WriteAllTextAsync(page, $$"""
            <!doctype html><title>partner browser media regression</title>
            <button id="play">Play</button><button>Settings</button><input id="search" aria-label="Search">
            <audio id="media" muted loop preload="auto"></audio>
            <script>
              const audio = document.querySelector('#media');
              const bytes = Uint8Array.from(atob('{{audioBytes}}'), char => char.charCodeAt(0));
              audio.src = URL.createObjectURL(new Blob([bytes], { type: 'audio/wav' }));
              const play = document.querySelector('#play');
              window.clicks = window.shortcuts = 0;
              play.addEventListener('click', () => { window.clicks++; audio.play(); });
              document.addEventListener('keydown', e => {
                if (e.key === ' ') { window.shortcuts++; audio.play(); }
              });
            </script>
            """);
        using var process = Start(browser, port, profile, page, allowAutoplay: true);
        try
        {
            const string title = "partner browser media regression";
            var source = new CdpDomSource();
            Assert.NotNull(await WaitForPageAsync(source, port, title));
            DesktopWindow? window = null;
            await WaitForAsync(() => Task.FromResult((window = WindowEnumerator.List().FirstOrDefault(candidate =>
                candidate.ProcessId == process.Id && candidate.Title.Contains(title, StringComparison.Ordinal))) is not null),
                "the browser window never appeared");
            var id = window!.Handle.ToString("x");
            var registry = new CdpRegistry();
            registry.Register(process.Id, port);
            using var desktop = new DesktopAutomation(cdp: source, cdpPorts: registry,
                inputMode: () => InputMode.Background, windows: () => [window]);
            var tool = new Tools.DesktopActTool(desktop, Tools.DesktopToolPolicy.Any, null!, supportsImages: false);
            var observation = desktop.Observe(elementsFor: id);
            await desktop.AddDomElementsAsync(id);
            Assert.Single(observation.Elements, element => element.WindowId == id && element.Name == "Play"
                && DesktopAutomation.IsDomElementOf(element, id));
            await WaitForAsync(async () => await source.EvaluateAsync(port,
                "Boolean(document.querySelector('audio').currentSrc)", title) == "true", "the browser did not select the audio source");
            var request = $$"""{"entityId":"{{id}}","kind":"Media","mediaAction":"Play"}""";
            var first = await tool.InvokeAsync(request);
            Assert.True(first.Ok, first.Content);
            Assert.Contains("通道 dom", first.Content);
            Assert.Equal("1", await source.EvaluateAsync(port, "window.clicks", title));

            await source.EvaluateAsync(port, "(document.querySelector('audio').pause(), document.querySelector('#play').after(document.querySelector('#play').cloneNode(true)), true)", title);
            var ambiguous = await tool.InvokeAsync(request);
            Assert.Contains("AMBIGUOUS_TARGET", ambiguous.Content);
            Assert.Equal("1", await source.EvaluateAsync(port, "window.clicks", title));

            await source.EvaluateAsync(port, "(document.querySelectorAll('#play')[1].remove(), document.querySelector('#play').setAttribute('aria-keyshortcuts','Space'), document.activeElement.blur(), true)", title);
            var shortcut = await tool.InvokeAsync(request);
            Assert.True(shortcut.Ok, shortcut.Content);
            Assert.Contains("通道 cdp.shortcut", shortcut.Content);
            Assert.Equal("1", await source.EvaluateAsync(port, "window.shortcuts", title));

            await source.EvaluateAsync(port, "(document.querySelector('audio').pause(), document.querySelector('#search').focus(), true)", title);
            var fallback = await tool.InvokeAsync(request);
            Assert.True(fallback.Ok, fallback.Content);
            Assert.Contains("通道 dom", fallback.Content);
            Assert.Equal("1", await source.EvaluateAsync(port, "window.shortcuts", title));
            Assert.Equal("2", await source.EvaluateAsync(port, "window.clicks", title));

            await source.EvaluateAsync(port, """
                (() => {
                  document.querySelector('audio').pause();
                  document.activeElement.blur();
                  const host = document.body.appendChild(document.createElement('div'));
                  host.id = 'player';
                  const root = host.attachShadow({mode: 'open'});
                  root.append(document.querySelector('#play'));
                  const search = root.appendChild(document.createElement('input'));
                  search.id = 'shadow-search';
                  return true;
                })()
                """, title);
            var shadow = await tool.InvokeAsync(request);
            Assert.True(shadow.Ok, shadow.Content);
            Assert.Contains("delivered_verified", shadow.Content);
            Assert.Equal("2", await source.EvaluateAsync(port, "window.shortcuts", title));
            Assert.Equal("2", await source.EvaluateAsync(port, "window.clicks", title));

            await source.EvaluateAsync(port, "(document.querySelector('audio').pause(), document.querySelector('#player').shadowRoot.querySelector('#shadow-search').focus(), true)", title);
            var shadowFallback = await tool.InvokeAsync(request);
            Assert.True(shadowFallback.Ok, shadowFallback.Content);
            Assert.Contains("通道 dom", shadowFallback.Content);
            Assert.Equal("2", await source.EvaluateAsync(port, "window.shortcuts", title));
            Assert.Equal("3", await source.EvaluateAsync(port, "window.clicks", title));

            var old = Assert.Single(desktop.LastObservation!.Elements, element => DesktopAutomation.IsDomElementOf(element, id) && element.Name == "Play");
            var oldMarker = old.ElementId.Split("#cdp:", 2)[1];
            var beforeReplacement = await source.ReadAsync(port, title, includeShortcuts: true);
            Assert.NotNull(beforeReplacement?.DocumentId);
            await source.EvaluateAsync(port, """
                (() => {
                  document.querySelector('audio').pause();
                  const button = document.querySelector('#player').shadowRoot.querySelector('#play');
                  button.replaceWith(button.cloneNode(true));
                  return true;
                })()
                """, title);
            var oldShortcut = await source.PressMediaShortcutAsync(port, title, beforeReplacement.DocumentId, oldMarker,
                "Play", "Space", MediaShortcut.ParseAria("Space")!, CancellationToken.None);
            Assert.Equal("cdp.stale", oldShortcut?.Method);
            Assert.Equal(DeliveryEvidence.NotDelivered, oldShortcut?.Evidence);
            var oldClick = await source.ActAsync(port, oldMarker, title);
            Assert.Equal("cdp.stale", oldClick?.Method);
            Assert.Equal(DeliveryEvidence.NotDelivered, oldClick?.Evidence);
            var stale = await tool.InvokeAsync($$"""{"entityId":"{{id}}","elementId":"{{old.ElementId}}","kind":"Media","mediaAction":"Play"}""");
            Assert.False(stale.Ok);
            Assert.Contains("STALE_REF", stale.Content);
            Assert.Equal("2", await source.EvaluateAsync(port, "window.shortcuts", title));
            Assert.Equal("3", await source.EvaluateAsync(port, "window.clicks", title));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
        }
    }

    private static async Task<DesktopWindow?> WaitForWindowAsync(string processName)
    {
        // The page answers over the debug port well before its window is on screen, and a window that is not
        // there yet gives no rectangle to check a coordinate against.
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var found = WindowEnumerator.Find(processName);
            if (found is { Width: > 0, Height: > 0 })
            {
                return found;
            }

            await Task.Delay(250);
        }

        return null;
    }

    private static async Task<CdpDomSource.CdpDomSnapshot?> WaitForPageAsync(CdpDomSource source, int port, string? windowTitle = null)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            var snapshot = await source.ReadAsync(port, windowTitle, CancellationToken.None);
            if (snapshot is { Elements.Count: > 0 })
            {
                return snapshot;
            }

            await Task.Delay(250);
        }

        return null;
    }

    private static async Task WaitForAsync(Func<Task<bool>> until, string failure = "the page never reported the click")
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (await until())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail(failure);
    }

    private static async Task<string?> EvaluateAsync(int port, string expression) =>
        await new CdpDomSource().EvaluateAsync(port, expression, null, CancellationToken.None);
}
