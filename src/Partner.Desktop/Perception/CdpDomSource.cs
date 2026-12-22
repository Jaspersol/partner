using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Partner.Desktop.Input;
using Partner.Desktop.Tools;

namespace Partner.Desktop.Perception;

/// <summary>
/// A page one Chrome DevTools Protocol endpoint is exposing.
/// </summary>
/// <param name="Title">The tab's title, used to pick between several pages on one port.</param>
/// <param name="Url">Where it is — often the only thing that identifies which window it belongs to.</param>
/// <param name="WebSocketDebuggerUrl">The socket to talk to.</param>
public sealed record CdpPage(string Title, string Url, string WebSocketDebuggerUrl);

/// <summary>One interactive element a page reported, in <b>viewport</b> coordinates.</summary>
/// <param name="Marker">
/// The attribute this element was stamped with. It is the only handle that survives between reading the page
/// and acting on it — an index would name whatever happens to be at that position after the page re-renders,
/// which is the same failure the UI Automation index has and this exists to avoid.
/// </param>
/// <param name="Name">What a person reads on it.</param>
/// <param name="Role">Its kind, mapped onto the same vocabulary the observation already uses.</param>
/// <param name="X">Left edge in CSS pixels from the viewport's origin.</param>
public sealed record CdpElementRecord(
    string Marker,
    string Name,
    string Role,
    double X,
    double Y,
    double Width,
    double Height,
    string? Value = null,
    bool Offscreen = false,
    bool Secret = false)
{
    public string? Text { get; init; }
    public string? AriaKeyShortcuts { get; init; }
}

/// <summary>
/// The DOM of a page, as a set of controls the same shape as the ones UI Automation returns.
/// <para>
/// This exists for applications UI Automation cannot see. A Chromium or Electron window exposes almost nothing
/// to UIA, so its controls are unreachable except by a coordinate read off a picture. The DOM is where those
/// controls actually are, named and addressable, and the protocol exposes them directly.
/// </para>
/// </summary>
public sealed class CdpDomSource
{
    /// <summary>
    /// The attribute stamped on each element this reads. In the page's own namespace so it cannot collide with
    /// the application's, and removed from the reported shape: it is a handle, not part of the control.
    /// </summary>
    public const string MarkerAttribute = "data-partner-cdp";

    /// <summary>
    /// The walk, run inside the page. Elements are stamped before being reported, so the report and the later
    /// click address the same node rather than the same position. Coordinates are viewport-relative; offscreen
    /// elements are reported rather than dropped, since something that cannot be named can never be acted on.
    /// </summary>
    internal const string ReadScript = """
        (() => {
          const attr = 'data-partner-cdp';
          const shortcuts = %SHORTCUTS%;
          const state = window[Symbol.for('partner.cdp.elements')] ??= { id: %DOCUMENT_ID%, next: 0, markers: new WeakMap() };
          const selector = [
            'a[href]', 'button', 'input:not([type=hidden])', 'select', 'textarea', 'summary',
            '[contenteditable="true"]', '[role]', '[tabindex]:not([tabindex="-1"])'
          ].join(',');

          // Cache candidate lists per root. Geometry, live values and visibility are sampled on every read.
          // Observe each root separately because mutations do not cross frame or shadow boundaries.
          state.epoch ??= 0;
          state.roots ??= new Map();
          state.waiters ??= new Set();
          const contexts = [];
          const active = new Set();
          let truncated = false;
          const visit = (root, win, ox, oy, depth) => {
            if (depth > 5 || contexts.length >= 60) { truncated = true; return; }
            active.add(root);
            let cache = state.roots.get(root);
            if (!cache) {
              cache = { dirty: true };
              cache.observer = new MutationObserver(records => {
                for (const record of records) {
                  if (record.attributeName === attr) continue;
                  if (record.type === 'childList' || ['href','type','contenteditable','role','tabindex'].includes(record.attributeName))
                    cache.dirty = true;
                  state.epoch++;
                }
                for (const wake of state.waiters) wake();
              });
              cache.observer.observe(root, { subtree: true, childList: true, attributes: true, characterData: true });
              state.roots.set(root, cache);
            }
            // attachShadow on an existing host emits no mutation. Periodically rediscover such hosts.
            if (cache.dirty || performance.now() - cache.at > 1000) {
              cache.list = root.querySelectorAll(selector);
              cache.hosts = Array.from(root.querySelectorAll('*')).filter(el =>
                el.shadowRoot || el.tagName === 'IFRAME' || el.tagName === 'FRAME');
              cache.dirty = false;
              cache.at = performance.now();
            }
            contexts.push({ list: cache.list, win, ox, oy });
            for (const el of cache.hosts) {
              if (el.shadowRoot) visit(el.shadowRoot, win, ox, oy, depth + 1);
              if (el.tagName !== 'IFRAME' && el.tagName !== 'FRAME') continue;
              const doc = el.contentDocument;
              if (doc?.documentElement) {
                const r = el.getBoundingClientRect();
                visit(doc, el.contentWindow, ox + r.left + el.clientLeft, oy + r.top + el.clientTop, depth + 1);
              }
            }
          };
          visit(document, window, 0, 0, 0);
          for (const [root, cache] of state.roots) {
            if (active.has(root)) continue;
            cache.observer.disconnect();
            state.roots.delete(root);
          }

          const roleOf = (el) => {
            const explicit = (el.getAttribute('role') || '').toLowerCase();
            if (explicit) return explicit;
            const tag = el.tagName.toLowerCase();
            if (tag === 'a') return 'link';
            if (tag === 'button' || tag === 'summary') return 'button';
            if (tag === 'select') return 'combobox';
            if (tag === 'textarea' || el.isContentEditable) return 'textbox';
            if (tag === 'input') {
              const type = (el.getAttribute('type') || 'text').toLowerCase();
              if (type === 'checkbox') return 'checkbox';
              if (type === 'radio') return 'radio';
              if (type === 'button' || type === 'submit' || type === 'reset') return 'button';
              if (type === 'range') return 'slider';
              return 'textbox';
            }
            return 'generic';
          };

          // "generic" is what a div is to a browser and never what a person means by clickable.
          const worth = (el, win) => {
            const role = roleOf(el);
            if (role === 'generic') return false;
            const style = win.getComputedStyle(el);
            if (style.visibility === 'hidden' || style.display === 'none') return false;
            if (el.matches(':disabled') || el.disabled || el.getAttribute('aria-disabled') === 'true') return false;
            return true;
          };

          // A password input's value is never a name. Using it as a fallback put the plaintext into the
          // observation under a field that had no label, which is the one place it must not appear.
          const nameOf = (el, secret) => (
            (el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean).map(id =>
              el.getRootNode().getElementById(id)?.textContent || '').join(' ').trim()
            || el.getAttribute('aria-label')
            || el.getAttribute('title')
            || el.getAttribute('placeholder')
            || (el.labels && el.labels[0] ? el.labels[0].innerText : '')
            || (el.isContentEditable ? '' : (el.innerText || '').trim())
            || (secret || roleOf(el) === 'textbox' ? '' : (el.value || '').trim())
            || ''
          ).replace(/\s+/g, ' ').slice(0, 120);

          const isSecret = (el) => {
            if (el.tagName.toLowerCase() !== 'input') return false;
            const type = (el.getAttribute('type') || 'text').toLowerCase();
            if (type === 'password') return true;
            const autocomplete = (el.getAttribute('autocomplete') || '').toLowerCase();
            return autocomplete.split(/\s+/).some((token) =>
              token === 'current-password' || token === 'new-password' || token.includes('password'));
          };

          state.describe = el => ({ name: nameOf(el, isSecret(el)), role: roleOf(el),
            enabled: el.matches(selector) && worth(el, el.ownerDocument.defaultView) });
          const found = [];
          const seen = new Set();
          const live = new Map();
          for (const c of contexts) {
            for (const el of c.list) {
              if (seen.has(el)) continue;
              if (!worth(el, c.win)) continue;
              const rect = el.getBoundingClientRect();
              if (rect.width < 2 || rect.height < 2) continue;

              // Stamped before it is reported, so the id in the answer and the node clicked later are one node.
              let marker = state.markers.get(el);
              if (!marker) {
                marker = state.id + '-' + state.next++;
                state.markers.set(el, marker);
              }
              if (el.getAttribute(attr) !== marker) el.setAttribute(attr, marker);
              live.set(marker, el);
              seen.add(el);

              const left = c.ox + rect.left;
              const top = c.oy + rect.top;
              const secret = isSecret(el);
              found.push({
                marker,
                name: nameOf(el, secret),
                role: roleOf(el),
                text: secret ? null : (el.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 200),
                x: left,
                y: top,
                width: rect.width,
                height: rect.height,
                value: !secret && typeof el.value === 'string' ? el.value.slice(0, 200) : null,
                secret,
                shortcuts: shortcuts ? (el.getAttribute('aria-keyshortcuts') || '').slice(0, 120) : null,
                offscreen: top + rect.height < 0 || left + rect.width < 0
                  || top > window.innerHeight || left > window.innerWidth
              });
            }
          }

          // A text-only wait can refer to a heading or status message. Keep static text out of the
          // actionable snapshot and return only whether the requested visible text is present.
          const wait = %TEXT_WAIT%;
          const hasText = () => {
            const normalize = value => value.trim().replace(/\s+/g, ' ').toLowerCase();
            const term = normalize(wait.text);
            for (const root of active) {
              const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
              for (let node = walker.nextNode(); node; node = walker.nextNode()) {
                const el = node.parentElement;
                if (!el || !node.data.trim() || el.closest('script,style,textarea,select')) continue;
                const text = normalize(node.data);
                if (wait.exact ? text !== term : !text.includes(term)) continue;
                if (!el.checkVisibility({ visibilityProperty: true, opacityProperty: true })) continue;
                const range = node.ownerDocument.createRange();
                range.selectNodeContents(node);
                if (range.getClientRects().length) return true;
              }
            }
            return false;
          };
          state.live = live;
          // Each unchanged entry is just its index in the exact previous snapshot. The new array order
          // captures inserts, removals and moves without requiring a second reconciliation pass.
          const base = %BASE%;
          const previous = base && base === state.token ? state.records : null;
          const records = new Map();
          let reused = previous?.size === found.length;
          const elements = found.map((record, index) => {
            const signature = JSON.stringify(record);
            const old = previous?.get(record.marker);
            records.set(record.marker, { index, signature });
            if (old?.signature === signature) {
              if (old.index !== index) reused = false;
              return old.index;
            }
            reused = false;
            return record;
          });
          if (!reused) {
            state.records = records;
            state.token = %TOKEN%;
          }
          return {
            innerWidth, innerHeight, devicePixelRatio: window.devicePixelRatio || 1,
            title: document.title || '', url: location.href, documentId: state.id, truncated,
            textFound: wait !== null && hasText(),
            epoch: state.epoch, token: state.token, reused, elements: reused ? [] : elements
          };
        })()
        """;

    // Clones can copy the attribute. Resolve the original object and verify its frame is still attached.
    private const string FindMarkedElement = """
        const state = window[Symbol.for('partner.cdp.elements')];
        const find = () => {
          const el = state?.live?.get(marker);
          if (!el?.isConnected || el.getAttribute('data-partner-cdp') !== marker || state.markers.get(el) !== marker) return null;
          let doc = el.ownerDocument;
          while (doc !== document) {
            const frame = doc.defaultView?.frameElement;
            if (!frame?.isConnected || frame.contentDocument !== doc) return null;
            doc = frame.ownerDocument;
          }
          return el;
        };
        """;

    /// <summary>Clicks or focuses the exact element stamped by the observation.</summary>
    internal const string ActScript = """
        (async () => {
          const marker = '%MARKER%';
        """ + "\n" + FindMarkedElement + "\n" + """
          const el = find();
          if (!el) return { ok: false, detail: '这个元素已经不在页面上了（重新 desktop_observe）' };
          const request = %REQUEST%;
          const valid = () => {
            if (find() !== el || !el.getClientRects().length) return false;
            const info = state.describe(el);
            if (!info.enabled || !request.role) return info.enabled;
            if (info.role !== request.role || info.name !== request.name) return false;
            return request.text == null || info.role === 'textbox'
              || (el.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 200) === request.text;
          };
          if (!valid()) return { ok: false, detail: '页面控件已变化或不可用' };
          el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
          if (request.scrollOnly) return { ok: true, detail: '已滚动到页面控件' };
          const editable = () => el.isContentEditable || (!el.readOnly && (el.matches('textarea')
            || (el.matches('input') && ['text','search','password','tel','url','email','number'].includes(el.type))));
          if (request.watchValue && !editable())
            return { ok: false, detail: '目标不可编辑' };
          if (typeof el.focus === 'function') el.focus({ preventScroll: true });
          await Promise.resolve();
          if (!valid()) return { ok: false, detail: '聚焦后目标已变化' };
          if (request.focusOnly) {
            if (!el.matches(':focus') || (request.watchValue && !editable())) return { ok: false, detail: '页面控件未获得焦点' };
            if (request.watchValue) {
              const value = () => el.isContentEditable ? el.innerText : el.value;
              const before = value();
              const check = () => find() === el && typeof before === 'string' && before !== value();
              state.checkInput = check;
              setTimeout(() => { if (state.checkInput === check) delete state.checkInput; }, 5000);
            }
            return { ok: true, detail: '页面控件已获得焦点' };
          }
          const read = () => JSON.stringify([el.checked, el.selectedIndex, el.open,
            ...['aria-checked','aria-pressed','aria-expanded','aria-selected'].map(key => el.getAttribute(key))]);
          const before = read();
          el.click();
          return { ok: true, changed: el.isConnected && read() !== before, detail: '已通过页面 DOM 直接点击' };
        })()
        """;

    // Resolve the document, binding and focus in the same page evaluation that dispatches the events.
    // Script-created events stay inside this document and do not invoke the browser's shortcut handling.
    private const string MediaShortcutScript = """
        (() => {
          const request = %REQUEST%;
          const marker = request.marker;
        """ + "\n" + FindMarkedElement + "\n" + """
          if (!state || state.id !== request.documentId) return { status: 'stale' };
          const el = find();
          if (!el) return { status: 'stale' };
          if (el.ownerDocument !== document) return { status: 'unavailable' };
          const name = state.describe(el).name;
          if (name !== request.name || el.matches('input[type="password"]')) return { status: 'stale' };
          if (el.getAttribute('aria-keyshortcuts')?.trim() !== request.binding) return { status: 'binding-changed' };
          if (el.disabled || !el.getClientRects().length || getComputedStyle(el).visibility !== 'visible'
              || el.getAttribute('aria-disabled') === 'true' || el.closest('[inert]')) return { status: 'unavailable' };
          let focus = document.activeElement;
          while (focus?.shadowRoot?.activeElement) focus = focus.shadowRoot.activeElement;
          if (!focus || focus.isContentEditable
              || focus.closest('input,textarea,select,[role="textbox"],[role="searchbox"],[role="combobox"]')
              || (focus !== el && focus !== document.body && focus !== document.documentElement)) return { status: 'unavailable' };
          const eventTarget = focus === el ? el : document.body;
          eventTarget.dispatchEvent(new KeyboardEvent('keydown', request.event));
          if (eventTarget.isConnected) eventTarget.dispatchEvent(new KeyboardEvent('keyup', request.event));
          return { status: 'posted' };
        })()
        """;

    internal async Task<UiaInvocation?> PressMediaShortcutAsync(int port, string title, string documentId,
        string marker, string name, string binding, MediaShortcut chord, CancellationToken ct)
    {
        if (CdpInput.KeyOf(chord.Key, chord.Modifiers.Contains(InputInjector.VirtualShift)) is not { } key
            || marker.Length > 55 || marker.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return null;
        var connection = await ConnectionAsync(port, title, ct).ConfigureAwait(false);
        if (connection is null) return null;

        var request = JsonSerializer.Serialize(new
        {
            documentId, marker, name, binding,
            @event = new
            {
                key = key.Key, code = key.Code, bubbles = true, cancelable = true, composed = true,
                ctrlKey = chord.Modifiers.Contains(InputInjector.VirtualControl),
                shiftKey = chord.Modifiers.Contains(InputInjector.VirtualShift),
                altKey = chord.Modifiers.Contains(InputInjector.VirtualMenu),
            },
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(EvaluateTimeout);
        var attempted = false;
        try
        {
            var reply = await connection.EvaluateAsync(MediaShortcutScript.Replace("%REQUEST%", request, StringComparison.Ordinal),
                timeout.Token, () =>
                {
                    DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
                    attempted = true;
                }).ConfigureAwait(false);
            if (reply is not null)
            {
                using var parsed = JsonDocument.Parse(reply);
                switch (parsed.RootElement.GetProperty("status").GetString())
                {
                    case "posted": return new UiaInvocation(true, "cdp.shortcut", "已向目标页面发送快捷键事件");
                    case "unavailable": return null;
                    case "binding-changed": return new UiaInvocation(false, "cdp.shortcut.binding", "网页快捷键绑定已变化") { Evidence = DeliveryEvidence.NotDelivered };
                    case "stale": return new UiaInvocation(false, "cdp.stale", "页面或控件已变化") { Evidence = DeliveryEvidence.NotDelivered };
                }
            }
        }
        catch (Exception error) when ((!ct.IsCancellationRequested && error is OperationCanceledException)
            || error is JsonException or KeyNotFoundException) { }
        return attempted ? new UiaInvocation(false, "cdp.shortcut", "页面未确认快捷键投递结果") : null;
    }

    private const string MediaStateScript = """
        (() => {
          const media = [...document.querySelectorAll('audio,video')].filter(el => el.currentSrc && !el.ended);
          if (media.length !== 1) return null;
          const el = media[0];
          const metadata = navigator.mediaSession?.metadata;
          return {
            paused: el.paused,
            track: [el.currentSrc, metadata?.title || '', metadata?.artist || '', metadata?.album || ''].join('\n'),
            origin: location.origin,
            documentId: window[Symbol.for('partner.cdp.elements')]?.id || ''
          };
        })()
        """;

    internal async Task<(MediaState State, string Origin, string DocumentId)?> MediaStateAsync(int port, string title, CancellationToken ct)
    {
        var result = await SendAsync(port, title, MediaStateScript, ct).ConfigureAwait(false);
        if (result is null) return null;
        try
        {
            using var json = JsonDocument.Parse(result);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            var state = json.RootElement;
            var playback = state.GetProperty("paused").GetBoolean() ? PlaybackState.Paused : PlaybackState.Playing;
            var track = state.GetProperty("track").GetString() ?? string.Empty;
            var origin = state.GetProperty("origin").GetString() ?? string.Empty;
            var documentId = state.GetProperty("documentId").GetString();
            if (documentId is not { Length: 32 }) return null;
            return (new MediaState(playback, track is { Length: > 0 and <= 4096 } ? new MediaTrack(track, "", "", 0) : null),
                origin, documentId);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    /// <summary>
    /// Viewport coordinates to screen coordinates. The page knows where it is inside the window; only the
    /// caller knows where the window is. The scale factor matters: viewport rectangles are in CSS pixels, and
    /// at 150% DPI three physical pixels cover one CSS pixel, so an unconverted point lands on a neighbouring
    /// control while every step reports success.
    /// </summary>
    internal static PixelRect ToScreen(CdpElementRecord record, int clientX, int clientY, double devicePixelRatio)
    {
        var scale = devicePixelRatio <= 0 ? 1 : devicePixelRatio;

        return new PixelRect(
            clientX + (int)Math.Round(record.X * scale),
            clientY + (int)Math.Round(record.Y * scale),
            (int)Math.Round(record.Width * scale),
            (int)Math.Round(record.Height * scale));
    }

    /// <summary>
    /// A page role as the observation's vocabulary. Deliberately smaller than UI Automation's: what matters is
    /// whether pressing it does something, and a familiar name beats a precise one.
    /// </summary>
    internal static string RoleOf(string pageRole) => pageRole.ToLowerInvariant() switch
    {
        "button" => "Button",
        "link" => "Hyperlink",
        "textbox" => "Edit",
        "combobox" => "ComboBox",
        "checkbox" => "CheckBox",
        "radio" => "RadioButton",
        "slider" => "Slider",
        "tab" => "TabItem",
        "menuitem" => "MenuItem",
        "option" or "listitem" => "ListItem",
        "row" or "gridcell" or "cell" => "DataItem",
        "treeitem" => "TreeItem",
        "switch" or "toggle" => "CheckBox",
        _ => "Button",
    };

    /// <summary>
    /// A page element as an observation element, in the same shape the UI Automation walk produces, so
    /// everything downstream is unchanged by where the control came from.
    /// </summary>
    internal static UiElement ToElement(CdpElementRecord record, string windowId, int clientX, int clientY, double ratio)
    {
        var rect = ToScreen(record, clientX, clientY, ratio);
        var role = RoleOf(record.Role);

        return new UiElement(
            ElementId: $"{windowId}#cdp:{record.Marker}",
            WindowId: windowId,
            Name: record.Name,
            Role: role,
            Rect: rect,
            IdentityDigest: DesktopObservation.ElementIdentity(windowId, record.Name, role,
                record.Marker.Contains('-') ? record.Marker : null),
            Value: record.Secret ? null : record.Value,
            IsOffscreen: record.Offscreen,
            Secret: record.Secret)
        {
            Shortcuts = ShortcutHints.Create(aria: record.AriaKeyShortcuts),
            Text = record.Secret ? null : record.Text,
            DomRole = record.Role,
        };
    }

    /// <summary>What one page reported: its geometry context and its elements.</summary>
    public sealed record CdpDomSnapshot(double DevicePixelRatio, string Title, string Url, IReadOnlyList<CdpElementRecord> Elements)
    {
        internal string? DocumentId { get; init; }
        internal bool Truncated { get; init; }
        internal double InnerWidth { get; init; }
        internal double InnerHeight { get; init; }
        internal long Epoch { get; init; }
        internal string? Token { get; init; }
        internal bool Reused { get; init; }
        internal bool TextFound { get; init; }
    }

    /// <summary>
    /// Runs one expression in the page and returns its value as text. Public because inferring the effect of a
    /// click from a screenshot can report a working click as one that changed nothing.
    /// </summary>
    public Task<string?> EvaluateAsync(int port, string expression, string? windowTitle = null, CancellationToken ct = default) =>
        SendAsync(port, windowTitle, $"({expression})", ct);

    private readonly ConcurrentDictionary<int, CdpDomSnapshot> _snapshots = new();

    /// <summary>Live sockets, one per (port, page) pair. A port serves several tabs, and each target has its own
    /// <c>webSocketDebuggerUrl</c>; keying on the page keeps two windows of one browser on their own tabs.</summary>
    private readonly ConcurrentDictionary<(int Port, string Url), Lazy<Task<CdpConnection?>>> _connections = new();

    /// <summary>How long one expression may take before the page is written off as not answering.</summary>
    internal static readonly TimeSpan EvaluateTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The endpoint a debuggable page is reached through.</summary>
    private readonly HttpClient _http;

    private readonly Func<int, string?, Task<CdpPage?>> _connect;

    /// <summary>
    /// Overridable so the page lookup and the walk can be exercised without a browser.
    /// </summary>
    public CdpDomSource(
        HttpClient? http = null,
        Func<int, string?, Task<CdpPage?>>? connect = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        _connect = connect ?? ConnectCachedAsync;
    }

    /// <summary>How long the page list of a port is trusted. One action asks for it three or four times.</summary>
    internal static readonly TimeSpan PageListTtl = TimeSpan.FromSeconds(1.5);

    private readonly ConcurrentDictionary<(int Port, string Title), (CdpPage Page, long At)> _pageCache = new();

    /// <summary>
    /// <see cref="ConnectAsync"/> behind a short cache: reading a page, acting on it and checking the result
    /// each ask the browser for its tab list again. Only a found page is cached; a missing one is retried at
    /// once, because "not up yet" is the case where waiting costs the most.
    /// </summary>
    internal async Task<CdpPage?> ConnectCachedAsync(int port, string? preferredTitle)
    {
        var key = (port, preferredTitle ?? string.Empty);
        if (_pageCache.TryGetValue(key, out var cached)
            && Environment.TickCount64 - cached.At < (long)PageListTtl.TotalMilliseconds)
        {
            return cached.Page;
        }

        var page = await ConnectAsync(port, preferredTitle).ConfigureAwait(false);
        if (page is not null)
        {
            _pageCache[key] = (page, Environment.TickCount64);
        }
        else
        {
            _pageCache.TryRemove(key, out _);
        }

        return page;
    }

    /// <summary>A page that stopped answering may have been closed or replaced; ask the browser again next time.</summary>
    private void ForgetPages(int port)
    {
        _snapshots.TryRemove(port, out _);
        foreach (var key in _pageCache.Keys.Where(key => key.Port == port).ToList())
        {
            _pageCache.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Reads one window's page. Null when there is nothing to read: no debug port, no page on it, or a page
    /// that did not answer. Never throws; a browser that is not there is a window the other paths are for.
    /// </summary>
    public async Task<CdpDomSnapshot?> ReadAsync(int port, string? windowTitle = null, CancellationToken ct = default,
        bool includeShortcuts = false, string? waitText = null, bool exact = false)
    {
        _snapshots.TryGetValue(port, out var previous);
        var script = ReadScript.Replace("%DOCUMENT_ID%", JsonSerializer.Serialize(Guid.NewGuid().ToString("N")), StringComparison.Ordinal)
            .Replace("%BASE%", JsonSerializer.Serialize(previous?.Token), StringComparison.Ordinal)
            .Replace("%TOKEN%", JsonSerializer.Serialize(Guid.NewGuid().ToString("N")), StringComparison.Ordinal)
            .Replace("%SHORTCUTS%", includeShortcuts ? "true" : "false", StringComparison.Ordinal)
            .Replace("%TEXT_WAIT%", waitText is null ? "null" : JsonSerializer.Serialize(new { text = waitText, exact }), StringComparison.Ordinal);
        var result = await SendAsync(port, windowTitle, script, ct).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(result);
            var root = document.RootElement;

            var epoch = root.TryGetProperty("epoch", out var version) ? version.GetInt64() : 0;
            var reused = previous is not null && root.TryGetProperty("reused", out var same) && same.GetBoolean();
            var elements = new List<CdpElementRecord>();
            foreach (var item in root.GetProperty("elements").EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number)
                {
                    if (previous is null || !item.TryGetInt32(out var index) || (uint)index >= previous.Elements.Count)
                        return null;
                    elements.Add(previous.Elements[index]);
                    continue;
                }
                elements.Add(new CdpElementRecord(
                    item.GetProperty("marker").GetString() ?? string.Empty,
                    item.GetProperty("name").GetString() ?? string.Empty,
                    item.GetProperty("role").GetString() ?? string.Empty,
                    item.GetProperty("x").GetDouble(),
                    item.GetProperty("y").GetDouble(),
                    item.GetProperty("width").GetDouble(),
                    item.GetProperty("height").GetDouble(),
                    item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString()
                        : null,
                    item.TryGetProperty("offscreen", out var offscreen) && offscreen.GetBoolean(),
                    item.TryGetProperty("secret", out var secret) && secret.GetBoolean())
                {
                    Text = item.TryGetProperty("text", out var text) ? text.GetString() : null,
                    AriaKeyShortcuts = item.TryGetProperty("shortcuts", out var keys) ? keys.GetString() : null,
                });
            }

            var snapshot = new CdpDomSnapshot(
                root.TryGetProperty("devicePixelRatio", out var ratio) ? ratio.GetDouble() : 1,
                root.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                root.TryGetProperty("url", out var url) ? url.GetString() ?? string.Empty : string.Empty,
                reused ? previous!.Elements : elements)
            {
                Reused = reused,
                TextFound = root.TryGetProperty("textFound", out var textFound) && textFound.GetBoolean(),
                InnerWidth = root.TryGetProperty("innerWidth", out var width) ? width.GetDouble() : 0,
                InnerHeight = root.TryGetProperty("innerHeight", out var height) ? height.GetDouble() : 0,
                Token = root.TryGetProperty("token", out var token) ? token.GetString() : null,
                Epoch = epoch,
                DocumentId = root.TryGetProperty("documentId", out var id) ? id.GetString() : null,
                Truncated = root.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean(),
            };
            if (snapshot.Token is not null) _snapshots[port] = snapshot;
            return snapshot;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    internal async Task WaitForChangeAsync(int port, string title, string documentId, long epoch, int timeoutMs, CancellationToken ct)
    {
        var script = $$"""
            new Promise(resolve => {
              const state = window[Symbol.for('partner.cdp.elements')];
              if (!state?.waiters || state.id !== {{JsonSerializer.Serialize(documentId)}} || state.epoch !== {{epoch}})
                return resolve(true);
              const wake = () => {
                clearTimeout(timer);
                state.waiters.delete(wake);
                resolve(true);
              };
              const timer = setTimeout(wake, {{timeoutMs}});
              state.waiters.add(wake);
            })
            """;
        await SendAsync(port, title, script, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Presses a marked element. Null when the page could not be reached; a refusal when it could not press that
    /// element, reported rather than turned into a click at the coordinates it used to occupy.
    /// </summary>
    public async Task<UiaInvocation?> ActAsync(int port, string marker, string? windowTitle = null, CancellationToken ct = default,
        bool focusOnly = false, UiElement? expected = null, bool scrollOnly = false)
    {
        if (marker.Length > 55 || marker.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
        {
            return new UiaInvocation(false, "cdp.stale", "页面控件标记无效") { Evidence = DeliveryEvidence.NotDelivered };
        }

        var connection = await ConnectionAsync(port, windowTitle, ct).ConfigureAwait(false);
        if (connection is null) return new UiaInvocation(false, "cdp.stale", "页面已不可用") { Evidence = DeliveryEvidence.NotDelivered };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(EvaluateTimeout);
        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        string? result;
        try
        {
            var expression = ElementExpression(marker, expected, focusOnly, scrollOnly, watchValue: false);
            result = await connection.EvaluateAsync(expression, timeout.Token, () => DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = null; }

        if (result is null)
        {
            return new UiaInvocation(false, "cdp.click", "页面未确认控件调用结果");
        }

        try
        {
            using var document = JsonDocument.Parse(result);
            var ok = document.RootElement.GetProperty("ok").GetBoolean();
            var detail = document.RootElement.TryGetProperty("detail", out var value)
                ? value.GetString() ?? string.Empty
                : string.Empty;

            var method = scrollOnly ? "cdp.scroll" : focusOnly ? "cdp.focus" : "cdp.click";
            return new UiaInvocation(ok, ok ? method : "cdp.stale", detail)
            {
                Evidence = ok ? DeliveryEvidence.Posted : DeliveryEvidence.NotDelivered,
                StateChanged = document.RootElement.TryGetProperty("changed", out var changed) && changed.GetBoolean(),
            };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new UiaInvocation(false, "cdp.click", "页面返回了无法解析的控件调用结果");
        }
    }

    private static string ElementExpression(string marker, UiElement? expected, bool focusOnly, bool scrollOnly, bool watchValue) =>
        ActScript.Replace("%MARKER%", marker, StringComparison.Ordinal)
            .Replace("%REQUEST%", JsonSerializer.Serialize(new
            {
                focusOnly, scrollOnly, watchValue, name = expected?.Name, role = expected?.DomRole, text = expected?.Text,
            }), StringComparison.Ordinal);

    private const string InputChangedScript = """
        (() => {
          const state = window[Symbol.for('partner.cdp.elements')];
          const check = state?.checkInput;
          if (!check) return false;
          delete state.checkInput;
          return check();
        })()
        """;

    internal Task<UiaInvocation?> InputOnElementAsync(int port, string title, UiElement target, ActionKind kind,
        ActionParams parameters, CancellationToken ct)
    {
        var prefix = target.WindowId + "#cdp:";
        var marker = target.ElementId.StartsWith(prefix, StringComparison.Ordinal) ? target.ElementId[prefix.Length..] : string.Empty;
        if (marker.Length is 0 or > 55 || marker.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            return Task.FromResult<UiaInvocation?>(new UiaInvocation(false, "cdp.stale", "页面控件标记无效")
                { Evidence = DeliveryEvidence.NotDelivered });
        var typing = kind == ActionKind.TypeText;
        var commands = typing ? CdpInput.TextCommands(parameters.Text ?? string.Empty)
            : CdpInput.KeyCommands(parameters.VirtualKey, parameters.Modifiers);
        if (commands is null)
            return Task.FromResult<UiaInvocation?>(new UiaInvocation(false, "cdp.key", "页面调试协议不支持该按键")
                { Evidence = DeliveryEvidence.NotDelivered });
        var focus = ElementExpression(marker, target, focusOnly: true, scrollOnly: false, watchValue: typing);
        return SendInputAsync(port, title, commands, typing ? "cdp.type" : "cdp.key",
            typing ? $"已输入 {parameters.Text?.Length} 个字符{Quiet}" : $"已按键{Quiet}", ct, focus, typing);
    }

    /// <summary>What the page says about its own viewport — the numbers a screen point is converted with.</summary>
    public sealed record CdpViewport(double InnerWidth, double InnerHeight, double DevicePixelRatio);

    /// <summary>How long one batch of input commands may take. A drag is the longest and still well inside it.</summary>
    internal static readonly TimeSpan InputTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The page's viewport size and scale, or null when the page cannot be reached. Asked at the moment of the
    /// action, not remembered from the observation: a window resized in between would otherwise convert every
    /// screen point with the old size.
    /// </summary>
    public async Task<CdpViewport?> ViewportAsync(int port, string? windowTitle = null, CancellationToken ct = default)
    {
        var reply = await EvaluateAsync(
            port,
            "{ w: window.innerWidth, h: window.innerHeight, dpr: window.devicePixelRatio || 1 }",
            windowTitle,
            ct).ConfigureAwait(false);

        if (reply is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(reply);
            var root = document.RootElement;
            return new CdpViewport(root.GetProperty("w").GetDouble(), root.GetProperty("h").GetDouble(), root.GetProperty("dpr").GetDouble());
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sends input commands to the page the window names. Null when the page cannot be reached, so the caller
    /// can tell "this channel is not available" from "the page refused".
    /// </summary>
    internal async Task<UiaInvocation?> SendInputAsync(
        int port,
        string? windowTitle,
        IReadOnlyList<CdpCommand> commands,
        string method,
        string okDetail,
        CancellationToken ct,
        string? focusExpression = null,
        bool verifyValue = false)
    {
        var attempted = false;
        try
        {
            var connection = await ConnectionAsync(port, windowTitle, ct).ConfigureAwait(false);
            if (connection is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(InputTimeout);

            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            var outcome = await connection.RunAsync(commands, timeout.Token, () =>
            {
                if (!attempted) DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
                attempted = true;
            }, focusExpression, verifyValue).ConfigureAwait(false);

            return outcome switch
            {
                null => attempted ? new UiaInvocation(false, method, "页面未确认输入投递结果") : null,
                { FocusFailed: true } => new UiaInvocation(false, "cdp.stale", outcome.Error!)
                    { Evidence = DeliveryEvidence.NotDelivered },
                { Error: null } => new UiaInvocation(true, method, okDetail) { StateChanged = outcome.Changed },
                _ => new UiaInvocation(false, method, $"页面调试协议拒绝了命令（{outcome.Error}）")
                { Evidence = outcome.Completed > 0 ? DeliveryEvidence.Unknown : DeliveryEvidence.NotDelivered },
            };
        }
        catch (Exception error) when (
            error is WebSocketException or OperationCanceledException or JsonException or UriFormatException
                or InvalidOperationException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            if (!attempted) DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            return attempted ? new UiaInvocation(false, method, "页面连接中断，输入投递结果未知") : null;
        }
    }

    private const string Quiet = "（后台：页面调试协议，不需要前台，也不动用户的指针）";

    /// <summary>
    /// Tells the page to behave as the focused one without touching the window's real focus: key input reaches a
    /// page that believes it has the focus.
    /// </summary>
    public Task<UiaInvocation?> FocusAsync(int port, string? windowTitle, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, Array.Empty<CdpCommand>(), "cdp.focus", $"页面已设为聚焦{Quiet}", ct);

    /// <summary>Clicks at a viewport point (CSS pixels): once, or twice for a double click.</summary>
    public Task<UiaInvocation?> ClickAsync(int port, string? windowTitle, double x, double y, bool right, int count, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, CdpInput.ClickCommands(x, y, right, count), "cdp.click-at", $"已点击{Quiet}", ct);

    /// <summary>Moves the page's pointer to a viewport point, so hover styles and tooltips happen.</summary>
    public Task<UiaInvocation?> MoveAsync(int port, string? windowTitle, double x, double y, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, CdpInput.MoveCommands(x, y), "cdp.move", $"已移动页面指针{Quiet}", ct);

    /// <summary>Turns the wheel at a viewport point; positive notches scroll up.</summary>
    public Task<UiaInvocation?> WheelAsync(int port, string? windowTitle, double x, double y, int notches, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, CdpInput.WheelCommands(x, y, notches), "cdp.wheel", $"已滚动{Quiet}", ct);

    /// <summary>Drags between two viewport points.</summary>
    public Task<UiaInvocation?> DragAsync(int port, string? windowTitle, double fromX, double fromY, double toX, double toY, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, CdpInput.DragCommands(fromX, fromY, toX, toY), "cdp.drag", $"已拖拽{Quiet}", ct);

    /// <summary>
    /// Presses a key, with modifiers held around it. A key the protocol has no name for is refused here with
    /// the key's code, not sent as something else.
    /// </summary>
    public Task<UiaInvocation?> PressKeyAsync(int port, string? windowTitle, ushort virtualKey, IReadOnlyList<ushort> modifiers, CancellationToken ct = default)
    {
        var commands = CdpInput.KeyCommands(virtualKey, modifiers);
        return commands is null
            ? Task.FromResult<UiaInvocation?>(new UiaInvocation(false, "cdp.key", $"页面调试协议没有对应虚拟键 {virtualKey} 的键名：不发，免得发成别的键")
                { Evidence = DeliveryEvidence.NotDelivered })
            : SendInputAsync(port, windowTitle, commands, "cdp.key", $"已按键{Quiet}", ct);
    }

    /// <summary>
    /// The page of the tab a window shows, rendered by the browser. Works for a window behind others, minimized,
    /// or whose content the window system cannot capture (a GPU-composited surface prints as flat grey). Null
    /// when there is no page, no port, or the browser declined.
    /// </summary>
    public async Task<byte[]?> ScreenshotAsync(int port, string? windowTitle = null, CancellationToken ct = default)
    {
        try
        {
            var connection = await ConnectionAsync(port, windowTitle, ct).ConfigureAwait(false);
            if (connection is null)
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));

            var png = await connection.CaptureScreenshotAsync(timeout.Token).ConfigureAwait(false);
            if (png is null)
            {
                ForgetPages(port);
            }

            return png;
        }
        catch (Exception error) when (
            error is WebSocketException or OperationCanceledException or UriFormatException
                or InvalidOperationException or ObjectDisposedException)
        {
            ForgetPages(port);
            return null;
        }
    }

    /// <summary>Types text into whatever the page has focused.</summary>
    public Task<UiaInvocation?> TypeAsync(int port, string? windowTitle, string text, CancellationToken ct = default) =>
        SendInputAsync(port, windowTitle, CdpInput.TextCommands(text), "cdp.type", $"已输入 {text.Length} 个字符{Quiet}", ct);

    /// <summary>
    /// The first page on a debug port that matches what was asked for, falling back to the first page at all.
    /// Several tabs share one port, and without this rule a second window would read the first tab's DOM and
    /// press the first tab's buttons. The match is bidirectional, case-insensitive containment on the two
    /// titles; Chromium names the window after its page (often with a suffix), Electron after its app or page.
    /// </summary>
    private async Task<CdpPage?> ConnectAsync(int port, string? preferredTitle)
    {
        try
        {
            using var response = await _http
                .GetAsync($"http://127.0.0.1:{port}/json/list")
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);

            CdpPage? first = null;
            CdpPage? matching = null;
            var count = 0;
            foreach (var target in document.RootElement.EnumerateArray())
            {
                if (target.TryGetProperty("type", out var type) && type.GetString() != "page")
                {
                    continue;
                }

                if (!target.TryGetProperty("webSocketDebuggerUrl", out var socket) || socket.GetString() is not { Length: > 0 } url)
                {
                    continue;
                }

                var page = new CdpPage(
                    target.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
                    target.TryGetProperty("url", out var pageUrl) ? pageUrl.GetString() ?? string.Empty : string.Empty,
                    url);

                if (Matches(page.Title, preferredTitle))
                {
                    if (matching is not null) return null;
                    matching = page;
                }

                first ??= page;
                count++;
            }

            return matching ?? (count == 1 || string.IsNullOrWhiteSpace(preferredTitle) ? first : null);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a page's title and the window's title name the same tab: either containing the
    /// other, so "音乐 - 网易云音乐" matches the page titled "音乐" and vice versa.</summary>
    internal static bool Matches(string pageTitle, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle) || string.IsNullOrWhiteSpace(pageTitle))
        {
            return false;
        }

        var page = pageTitle.Trim();
        var window = windowTitle.Trim();
        if (window.Length == 0 || page.Length == 0)
        {
            return false;
        }

        return page.Contains(window, StringComparison.OrdinalIgnoreCase)
            || window.Contains(page, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reuse the socket for the endpoint selected by the page lookup. A title is a selection hint, so
    /// a title-less read and a named action can share the socket when both resolve to the same endpoint.
    /// </summary>
    private async Task<CdpConnection?> ConnectionAsync(int port, string? preferredTitle, CancellationToken ct)
    {
        var page = await _connect(port, preferredTitle).WaitAsync(ct).ConfigureAwait(false);
        if (page is null)
        {
            return null;
        }

        var key = (port, page.WebSocketDebuggerUrl);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var attempt = _connections.GetOrAdd(key, CreateConnectionAttempt);
            var opening = attempt.Value;
            if (opening.IsCompletedSuccessfully && opening.Result is { IsOpen: false } closed)
            {
                if (_connections.TryRemove(new(key, attempt)))
                {
                    closed.Dispose();
                }
                continue;
            }

            // Cancel only this caller's wait. Other callers may still need the handshake.
            return await opening.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private Lazy<Task<CdpConnection?>> CreateConnectionAttempt((int Port, string Url) key)
    {
        // GetOrAdd can call the factory more than once. Only the published Lazy starts a socket.
        Lazy<Task<CdpConnection?>>? attempt = null;
        attempt = new Lazy<Task<CdpConnection?>>(OpenAsync);
        return attempt;

        async Task<CdpConnection?> OpenAsync()
        {
            var connection = new CdpConnection(key.Url);
            var opened = false;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await connection.OpenAsync(timeout.Token).ConfigureAwait(false);
                opened = true;
                return connection;
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or UriFormatException
                or InvalidOperationException)
            {
                return null;
            }
            finally
            {
                if (!opened)
                {
                    connection.Dispose();
                    _connections.TryRemove(new(key, attempt!));
                }
            }
        }
    }

    /// <summary>One expression, one answer, over the connection held for the page the window names.</summary>
    private async Task<string?> SendAsync(int port, string? preferredTitle, string expression, CancellationToken ct)
    {
        try
        {
            var connection = await ConnectionAsync(port, preferredTitle, ct).ConfigureAwait(false);
            if (connection is null)
            {
                return null;
            }

            // A page that never answers must not hold the turn: the caller cannot tell a hang from slowness.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(EvaluateTimeout);

            var answer = await connection.EvaluateAsync(expression, timeout.Token).ConfigureAwait(false);
            if (answer is null)
            {
                ForgetPages(port);
            }

            return answer;
        }
        catch (Exception error) when (
            error is WebSocketException or OperationCanceledException or JsonException or UriFormatException
                or InvalidOperationException or ObjectDisposedException)
        {
            ForgetPages(port);
            return null;
        }
    }

    /// <summary>A debugger socket and its request counter.</summary>
    private sealed class CdpConnection(string url) : IDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _nextId;

        public bool IsOpen => _socket.State == WebSocketState.Open;

        /// <summary>
        /// Connects and switches the protocol on. <c>Runtime.enable</c> is required: without it the protocol has
        /// no record of the page's execution contexts, and <c>Runtime.evaluate</c> is answered against a default
        /// empty document, so every lookup finds nothing. The first call can even succeed, which makes it look
        /// intermittent.
        /// </summary>
        public async Task OpenAsync(CancellationToken ct)
        {
            await _socket.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);

            var enable = JsonSerializer.Serialize(new { id = 0, method = "Runtime.enable" });
            await _socket
                .SendAsync(Encoding.UTF8.GetBytes(enable), WebSocketMessageType.Text, true, ct)
                .ConfigureAwait(false);

            // The reply carries the context list, which nothing here asks for, but waiting for it is the point:
            // evaluating before it arrives hits the race described above.
            var buffer = new byte[64 * 1024];
            var message = new StringBuilder();

            for (var received = 0; received < 64; received++)
            {
                var result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new WebSocketException("the debug target closed the connection on enable");
                }

                message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

                if (!result.EndOfMessage)
                {
                    continue;
                }

                var reply = message.ToString();
                if (IsReplyTo(reply, 0))
                {
                    if (ErrorOf(reply) is { } error)
                    {
                        throw new WebSocketException($"the debug target rejected Runtime.enable: {error}");
                    }
                    return;
                }

                message.Clear();
            }

            throw new WebSocketException("the debug target did not acknowledge Runtime.enable");
        }

        private async Task<string?> EvaluateLockedAsync(string expression, CancellationToken ct)
        {
            var reply = await RoundTripAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise = true }, ct)
                .ConfigureAwait(false);
            return reply is null ? null : Extract(reply);
        }

        public async Task<string?> EvaluateAsync(string expression, CancellationToken ct, Action? beforeSend = null)
        {
            // One request at a time: replies are matched by id, and two in flight would leave this connection
            // holding an answer that belongs to the other request.
            await _gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                beforeSend?.Invoke();
                return await EvaluateLockedAsync(expression, ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The page navigated or the browser closed. The next call reconnects; this one reports nothing,
                // which the caller reads as "no controls", the same as any other unreachable page.
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>The page as the browser renders it, as PNG bytes, or null when the browser would not.</summary>
        public async Task<byte[]?> CaptureScreenshotAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                var reply = await RoundTripAsync(
                    "Page.captureScreenshot",
                    new { format = "png", fromSurface = true, captureBeyondViewport = false },
                    ct).ConfigureAwait(false);

                if (reply is null || ErrorOf(reply) is not null)
                {
                    return null;
                }

                using var document = JsonDocument.Parse(reply);
                return document.RootElement.TryGetProperty("result", out var result)
                    && result.TryGetProperty("data", out var data)
                    && data.GetString() is { Length: > 0 } base64
                        ? Convert.FromBase64String(base64)
                        : null;
            }
            catch (Exception error) when (error is WebSocketException or JsonException or FormatException)
            {
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Whether the page has been told to behave as the focused one. Per connection: it dies with the socket.</summary>
        private bool _focusEmulated;

        /// <summary>
        /// Sends a sequence of commands in order, holding the connection for the whole of it so another caller's
        /// request cannot land between a press and its release. The page is first told to behave as the focused
        /// one (<c>Emulation.setFocusEmulationEnabled</c>): a background window is not focused as far as the
        /// browser is concerned, and an unfocused page ignores key input and drops <c>:focus</c> styling. This
        /// changes what the page believes, not what the user sees.
        /// </summary>
        public sealed record BatchResult(int Completed, string? Error = null, bool FocusFailed = false, bool Changed = false);

        public async Task<BatchResult?> RunAsync(IReadOnlyList<CdpCommand> commands, CancellationToken ct, Action beforeSend,
            string? focusExpression, bool verifyValue)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                if (!_focusEmulated)
                {
                    if (commands.Count == 0) beforeSend();
                    var enabled = await RoundTripAsync(
                        "Emulation.setFocusEmulationEnabled", new { enabled = true }, ct).ConfigureAwait(false);
                    if (enabled is null)
                    {
                        return null;
                    }

                    _focusEmulated = ErrorOf(enabled) is null;
                    if (!_focusEmulated) return new BatchResult(0, "Emulation.setFocusEmulationEnabled: " + ErrorOf(enabled));
                }

                // Emulation may itself trigger focus handlers. Resolve the field afterwards, on this socket,
                // and keep the same gate until the input and its verification have finished.
                if (focusExpression is not null)
                {
                    DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
                    var focus = await EvaluateLockedAsync(focusExpression, ct).ConfigureAwait(false);
                    if (focus is null) return null;
                    using var result = JsonDocument.Parse(focus);
                    if (!result.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
                        return new BatchResult(0, "页面控件未获得焦点或不可编辑", FocusFailed: true);
                }

                var completed = 0;
                foreach (var command in commands)
                {
                    beforeSend();
                    var reply = await RoundTripAsync(command.Method, command.Params, ct).ConfigureAwait(false);
                    if (reply is null)
                    {
                        return null;
                    }

                    if (ErrorOf(reply) is { } error)
                    {
                        return new BatchResult(completed, $"{command.Method}: {error}");
                    }
                    completed++;

                    if (command.DelayMs > 0)
                    {
                        await Task.Delay(command.DelayMs, ct).ConfigureAwait(false);
                    }
                }

                if (verifyValue)
                {
                    try
                    {
                        var changed = await EvaluateLockedAsync(InputChangedScript, ct).ConfigureAwait(false);
                        return new BatchResult(completed, Changed: changed == "true");
                    }
                    catch (Exception error) when (error is WebSocketException or JsonException or OperationCanceledException
                        or InvalidOperationException or KeyNotFoundException)
                    {
                        // A failed verification cannot undo an acknowledged input.
                        return new BatchResult(completed);
                    }
                }
                return new BatchResult(completed);
            }
            catch (WebSocketException)
            {
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// One request and the message that answers it. The gate is the caller's: this assumes it is the only
        /// request in flight.
        /// </summary>
        private async Task<string?> RoundTripAsync(string method, object parameters, CancellationToken ct)
        {
            var id = ++_nextId;
            var request = JsonSerializer.Serialize(new { id, method, @params = parameters });

            await _socket
                .SendAsync(Encoding.UTF8.GetBytes(request), WebSocketMessageType.Text, true, ct)
                .ConfigureAwait(false);

            var buffer = new byte[256 * 1024];
            var message = new StringBuilder();

            // A websocket message is one protocol message, and that framing matters here: two replies read into
            // one string are not parseable as a single document, so every read after the first would fail. A
            // screenshot is megabytes of base64 in one message, hence the generous frame bound.
            for (var received = 0; received < 4096; received++)
            {
                var result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

                if (!result.EndOfMessage)
                {
                    continue;
                }

                // The browser pushes its own events on this socket, so a message answering a different id is
                // stepped over.
                if (IsReplyTo(message.ToString(), id))
                {
                    return message.ToString();
                }

                message.Clear();
            }

            return null;
        }

        /// <summary>The protocol error a reply carries, or null when it succeeded.</summary>
        private static string? ErrorOf(string reply)
        {
            try
            {
                using var document = JsonDocument.Parse(reply);
                if (!document.RootElement.TryGetProperty("error", out var error))
                {
                    return null;
                }

                return error.TryGetProperty("message", out var text) ? text.GetString() ?? "error" : "error";
            }
            catch (JsonException)
            {
                return "unreadable reply";
            }
        }

        /// <summary>
        /// Whether this message answers <paramref name="id"/>. Kept apart from reading the answer because not
        /// every reply carries one: the <c>Runtime.enable</c> acknowledgement has no value, and asking it for one
        /// would fail on a reply that arrived perfectly.
        /// </summary>
        private static bool IsReplyTo(string message, int id)
        {
            try
            {
                using var document = JsonDocument.Parse(message);
                return document.RootElement.TryGetProperty("id", out var reply)
                    && reply.ValueKind == JsonValueKind.Number
                    && reply.GetInt32() == id;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // Callers on an expired socket may still need to release the managed semaphore.
        public void Dispose() => _socket.Dispose();
    }
    /// <summary>
    /// The value out of a <c>Runtime.evaluate</c> response, as text. A string comes back as itself; anything
    /// structured comes back as its own JSON. Strings are not re-encoded: a page that answers "已点击" must
    /// arrive as those characters, not as a quoted string that never compares equal.
    /// </summary>
    private static string? Extract(string received)
    {
        try
        {
            using var document = JsonDocument.Parse(received);
            var result = document.RootElement.GetProperty("result");

            if (result.TryGetProperty("exceptionDetails", out _))
            {
                return null;
            }

            var payload = result.GetProperty("result");

            // An exception in the page, an unserialisable value, a timeout: each arrives as a result with no
            // value, and asking for one anyway would throw out of a read that should report nothing.
            if (!payload.TryGetProperty("value", out var value))
            {
                return null;
            }

            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => value.GetRawText(),
            };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
