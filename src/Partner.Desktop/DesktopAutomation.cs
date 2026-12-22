using System.Diagnostics;
using Partner.Core.Diagnostics;
using Partner.Desktop.Capture;
using Partner.Desktop.Input;
using Partner.Desktop.Interop;
using Partner.Desktop.Perception;
using Partner.Desktop.Telemetry;
using Partner.Desktop.Tools;
using Partner.Desktop.Windows;

namespace Partner.Desktop;

public sealed record DesktopAction
{
    public required string ActionId { get; init; }

    public required string ObsId { get; init; }

    public required string EntityId { get; init; }

    public required ActionKind Kind { get; init; }

    public required string ParamsJson { get; init; }

    public required DateTimeOffset LeaseExpiresAt { get; init; }

    public required bool GuardPassed { get; init; }

    public string? GuardReason { get; init; }

    /// <summary>
    /// Whether the target had to be brought to the front before the input was injected, because something was
    /// covering the point. Reported because it changes what the user sees (their foreground window moves).
    /// </summary>
    public bool Raised { get; init; }

    public InjectionResult? Injection { get; init; }

    public VerifyResult? PostVerify { get; init; }

    public bool AlreadySatisfied { get; init; }

    public string? Method { get; init; }
}

public sealed record DesktopLatency(double P50Ms, double P99Ms, double MaxMs);

/// <summary>
/// What one screenshot offered the model, kept so the server — not the model — owns the conversion from the
/// picture the model is looking at to the screen the pointer moves on.
/// <para>
/// The model reports a position as pixels <b>on the picture it holds</b> (px/py + the picture's mediaId); the
/// server maps it through the rectangle the picture was taken at. The scale for the two axes is carried
/// separately, because a capture cropped to the visible frame and a rescale to the token budget do not have to
/// keep the aspect they started with.
/// </para>
/// </summary>
/// <param name="EntityId">The window the picture is a view of.</param>
/// <param name="ScreenRect">Where the picture's top-left pixel sat on the screen when it was taken.</param>
/// <param name="PictureWidth">The encoded picture's width, in picture pixels.</param>
/// <param name="PictureHeight">The encoded picture's height, in picture pixels.</param>
/// <param name="ObsId">The observation the picture was taken against — the audit trail.</param>
public sealed record ShownPicture(
    string EntityId,
    PixelRect ScreenRect,
    int PictureWidth,
    int PictureHeight,
    string ObsId)
{
    /// <summary>Screen pixels per picture pixel, per axis.</summary>
    public (double X, double Y) Scale => (
        PictureWidth > 0 ? ScreenRect.Width / (double)PictureWidth : 1,
        PictureHeight > 0 ? ScreenRect.Height / (double)PictureHeight : 1);
}

/// <summary>
/// The desktop facade: observe windows → issue a lease → inject input → verify.
/// <para>
/// Three rules are structural here, not advisory:
/// <list type="bullet">
///   <item><b>No action without a valid lease.</b> The lease is validated with the fixed four-step order
///   and a rejection never reaches <c>SendInput</c>.</item>
///   <item><b>Injected input goes only where the named window can receive it.</b> Pointer input is global,
///   so a point inside the target's rectangle can still be covered by another window; the point is
///   hit-tested first and a cover is refused by name rather than clicked through (see
///   <see cref="Occlusion"/>). A UI Automation pattern is exempt: it reaches the control itself, which is
///   the one way to press a covered control.</item>
///   <item><b>No action is reported as successful without verification.</b> The result carries the
///   <see cref="VerifyResult"/>, including <c>Indeterminate</c> when it could not be measured.</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class DesktopAutomation : IDisposable
{
    private readonly IScreenCapture _capture;
    private readonly InputInjector _injector;
    private readonly LeaseStore _leases;
    private readonly LeaseTtlPolicy _ttlPolicy;
    private readonly PostActionVerifier _verifier;
    private readonly TimeProvider _clock;
    private readonly Func<int, int, PointTarget> _hitTest;

    /// <summary>Overridable so input can be checked without making a real window foreground.</summary>
    private readonly Func<nint, bool> _isForeground;

    /// <summary>The current bounds of the virtual desktop.</summary>
    private readonly Func<VirtualDesktop> _virtualDesktop;

    /// <summary>
    /// One window's UI Automation walk. Overridable so an observation can be driven, with a chosen truncation
    /// reason, without a real desktop.
    /// </summary>
    private readonly Func<nint, string, bool, (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes, WalkStopReason Stopped)> _walk;

    /// <summary>
    /// Top-level window enumeration. Overridable for the same reason as <see cref="_walk"/>: which windows an
    /// observation is about must not be decided by whatever happens to be open on the machine running a test.
    /// </summary>
    private readonly Func<IReadOnlyList<DesktopWindow>> _windows;

    /// <summary>
    /// The DOM side of a Chromium window, and the ports of the ones this agent launched. Null-safe everywhere:
    /// a window without a debug port simply has no DOM elements, and stays on the coordinate path.
    /// </summary>
    private readonly CdpDomSource? _cdp;

    private readonly CdpRegistry? _cdpPorts;

    /// <summary>
    /// The launch tool, when it shares the registry above. Null means this automation did not open the ports,
    /// which is a configuration, not a failure.
    /// </summary>
    private readonly DesktopLaunchTool? _launch;

    /// <summary>Overridable so the DOM path is exercised without a browser.</summary>
    private readonly Func<nint, (int X, int Y)> _clientOrigin;

    /// <summary>
    /// The UIPI gate, called before any <c>SendInput</c>-carried action: null uses the real one, and an
    /// override lets tests answer for it without a real token.
    /// </summary>
    private readonly Func<nint, string?> _integrity;

    /// <summary>
    /// Where tool measurements land, when there is one. The automation emits only the walk side (latency,
    /// truncation); tool results belong to the tools. A null sink means "no telemetry".
    /// </summary>
    private readonly ITelemetrySink? _telemetry;

    public CdpDomSource? Cdp => _cdp;

    public CdpRegistry? CdpPorts => _cdpPorts;

    /// <summary>
    /// A launch tool wired to the same port registry, or null when this automation did not open the ports.
    /// <para>
    /// The tool takes the registry at construction rather than being handed one afterwards: a port is recorded
    /// by the launch that opened it, and a launch tool that could not write to the registry would produce a
    /// window whose DOM stays invisible for the rest of the process's life.
    /// </para>
    /// </summary>
    public DesktopLaunchTool? LaunchTool => _launch
        ?? (_cdpPorts is null ? null : new DesktopLaunchTool(startMenuRoots: null, ports: _cdpPorts, inputMode: _inputMode));

    /// <summary>
    /// How far an action may go to reach its target, read at the moment of each action: the mode is a setting,
    /// and it can change while the process runs.
    /// </summary>
    private readonly Func<InputMode> _inputMode;

    /// <summary>The window's client area on the screen. Overridable so the page-coordinate conversion needs no desktop.</summary>
    private readonly Func<nint, PixelRect?> _clientRect;

    /// <summary>The mode in force now.</summary>
    public InputMode Mode => _inputMode();

    /// <summary>
    /// The latest action latencies, newest overwriting oldest. A fixed ring buffer, so it stays bounded and
    /// parallel actions cannot corrupt it.
    /// </summary>
    private readonly double[] _actionLatenciesMs = new double[LatencySamples];

    private const int LatencySamples = 512;
    private readonly object _latencyGate = new();
    private int _latencyCount;
    private int _latencyNext;

    /// <summary>
    /// The last walk of each window: its numbered elements and the live controls behind them.
    /// <para>
    /// Kept so pressing a control by id does not walk the same UI Automation tree twice. The observation the
    /// action is checked against already re-walks the target window, and that walk is the fresher one.
    /// </para>
    /// <para>
    /// Published as a unit together with the truncation reasons (<see cref="WalkSnapshot"/>) rather than written
    /// in place: the step budget allows parallel tool calls, so two observations can be in flight at once, and a
    /// dictionary that both of them mutate mid-walk hands one call's truncation reasons to the other's entities.
    /// </para>
    /// </summary>
    private WalkSnapshot _walkState = WalkSnapshot.Empty;

    /// <summary>The window the last action was aimed at; an unfiltered observation keeps looking into it.</summary>
    private volatile string? _recentWindowId;

    /// <summary>
    /// One observation's walks and truncation reasons, immutable once published.
    /// <para>
    /// The two belong together: they are replaced at exactly the same moments, and reading one from a different
    /// observation than the other would attach a truncation count to somebody else's walk.
    /// </para>
    /// </summary>
    private sealed record WalkSnapshot(
        IReadOnlyDictionary<string, (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes)> Walks,
        IReadOnlyDictionary<string, WalkStopReason> Truncated)
    {
        public static WalkSnapshot Empty { get; } = new(
            new Dictionary<string, (IReadOnlyList<UiElement>, IReadOnlyList<IUiNode>)>(StringComparer.Ordinal),
            new Dictionary<string, WalkStopReason>(StringComparer.Ordinal));
    }

    /// <summary>
    /// Whether a stop reason means "this window's control list may be incomplete".
    /// <para>
    /// Every reason other than <see cref="WalkStopReason.None"/> means the walk stopped before the tree ran
    /// out. Depth and the per-window control cap are ordinary bounds; visited/time ran out of budget; fault,
    /// refused, unresponsive and gone are the provider failing. The model is told which, because "there is no
    /// such control" and "we stopped looking, here is why" lead to different next steps.
    /// </para>
    /// </summary>
    internal static WalkStopReason? CutOff(WalkStopReason stopped) =>
        stopped == WalkStopReason.None ? null : stopped;

    private volatile DesktopObservation? _lastObservation;
    private readonly object _domGate = new();
    private int _observationSequence;

    public DesktopAutomation(
        IScreenCapture? capture = null,
        LeaseTtlPolicy? ttlPolicy = null,
        TimeSpan? verifyBudget = null,
        TimeProvider? clock = null,
        InputInjector? injector = null,
        Func<int, int, PointTarget>? hitTest = null,
        Func<nint, bool>? isForeground = null,
        Func<VirtualDesktop>? virtualDesktop = null,
        CdpDomSource? cdp = null,
        CdpRegistry? cdpPorts = null,
        Func<nint, (int X, int Y)>? clientOrigin = null,
        DesktopLaunchTool? desktopLaunch = null,
        Func<nint, string?>? integrityRefusal = null,
        ITelemetrySink? telemetry = null,
        Func<nint, string, (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes, WalkStopReason Stopped)>? walk = null,
        Func<InputMode>? inputMode = null,
        Func<nint, PixelRect?>? clientRect = null,
        Func<IReadOnlyList<DesktopWindow>>? windows = null,
        IReadOnlyList<IMediaKeyboardDevice>? mediaKeyboards = null)
    {
        _inputMode = inputMode ?? (() => InputMode.Foreground);
        _mediaKeyboards = mediaKeyboards?.ToArray() ?? [];
        _clientRect = clientRect ?? (handle =>
        {
            if (!NativeMethods.GetClientRect(handle, out var size))
            {
                return null;
            }

            var origin = new NativeMethods.Point { X = 0, Y = 0 };
            return NativeMethods.ClientToScreen(handle, ref origin)
                ? new PixelRect(origin.X, origin.Y, size.Width, size.Height)
                : null;
        });

        // Both seams exist so the observation's shared state can be exercised without a real desktop: a walk
        // that returns a chosen truncation reason drives the concurrent case, and window enumeration is a real
        // API that would otherwise decide which windows the test is about.
        _walk = walk is null ? UiaTree.ReadNumberedWithNodes : (handle, id, _) => walk(handle, id);
        _windows = windows ?? WindowEnumerator.List;
        _capture = capture ?? new GdiScreenCapture();
        _injector = injector ?? new InputInjector();
        _clock = clock ?? TimeProvider.System;
        _ttlPolicy = ttlPolicy ?? LeaseTtlPolicy.Default;
        _leases = new LeaseStore(_ttlPolicy);
        _verifier = new PostActionVerifier(_capture, verifyBudget);
        _hitTest = hitTest ?? HitTest.At;

        // Spelled out rather than inlined: the null-coalescing operator cannot mix a delegate and a lambda
        // here without the target type being inferred from the wrong side.
        var foreground = isForeground ?? new Func<nint, bool>(handle => NativeMethods.GetForegroundWindow() == handle);
        _isForeground = foreground;

        _virtualDesktop = virtualDesktop ?? VirtualDesktop.Current;

        _cdp = cdp;
        _cdpPorts = cdpPorts;

        // A window with a debug port can be photographed by its browser when the window system only sees grey.
        // Only the default capture is wrapped: a caller who supplied its own (a test double) gets exactly that.
        if (capture is null && cdp is not null && cdpPorts is not null)
        {
            _capture = new CdpAssistedCapture(
                _capture,
                handle =>
                {
                    NativeMethods.GetWindowThreadProcessId(handle, out var pid);
                    return pid == 0 ? null : cdpPorts.PortOf((int)pid);
                },
                (port, title, token) => cdp.ScreenshotAsync(port, title, token),
                _clientRect,
                handle => _lastObservation?.Find(handle.ToString("x"))?.Label,
                cdp.ViewportAsync);
            _verifier = new PostActionVerifier(_capture, verifyBudget);
        }
        _launch = desktopLaunch;

        // The page reports viewport coordinates; the client area's screen origin is the only thing that turns
        // them into something a person could have clicked. A negative one means the window could not say where
        // its content starts, which is a reason not to guess rather than a read failure.
        _clientOrigin = clientOrigin ?? (handle =>
        {
            var origin = new NativeMethods.Point { X = 0, Y = 0 };
            return NativeMethods.ClientToScreen(handle, ref origin) ? (origin.X, origin.Y) : (X: -1, Y: -1);
        });

        _integrity = integrityRefusal ?? new IntegrityGate().Refusal;
        _telemetry = telemetry;
        _clockLocal = clock ?? TimeProvider.System;
    }

    private readonly TimeProvider _clockLocal;

    public IScreenCapture Capture => _capture;

    public Task<CaptureResult> CaptureWindowAsync(nint handle, CancellationToken ct = default) =>
        _capture.CaptureWindowAsync(handle, CaptureOptions, ct);

    private WindowCaptureOptions CaptureOptions => new(Mode != InputMode.Background, () => Mode != InputMode.Background);

    /// <summary>The telemetry sink, when one was wired; the tools record their own halves through it.</summary>
    public ITelemetrySink? Telemetry => _telemetry;

    /// <summary>
    /// The whole virtual desktop in one frame, wherever it starts and however it spans monitors.
    /// <para>
    /// This is the observation level under "window": the taskbar, the tray, notification banners and desktop
    /// icons belong to no top-level window, so no window capture contains them. The bounds are read now (they
    /// can change with the monitor layout) and travel with the frame as its <c>ScreenRect</c>, which is the
    /// same contract every window capture keeps.
    /// </para>
    /// </summary>
    public async Task<CaptureResult> CaptureDesktopAsync(CancellationToken ct = default)
    {
        var desktop = _virtualDesktop();
        var frame = await _capture.CaptureScreenRegionAsync(
            desktop.X, desktop.Y, desktop.Width, desktop.Height, ct).ConfigureAwait(false);

        return frame.Ok
            ? frame with { Scope = CaptureScope.Desktop, ScreenRect = new PixelRect(desktop.X, desktop.Y, desktop.Width, desktop.Height) }
            : frame;
    }

    /// <summary>
    /// The most recent observation, or null before the first one. Exposed so a caller can check what it is about
    /// to act on without re-observing — a fresh observation would mint a fresh lease and make the lease
    /// mechanism vacuous.
    /// </summary>
    public DesktopObservation? LastObservation => _lastObservation;

    /// <summary>
    /// The window whose picture the model was last shown, if any. It is the referent for a click that names no
    /// window: the model worked its coordinates out from that picture, so when several windows overlap the
    /// point, that is the one it meant.
    /// </summary>
    public string? LastShownEntityId { get; private set; }

    /// <summary>Records which window was just shown to the model. Called by the screenshot tool.</summary>
    public void MarkShown(string entityId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        LastShownEntityId = entityId;
    }

    /// <summary>How many pictures a media id stays addressable by. Older screenshots age out rather than letting
    /// the map grow with the session.</summary>
    private const int PictureMemory = 8;

    private readonly object _picturesGate = new();

    /// <summary>mediaId → the picture the server created it from, oldest evicted.</summary>
    private readonly Dictionary<string, ShownPicture> _pictures = new(StringComparer.Ordinal);

    private readonly List<string> _pictureOrder = [];

    /// <summary>Records one picture the model was just shown, addressable by its media id, so the server owns
    /// the picture→screen conversion for it (see <see cref="ShownPicture"/>).</summary>
    public void RecordPicture(string mediaId, ShownPicture picture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaId);
        ArgumentNullException.ThrowIfNull(picture);

        lock (_picturesGate)
        {
            if (_pictures.Remove(mediaId))
            {
                _pictureOrder.Remove(mediaId);
            }

            _pictureOrder.Add(mediaId);
            _pictures[mediaId] = picture;

            while (_pictureOrder.Count > PictureMemory)
            {
                var evicted = _pictureOrder[0];
                _pictureOrder.RemoveAt(0);
                _pictures.Remove(evicted);
            }
        }
    }

    /// <summary>The picture a media id was created from, or null when it has aged out (or never was one).
    /// Null is reported to the model rather than resolved against a newer picture: coordinates taken off one
    /// picture and applied to another are the misaligned click this mechanism exists to prevent.</summary>
    public ShownPicture? PictureOf(string mediaId)
    {
        if (string.IsNullOrEmpty(mediaId))
        {
            return null;
        }

        lock (_picturesGate)
        {
            return _pictures.TryGetValue(mediaId, out var picture) ? picture : null;
        }
    }

    public LeaseStore Leases => _leases;

    /// <summary>The window the last action was aimed at, or null before any.</summary>
    public string? RecentWindowId => _recentWindowId;

    /// <summary>
    /// Gives a named control the keyboard focus and confirms it, for a keyboard action that must land in that
    /// control rather than wherever the caret happens to be. Null on success, otherwise the refusal to return.
    /// </summary>
    public string? EnsureElementFocus(
        string entityId,
        string elementId,
        string? expectedIdentity = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementId);

        return UiaTree.EnsureKeyboardFocus(
            ParseHandle(entityId), entityId, elementId, WalkOf(entityId), expectedIdentity, ct);
    }

    /// <summary>
    /// Looks again at the window an action is about to hit.
    /// <para>
    /// Re-reading a window's whole control tree before every click is most of what a click costs. An action that
    /// names no control (a bare coordinate) does not need the tree to be fresh, only the window to be where it
    /// was: when its lease is still live and its rectangle is unchanged, the controls the model was shown are
    /// still where it was shown them, so only the windows are listed again.
    /// </para>
    /// </summary>
    /// <param name="reusedElements">True when the control tree was not re-read.</param>
    public DesktopObservation ObserveForAct(string entityId, bool coordinateOnly, out bool reusedElements)
    {
        reusedElements = false;

        if (coordinateOnly
            && _leases.Peek(entityId) is { } lease
            && lease.ExpiresAt > _clock.GetUtcNow()
            && _lastObservation?.Find(entityId) is { } was)
        {
            var cheap = Observe(walkWindow: _ => false);
            if (cheap.Find(entityId) is { } now
                && string.Equals(now.LayoutDigest, was.LayoutDigest, StringComparison.Ordinal))
            {
                reusedElements = true;
                return cheap;
            }
        }

        return Observe(elementsFor: entityId);
    }

    /// <summary>
    /// Reads one window's controls and nothing else: no window listing, no new generation, no leases. For a caller
    /// that is only waiting to see whether something has appeared, which would otherwise re-enumerate the desktop
    /// and re-issue every lease several times a second. Numbered by the same walk an observation uses, so an id
    /// found here is the id that observation would give.
    /// </summary>
    public IReadOnlyList<UiElement> ProbeElements(string entityId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);

        var (elements, _, _) = _walk(ParseHandle(entityId), entityId, false);
        return elements;
    }

    /// <summary>Observes the current windows and issues a fresh generation.</summary>
    /// <param name="scope">What kind of view asked, which changes the lease TTL.</param>
    /// <param name="payloadBytes">How much was sent with it, which also changes the TTL.</param>
    /// <param name="elementsFor">
    /// When set, only this window's UI Automation tree is read; the other windows keep the elements the model was
    /// already shown. Reading every window's tree costs seconds, and an action re-checks one window, so the walk
    /// is aimed at that one. Ids are per-window indices, so the carried elements stay valid as references; the
    /// target's own are re-read, which is what makes a stale element detectable.
    /// </param>
    public DesktopObservation Observe(
        ObserveScope scope = ObserveScope.Action,
        int payloadBytes = 0,
        string? elementsFor = null,
        Func<DesktopWindow, bool>? walkWindow = null,
        bool includeShortcuts = false)
    {
        var watch = Stopwatch.StartNew();
        return ObserveCore(_windows(), scope, payloadBytes, elementsFor, walkWindow, includeShortcuts, watch, null);
    }

    private sealed record PageControls(CdpDomSource.CdpDomSnapshot Page, IReadOnlyList<UiElement> Elements);

    /// <summary>Read page controls first. Empty or unavailable pages still get a native walk.</summary>
    public async Task<DesktopObservation> ObserveAsync(Func<DesktopWindow, bool>? walkWindow = null,
        bool includeShortcuts = false, CancellationToken ct = default, bool includeNative = false)
    {
        var watch = Stopwatch.StartNew();
        var windows = _windows();
        var selected = windows.Where(window => walkWindow?.Invoke(window) != false).ToList();
        var pages = new Dictionary<string, PageControls>();
        foreach (var window in selected.DistinctBy(window => window.ProcessId))
        {
            ct.ThrowIfCancellationRequested();
            var id = window.Handle.ToString("x");
            var page = await ReadPageAsync(id, window.ProcessId, window.ProcessName, window.Title, includeShortcuts, ct)
                .ConfigureAwait(false);
            if (page is not null) pages.Add(id, page);
        }

        ct.ThrowIfCancellationRequested();
        var handles = selected.Select(window => window.Handle).ToHashSet();
        return ObserveCore(windows, ObserveScope.Action, 0, null,
            walkWindow is null ? null : window => handles.Contains(window.Handle), includeShortcuts, watch, pages, includeNative);
    }

    private async Task<PageControls?> ReadPageAsync(string id, int processId, string? process, string title,
        bool shortcuts, CancellationToken ct, string? waitText = null, bool exact = false)
    {
        if (_cdp is null || _cdpPorts is null) return null;
        var watch = Stopwatch.StartNew();
        var handle = ParseHandle(id);
        (int X, int Y) client;
        CdpDomSource.CdpDomSnapshot? page;
        try
        {
            var port = _cdpPorts.PortOf(processId) ?? await _cdpPorts.DiscoverAsync(processId, process, ct).ConfigureAwait(false);
            if (port is null) return null;
            client = _clientOrigin(handle);
            if (client == (-1, -1)) return null;
            page = await _cdp.ReadAsync(port.Value, title, ct, shortcuts, waitText, exact).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            LatencyTracker.Record("desktop.dom.fallback", watch.Elapsed);
            return null;
        }
        LatencyTracker.Record(page switch
        {
            null or { Elements.Count: 0 } => "desktop.dom.fallback",
            { Reused: true } => "desktop.dom.reused",
            _ => "desktop.dom.read",
        }, watch.Elapsed);
        if (page is null) return null;
        if (page.InnerWidth > 0 && page.InnerHeight > 0 && _clientRect(handle) is { } rect)
        {
            client = CdpInput.ViewportOrigin(rect, page.InnerWidth, page.InnerHeight, page.DevicePixelRatio) ?? client;
        }
        return new PageControls(page, page.Elements.Select(record =>
            CdpDomSource.ToElement(record, id, client.X, client.Y, page.DevicePixelRatio)).ToList());
    }

    internal async Task<DesktopObservation?> WaitForPageElementAsync(UiEntity window, Func<UiElement, bool> matches,
        TimeSpan timeout, CancellationToken ct, string? waitText, bool exact)
    {
        if (_cdp is null || _cdpPorts?.PortOf(window.ProcessId) is not { } port) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        var elapsed = Stopwatch.StartNew();
        try
        {
            while (elapsed.Elapsed < timeout)
            {
                budget.Token.ThrowIfCancellationRequested();
                var controls = await ReadPageAsync(window.EntityId, window.ProcessId, window.Value, window.Label,
                    false, budget.Token, waitText, exact).ConfigureAwait(false);
                if (controls is not null && (controls.Page.TextFound || controls.Elements.Any(matches)))
                {
                    var watch = Stopwatch.StartNew();
                    var windows = _windows();
                    budget.Token.ThrowIfCancellationRequested();
                    var current = windows.FirstOrDefault(candidate => candidate.Handle.ToString("x") == window.EntityId);
                    if (current is null || current.ProcessId != window.ProcessId || current.ProcessStartTicks != window.ProcessStartTicks)
                        return null;
                    // A page containing only static text is already a successful wait. Avoid UIA settling.
                    return ObserveCore(windows, ObserveScope.Action, 0, window.EntityId, null, false, watch,
                        new Dictionary<string, PageControls> { [window.EntityId] = controls });
                }

                // Check the epoch in the same evaluation that subscribes, so a change between calls is never lost.
                // A short timer also covers navigation, CSS changes and programmatically assigned values.
                if (controls?.Page is { DocumentId: { } documentId, Token: not null } page)
                    await _cdp.WaitForChangeAsync(port, window.Label, documentId, page.Epoch, 400, budget.Token).ConfigureAwait(false);
                else
                    await Task.Delay(100, budget.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        finally
        {
            LatencyTracker.Record("desktop.dom.wait", elapsed.Elapsed);
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }

    private DesktopObservation ObserveCore(IReadOnlyList<DesktopWindow> windows, ObserveScope scope, int payloadBytes,
        string? elementsFor, Func<DesktopWindow, bool>? walkWindow, bool includeShortcuts, Stopwatch watch,
        Dictionary<string, PageControls>? pages, bool includeNative = false)
    {
        // Narrower than "every window": a UI Automation tree is read only for the windows asked for. The rest
        // still appear as windows (they are on the desktop), and keep whatever elements the model was last shown.
        var partial = elementsFor is not null || walkWindow is not null;
        var walked = new HashSet<string>(StringComparer.Ordinal);

        // Elements are read per window and numbered inside this observation: an id is a position in this
        // answer, not a handle that survives a new one, which is what makes a stale element detectable.
        var elements = new List<UiElement>();

        // This call's own walks and truncation reasons, seeded from the published state and published back at
        // the end. Two observations may be in flight (the step budget allows parallel tool calls), so neither
        // the dictionaries nor the entries inside them are written in place: a full walk replaces both wholesale,
        // a one-window walk carries the other windows' entries forward untouched, which is the same lockstep pair
        // the previous walk produced and the invariant an element id's meaning rests on.
        var walks = new Dictionary<string, (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes)>(StringComparer.Ordinal);
        var truncated = new Dictionary<string, WalkStopReason>(StringComparer.Ordinal);
        var retained = new HashSet<string>(StringComparer.Ordinal);
        var documents = new Dictionary<string, (string Id, bool Complete)>();
        IReadOnlyList<UiElement> previousElements = [];
        if (partial)
        {
            WalkSnapshot previousWalk;
            lock (_domGate)
            {
                previousWalk = _walkState;
                if (_lastObservation is { } previous)
                {
                    previousElements = previous.Elements;
                    foreach (var (id, document) in previous.DomDocuments) documents[id] = document;
                    foreach (var window in windows)
                    {
                        var id = window.Handle.ToString("x");
                        if (previous.Find(id) is { } old && old.ProcessId == window.ProcessId
                            && old.ProcessStartTicks == window.ProcessStartTicks) retained.Add(id);
                    }
                }
            }
            foreach (var (id, walk) in previousWalk.Walks)
            {
                if (retained.Contains(id)) walks[id] = walk;
            }

            foreach (var (id, reason) in previousWalk.Truncated)
            {
                if (retained.Contains(id)) truncated[id] = reason;
            }
        }

        foreach (var window in windows)
        {
            var windowId = window.Handle.ToString("x");

            if (elementsFor is not null && !string.Equals(windowId, elementsFor, StringComparison.Ordinal))
            {
                continue;
            }

            if (walkWindow is not null && !walkWindow(window))
            {
                continue;
            }

            walked.Add(windowId);
            if (pages?.GetValueOrDefault(windowId) is { } controls && (controls.Elements.Count > 0 || controls.Page.TextFound))
            {
                elements.AddRange(controls.Elements);
                if (!includeNative)
                {
                    walks.Remove(windowId);
                    truncated.Remove(windowId);
                    if (controls.Page.Truncated) truncated[windowId] = WalkStopReason.Depth;
                    continue;
                }
            }

            // Numbered by the same helper the picture's marks go through, so an id on a mark and the id in this
            // observation name the same control. A walk substitute (or a provider that breaks outside its own
            // catch) must degrade this window to "incomplete, with a reason", not fail the whole observation.
            IReadOnlyList<UiElement> numbered;
            IReadOnlyList<IUiNode> nodes;
            WalkStopReason stopped;
            var walkStart = Stopwatch.GetTimestamp();
            try
            {
                (numbered, nodes, stopped) = _walk(window.Handle, windowId, includeShortcuts);
            }
            catch (Exception error)
            {
                numbered = Array.Empty<UiElement>();
                nodes = Array.Empty<IUiNode>();
                stopped = UiaErrors.Classify(error);
            }

            LatencyTracker.Record("desktop.uia.walk", Stopwatch.GetElapsedTime(walkStart));
            elements.AddRange(numbered);

            walks[windowId] = (numbered, nodes);

            // A walk that stopped before the tree ran out has not seen the whole window, and the model has to
            // be able to tell that from a window that simply has few controls. Otherwise a control that exists
            // goes missing with nothing in the answer to say why.
            if (CutOff(stopped) is { } reason)
            {
                truncated[windowId] = reason;
            }
            else
            {
                truncated.Remove(windowId);
            }
        }

        retained.ExceptWith(walked);
        elements.AddRange(previousElements.Where(element => retained.Contains(element.WindowId)));

        elements = MarkAmbiguous(elements);

        watch.Stop();

        // Stamped after the walk, not before it. Reading the UIA trees of nine windows takes seconds, while the
        // window enumeration is a few milliseconds. A lease stamped before the walk begins its life already
        // spent, and any slow round could expire it before the model acts.
        var now = _clock.GetUtcNow();

        // The generation must be unique per observation: two observations that collide on the same
        // timestamp would make an old lease validate against a new observation.
        var sequence = Interlocked.Increment(ref _observationSequence);
        var obsId = $"obs-{sequence}-{now.UtcDateTime:O}";
        var generation = obsId;

        var entities = windows
            .Select(w => new UiEntity
            {
                EntityId = w.Handle.ToString("x"),
                Generation = generation,
                Role = "window",
                Label = w.Title,
                Value = w.ProcessName,
                IsForeground = w.IsForeground,
                IsMinimized = w.IsMinimized,
                Rect = new PixelRect(w.X, w.Y, w.Width, w.Height),
                Confidence = 1.0,
                ElementsTruncated = truncated.TryGetValue(w.Handle.ToString("x"), out var cutOff),
                ElementsTruncation = truncated.GetValueOrDefault(w.Handle.ToString("x")),
                IdentityDigest = DesktopObservation.Identity(
                    w.Handle.ToString("x"), w.ProcessId, w.ProcessStartTicks, w.ProcessName),
                LayoutDigest = DesktopObservation.Layout(new PixelRect(w.X, w.Y, w.Width, w.Height)),
                ProcessId = w.ProcessId,
                ProcessStartTicks = w.ProcessStartTicks,
                ObservedAtMs = now,
            })
            .ToList();

        // Issue one lease per entity so an action can be gated on it.
        var decision = _ttlPolicy.Compute(scope, entities.Count, payloadBytes, watch.Elapsed.TotalMilliseconds);
        var observation = new DesktopObservation
        {
            ObsId = obsId,
            TargetKey = "desktop",
            Timestamp = now,
            Sources = pages is { Count: > 0 }
                ? walks.Count == 0 ? ["win32.enumwindows", "cdp.dom"] : ["win32.enumwindows", "uia3.com", "cdp.dom"]
                : ["win32.enumwindows", "uia3.com"],
            Entities = entities,
            Elements = elements,
            WalkedWindows = partial ? walked : null,
        };

        foreach (var (id, document) in documents)
        {
            if (retained.Contains(id)) observation.DomDocuments[id] = document;
        }
        if (pages is not null)
        {
            foreach (var (id, controls) in pages)
            {
                if (controls.Page.DocumentId is { } documentId)
                    observation.DomDocuments[id] = (documentId, !controls.Page.Truncated);
            }
        }

        // Publish nodes, leases and their observation together after all page and UIA reads complete.
        lock (_domGate)
        {
            _leases.ObservedRoundTripMs = watch.Elapsed.TotalMilliseconds;
            foreach (var entity in entities) _leases.Issue(entity, obsId, now, decision.TtlMs);
            _leases.EvictExpired(now);
            _walkState = new WalkSnapshot(walks, truncated);
            _lastObservation = observation;
        }
        RecordTelemetry(observation, watch.Elapsed.TotalMilliseconds);
        return observation;
    }

    /// <summary>
    /// One aggregate event per observation: latency, plus a truncation reason when <i>any</i> window was
    /// cut off on nodes or time. Per-window truncation details live on the entities themselves; the
    /// aggregate answers how often the walk budget is losing controls, which is the tuning question.
    /// </summary>
    private void RecordTelemetry(DesktopObservation observation, double latencyMs)
    {
        if (_telemetry is null)
        {
            return;
        }

        var stopReason = observation.Entities
            .Select(entity => entity.ElementsTruncation)
            .Where(reason => reason is WalkStopReason.Visited or WalkStopReason.Time)
            .Select(reason => reason.ToString())
            .FirstOrDefault();

        try
        {
            _telemetry.Record(new DesktopTelemetryEvent(
                _clockLocal.GetUtcNow(),
                "desktop_observe",
                Kind: null,
                Target: observation.Entities.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Ok: true,
                Snapped: null,
                Verify: null,
                MediaWidth: null,
                MediaHeight: null,
                latencyMs,
                stopReason));
        }
        catch (Exception)
        {
            // Telemetry must not fail the observation that fed it.
        }
    }

    /// <summary>
    /// Puts the pointer on the point first, then wheels. A wheel goes to whatever window is under the cursor,
    /// so scrolling without moving would scroll whatever the user's pointer happened to be over.
    /// </summary>
    private InjectionResult ScrollIn(ActionParams parameters)
    {
        var moved = _injector.MovePointer(parameters.X, parameters.Y);
        return moved.Posted ? _injector.Scroll(parameters.ScrollDelta) : moved;
    }

    /// <summary>
    /// Performs one action against <paramref name="entityId"/> using the <b>most recent observation</b>.
    /// <para>
    /// Deliberately does <b>not</b> re-observe: re-observing would mint a fresh lease and make the whole
    /// lease mechanism vacuous for this path. The caller observes, decides, then acts — and the TTL bounds
    /// how long that decision stays actionable. A later <see cref="Observe"/> bumps the generation and
    /// invalidates every lease issued against the previous one.
    /// </para>
    /// Refused actions come back with <see cref="DesktopAction.GuardPassed"/> = false and the rejection
    /// reason — nothing is injected.
    /// </summary>
    public async Task<DesktopAction> ActAsync(
        string entityId,
        ActionKind kind,
        ActionParams parameters,
        CancellationToken ct = default,
        string? expectedObservationId = null,
        DesktopToolPolicy? policy = null,
        bool pageOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(parameters);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var observation = _lastObservation;
        var actionId = $"act-{_clock.GetUtcNow().UtcDateTime:O}";

        if (observation is null)
        {
            return Refused(actionId, "(none)", entityId, kind, parameters, "no_observation");
        }

        var entity = observation.Find(entityId);
        if (entity is null)
        {
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, "entity_not_found");
        }

        if (expectedObservationId is not null && observation.ObsId != expectedObservationId)
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");

        _recentWindowId = entityId;

        var lease = _leases.Peek(entityId);
        var validation = _leases.Validate(lease, observation.ObsId, observation.Entities, _clock.GetUtcNow());
        if (!validation.Ok)
        {
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, validation.Reason.ToString());
        }

        var handle = ParseHandle(entityId);
        if (kind == ActionKind.Media)
        {
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, "媒体动作需要解析 mediaAction 和目标");
        }

        // A hung window would make every RPC or capture in this action wait out its own timeout. The probe
        // answers the same question first, in about two seconds, and names the reason.
        var probe = WindowProbe.Check(handle);
        if (!probe.Ok)
        {
            return Refused(
                actionId,
                observation.ObsId,
                entityId,
                kind,
                parameters,
                probe.Status == WindowProbeStatus.Gone ? "window_gone" : "app_unresponsive");
        }

        // Focus/aim kinds change where the next action goes, not what the window paints, so there is no
        // before-frame to keep and nothing to verify against. Diffing them anyway reports "no change" on actions
        // that never promised a visual effect, which reads as the click having failed.
        var verifiesAfterwards = NeedsVerification(kind);

        // A control that reports its own state (checked, selected, expanded, its value) is verified by asking it,
        // which is exact where a pixel diff over a small control is not, and needs no before-frame at all, so a
        // whole window capture is saved too. Only for the two kinds a pattern carries.
        (IUiNode Node, string State)? watched = null;
        if (verifiesAfterwards
            && kind is ActionKind.LeftClick or ActionKind.TypeText
            && parameters.ElementId is { Length: > 0 } watchedId
            && WalkOf(entityId) is { } walked
            && UiaTree.NodeOf(entityId, watchedId, walked) is { } watchedNode
            && UiaState.Read(watchedNode) is { } watchedState)
        {
            watched = (watchedNode, watchedState);
        }

        var namedDom = parameters.ElementId?.Contains(DomMarker, StringComparison.Ordinal) == true;
        var domTarget = namedDom ? observation.FindElement(parameters.ElementId!) : null;
        if (namedDom && (domTarget is null || domTarget.WindowId != entityId
            || parameters.ElementIdentity is { } digest && digest != domTarget.IdentityDigest))
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
        var directClick = namedDom && kind == ActionKind.LeftClick && parameters.Within is null && parameters.ClickCount == 1;
        var watchInput = namedDom && kind == ActionKind.TypeText;
        var pageKey = pageOnly && kind == ActionKind.KeyPress;
        var before = verifiesAfterwards && watched is null && !directClick && !watchInput && !pageKey
            ? await CaptureWindowAsync(handle, ct).ConfigureAwait(false)
            : CaptureResult.Failed("skipped", watched is null ? "aim-only kind does not need a before-frame" : "verified by control state");

        // A control the model named is acted on through UI Automation when the control supports a pattern for
        // it: that reaches the control itself, needs no foreground window, and does not depend on its screen
        // position being unchanged since the observation. Everything else — and every control with no
        // suitable pattern — goes through injected input, which is what a person at the keyboard would do.
        //
        // A page's own control comes first, because a Chromium window's controls are not UI Automation
        // controls at all: there, "the control" is a DOM node and the way to press it is to press that node.
        var mode = _inputMode();
        var background = mode != InputMode.Foreground;
        var method = "sendinput";
        if (!TargetStillMatches()) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");

        // Typing into a page's own field starts with that field holding the focus: the page's debug protocol
        // inserts text wherever the focus is, and the field the model named is not necessarily it.
        var dispatchStart = Stopwatch.GetTimestamp();
        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        UiaInvocation? dom = null;
        if (domTarget is not null && kind is ActionKind.TypeText or ActionKind.KeyPress)
        {
            if (_cdp is null || _cdpPorts?.PortOf(entity.ProcessId) is not { } port)
                return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
            dom = await _cdp.InputOnElementAsync(port, entity.Label, domTarget,
                kind, parameters, ct).ConfigureAwait(false);
            if (dom is null) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
        }
        else if (directClick || namedDom && kind is ActionKind.Focus or ActionKind.ScrollIntoView)
        {
            dom = await TryActDomAsync(handle, entityId, parameters.ElementId!, kind, ct).ConfigureAwait(false);
            if (dom is null) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
        }
        InjectionResult? injection = null;
        if (dom is not null)
        {
            injection = FromInvocation(dom);
            method = kind is ActionKind.TypeText or ActionKind.KeyPress ? "cdp.input" : "cdp.dom";
        }
        else if (pageKey)
        {
            if (!TargetStillMatches()) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
            injection = await CdpInputAsync(kind, handle, entity, parameters, ct).ConfigureAwait(false);
            if (injection is null) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
            method = "cdp.input";
        }
        else if (!namedDom)
        {
            injection = TryElementPattern();
            if (injection is not null) method = "uia";
        }

        // The pattern layer refused because the index no longer names the observed control. A coordinate
        // fallback would click whatever moved into that place, which is the wrong action.
        if (injection?.Detail.StartsWith("uia.stale", StringComparison.Ordinal) == true
            || injection?.Detail.StartsWith("cdp.stale", StringComparison.Ordinal) == true)
        {
            return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
        }

        var raised = false;

        // The channels that leave the user's screen alone, before the one that takes it over. Null means none
        // applies and the foreground path below is what is left; a refusal means the mode forbids that path.
        if (injection is null && background)
        {
            if (!TargetStillMatches()) return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
            var (carried, refusal) = await RouteInBackgroundAsync(mode, kind, handle, entity, parameters, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return Refused(actionId, observation.ObsId, entityId, kind, parameters, refusal);
            }

            injection = carried;
            if (carried is not null) method = carried.Detail.StartsWith("cdp.", StringComparison.Ordinal) ? "cdp.input" : "win32.restore";
        }

        if (injection is null)
        {
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            if (Mode != mode || !TargetStillMatches())
                return Refused(actionId, observation.ObsId, entityId, kind, parameters, "stale_element");
            // UIPI first, before anything touches the user's window order: an elevated target swallows this
            // process's SendInput silently, so focusing and raising it would move the user's foreground for an
            // action that was never going to land. A UI Automation pattern, the path above, crosses integrity
            // levels fine and so is not gated; this gates the one channel that would be swallowed, not reaching
            // the window at all.
            if (DeliversInput(kind) && _integrity(handle) is { } uiPiDenied)
            {
                return Refused(actionId, observation.ObsId, entityId, kind, parameters, uiPiDenied);
            }

            if (kind is (ActionKind.KeyPress or ActionKind.TypeText) && !_isForeground(handle))
            {
                return Refused(actionId, observation.ObsId, entityId, kind, parameters, "目标窗口当前没有前台焦点");
            }

            // Before injecting: the point has to be somewhere the target can receive it. Injected input is
            // delivered by the OS to whatever window is under the point, and a point inside the target's
            // rectangle can still be covered by another application's window; the click then lands there and
            // the target's frame does not change, which reads as "the button did nothing".
            if (Occlusion(kind, parameters, handle, _hitTest) is { } covered)
            {
                // Raise instead of refusing: the action was decided on this window, and raising it is a means to
                // that end rather than a different action, so one approval and one round trip replace three. The
                // result says so, because the user's foreground window changes.
                if (TryRaise(kind, parameters, handle, covered) is { } failed)
                {
                    return Refused(actionId, observation.ObsId, entityId, kind, parameters, failed);
                }

                raised = true;
            }

            injection = Inject(kind, handle, parameters);
            if (kind == ActionKind.Focus) method = "win32.focus";
        }

        LatencyTracker.Record("desktop.act.dispatch", Stopwatch.GetElapsedTime(dispatchStart));
        var verifyStart = Stopwatch.GetTimestamp();
        VerifyResult? verify;
        if (!verifiesAfterwards)
        {
            verify = null;
        }
        else if (pageKey)
        {
            verify = VerifyResult.Indeterminate("页面按键的效果由后续 Wait 步骤确认", 0, "cdp.input");
        }
        else if (directClick || watchInput)
        {
            var changed = dom?.StateChanged == true;
            var elapsed = Stopwatch.GetElapsedTime(verifyStart).TotalMilliseconds;
            verify = changed ? new VerifyResult(VerifyDecision.AnyChange, 0, "dom.state", null, elapsed)
                : VerifyResult.Indeterminate("页面控件未报告可确认的状态变化", elapsed, "dom.state");
        }
        else if (watched is { } control)
        {
            verify = await VerifyByStateAsync(control.Node, control.State, injection, ct).ConfigureAwait(false);
        }
        else
        {
            verify = await VerifyAsync(handle, injection, parameters, before, observation, ct).ConfigureAwait(false);
        }

        LatencyTracker.Record("desktop.act.verify", Stopwatch.GetElapsedTime(verifyStart));
        watch.Stop();
        lock (_latencyGate)
        {
            _actionLatenciesMs[_latencyNext] = watch.Elapsed.TotalMilliseconds;
            _latencyNext = (_latencyNext + 1) % LatencySamples;
            _latencyCount = Math.Min(_latencyCount + 1, LatencySamples);
        }
        LatencyTracker.Record("desktop_act", watch.Elapsed);

        return new DesktopAction
        {
            ActionId = actionId,
            ObsId = observation.ObsId,
            EntityId = entityId,
            Kind = kind,
            ParamsJson = parameters.Describe(),
            LeaseExpiresAt = lease!.ExpiresAt,
            GuardPassed = true,
            Raised = raised,
            Injection = injection,
            PostVerify = verify,
            Method = method,
        };

        InjectionResult? TryElementPattern() =>
            mode == InputMode.Background && kind == ActionKind.Focus && !_isForeground(handle)
                ? null // UIA SetFocus may activate the native window.
                : ElementPattern(handle, entityId, kind, parameters, WalkOf(entityId), background, ct);

        bool TargetStillMatches() => expectedObservationId is null
            || (ReferenceEquals(_lastObservation, observation)
                && WindowEnumerator.ApplicationProcessId(handle) == (uint)entity.ProcessId
                && WindowEnumerator.TryGetProcessStartTicks((uint)entity.ProcessId) == entity.ProcessStartTicks
                && policy?.Allows(WindowEnumerator.GetTitle(handle)) != false);
    }

    /// <summary>
    /// Judges the action against the part of the window it could plausibly have changed.
    /// <para>
    /// A control the model named is judged by <i>that control's rectangle</i>, not the window's. The decision
    /// is a fraction of the judged area, so a whole-window target makes a small control's change fall under the
    /// threshold: a small button's repaint is a tiny fraction of a large window, and the click that worked comes
    /// back as no change.
    /// </para>
    /// <para>
    /// Two cases fall back to the whole frame, deliberately. A UI Automation pattern is not local: invoking a
    /// menu button opens a menu anywhere in the window, and judging only the button would report the menu as
    /// "no change". And a keystroke or a typed string has no rectangle of its own at all: what it changed is
    /// wherever the text landed, which is the window.
    /// </para>
    /// </summary>
    private Task<VerifyResult> VerifyAsync(
        nint handle,
        InjectionResult injection,
        ActionParams parameters,
        CaptureResult before,
        DesktopObservation observation,
        CancellationToken ct)
    {
        // The frame's own rectangle, in frame coordinates: the verifier compares frames, whose origin is the
        // window's top-left, and a screen rectangle there would intersect a different coordinate space.
        var whole = new PixelRect(0, 0, before.Width, before.Height);

        var viaPattern = injection.Detail.StartsWith("uia.", StringComparison.Ordinal);

        var region = viaPattern || parameters.ElementId is not { Length: > 0 } elementId
            ? null
            : observation.FindElement(elementId)?.Rect;

        var options = CaptureOptions;
        return region is { } named && !named.IsEmpty
            ? _verifier.VerifyScreenRegionAsync(handle, named, before, ct, windowCapture: options)
            : _verifier.VerifyAsync(handle, whole, before, ct, options);
    }

    /// <summary>
    /// Verifies by the control's own state. Changed is a fact, not a guess; unchanged is also a fact. If the click
    /// did not go through a pattern at all there is no before-frame to fall back on, which is reported plainly
    /// rather than read as "nothing happened".
    /// </summary>
    internal static async Task<VerifyResult> VerifyByStateAsync(
        IUiNode node,
        string before,
        InjectionResult injection,
        CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();

        if (!injection.Detail.StartsWith("uia.", StringComparison.Ordinal))
        {
            return VerifyResult.Indeterminate(
                "动作没有走控件模式，而这个控件靠状态校验、没有动作前画面可比：请再 desktop_observe 看控件状态",
                watch.Elapsed.TotalMilliseconds,
                "uia.state");
        }

        var (changed, after) = await UiaState
            .WaitForChangeAsync(() => UiaState.Read(node), before, attempts: 5, TimeSpan.FromMilliseconds(80), ct)
            .ConfigureAwait(false);

        watch.Stop();
        return changed
            ? new VerifyResult(VerifyDecision.AnyChange, 1.0, "uia.state", $"控件状态 {before} → {after}", watch.Elapsed.TotalMilliseconds)
            : after is null
                ? VerifyResult.Indeterminate("控件已不在或读不到状态", watch.Elapsed.TotalMilliseconds, "uia.state")
                : new VerifyResult(VerifyDecision.NoChange, 0, "uia.state", $"控件状态没有变化：{before}", watch.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// The last walk of one window, when this process has one, so a pattern call can use it instead of walking
    /// the same tree again. Null when the window was never walked here, and then the act walks it.
    /// </summary>
    private (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes)? WalkOf(
        string entityId) => _walkState.Walks.TryGetValue(entityId, out var walk) ? walk : null;

    /// <summary>
    /// Adds the page's own controls to a window that UI Automation cannot see into.
    /// <para>
    /// Separate from <see cref="Observe"/> because reading a page is a network round trip and the observation
    /// is a synchronous walk over local windows. The two are also different sources: a Chromium window has one
    /// control as far as UI Automation is concerned (the webview's document surface) and dozens as far as its
    /// DOM is concerned, and both are wanted.
    /// </para>
    /// <para>
    /// Never throws and never fails the observation. A browser that is not there, a port that never opened, a
    /// page that navigated mid-read: all of them mean "this window has no DOM elements", which leaves the
    /// window on the coordinate path.
    /// </para>
    /// </summary>
    /// <param name="entityId">One window, or null for every window with a debug port.</param>
    /// <returns>How many elements were added; zero means nothing changed.</returns>
    public async Task<int> AddDomElementsAsync(
        string? entityId = null,
        CancellationToken ct = default,
        IReadOnlySet<string>? onlyWindows = null,
        bool includeShortcuts = false)
    {
        // The observation this call was asked about, held for the whole call. Re-reading the field after each await
        // would let a newer observation (another tool call is allowed to observe meanwhile) receive this one's controls.
        var observation = _lastObservation;
        if (_cdp is null || _cdpPorts is null || observation is null)
        {
            return 0;
        }

        var added = 0;
        var claimed = new HashSet<int>();

        foreach (var entity in observation.Entities)
        {
            if (entityId is not null && !string.Equals(entityId, entity.EntityId, StringComparison.Ordinal))
            {
                continue;
            }

            if (onlyWindows is not null && !onlyWindows.Contains(entity.EntityId))
            {
                continue;
            }

            // One window per process. A browser's two tabs are two windows sharing one debug port, and the page
            // on it is whichever one answered, so a second window of the same process would be handed a copy of
            // the first one's controls at the first one's screen coordinates. That looks like a working answer
            // and it clicks the wrong window.
            if (!claimed.Add(entity.ProcessId))
            {
                continue;
            }

            var controls = await ReadPageAsync(entity.EntityId, entity.ProcessId, entity.Value, entity.Label, includeShortcuts, ct)
                .ConfigureAwait(false);
            if (controls is null) continue;
            var (page, elements) = controls;

            // Only this window's own DOM elements are replaced: a fresh UI Automation walk already cleared
            // them, and adding again has to leave exactly one copy rather than accumulate.
            // Read-modify-write under a lock: two page reads finishing together would each start from the same
            // list and one of them would lose its controls. And only while this is still the current observation:
            // one that has been replaced is somebody else's past, and adding to it is wasted at best.
            lock (_domGate)
            {
                if (!ReferenceEquals(_lastObservation, observation))
                {
                    break;
                }

                observation.Elements = MarkAmbiguous(
                    observation.Elements
                        .Where(existing => !IsDomElementOf(existing, entity.EntityId))
                        .Concat(elements)
                        .ToList());
                if (page.DocumentId is { } documentId)
                {
                    observation.DomDocuments[entity.EntityId] = (documentId, !page.Truncated);
                }
                else
                {
                    observation.DomDocuments.Remove(entity.EntityId);
                }
            }

            added += elements.Count;
        }

        return added;
    }

    /// <summary>Whether an element came from a page's DOM rather than from UI Automation.</summary>
    internal static bool IsDomElementOf(UiElement element, string windowId) =>
        string.Equals(element.WindowId, windowId, StringComparison.Ordinal)
        && element.ElementId.Contains(DomMarker, StringComparison.Ordinal);

    private bool HasCompleteDomRead(DesktopObservation observation, string windowId, string documentId) =>
        HasDomRead(observation, windowId, documentId, requireComplete: true);

    private bool HasDomRead(DesktopObservation observation, string windowId, string documentId, bool requireComplete = false)
    {
        lock (_domGate)
        {
            return observation.DomDocuments.TryGetValue(windowId, out var observed)
                && observed.Id == documentId && (!requireComplete || observed.Complete);
        }
    }

    /// <summary>
    /// Marks every control whose identity is shared with another control in the same window. Identity is name,
    /// role and whatever stable key the provider offered; two identical "删除" buttons with no runtime id or
    /// automation id are the case where an element id cannot say which one the model meant. Marking both is
    /// honest; acting on either would be a guess between two destructive controls.
    /// </summary>
    internal static List<UiElement> MarkAmbiguous(IReadOnlyList<UiElement> elements)
    {
        var counts = new Dictionary<(string WindowId, string Digest), int>();
        foreach (var element in elements)
        {
            var key = (element.WindowId, element.IdentityDigest);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return elements
            .Select(element => counts[(element.WindowId, element.IdentityDigest)] > 1
                ? element with { Ambiguous = true }
                : element)
            .ToList();
    }

    /// <summary>The part of a DOM element's id that is the page-side handle.</summary>
    private const string DomMarker = "#cdp:";

    /// <summary>
    /// Acts on one of a page's own controls. Null when this is not one: the caller then tries the UI Automation
    /// path, which is also the path that decides whether the control is reachable at all.
    /// </summary>
    public async Task<UiaInvocation?> TryActDomAsync(
        nint handle,
        string entityId,
        string elementId,
        ActionKind kind,
        CancellationToken ct)
    {
        if (_cdp is null || _cdpPorts is null || elementId is not { Length: > 0 })
        {
            return null;
        }

        // The marker is part of the id: {windowId}#cdp:{marker}. Parsed here rather than by the UI Automation
        // side, which must not learn what a browser element is.
        var marker = elementId.IndexOf("#cdp:", StringComparison.Ordinal);
        if (marker < 0 || elementId.Length == marker + DomMarker.Length)
        {
            return null;
        }

        if (kind is not (ActionKind.LeftClick or ActionKind.Focus or ActionKind.ScrollIntoView))
        {
            return null;
        }

        var observation = _lastObservation;
        var entity = observation?.Find(entityId);
        if (entity is null || observation?.FindElement(elementId) is not { } expected || expected.WindowId != entityId)
        {
            return null;
        }

        var port = _cdpPorts.PortOf(entity.ProcessId);
        if (port is not { } debugPort)
        {
            return null;
        }

        return await _cdp.ActAsync(debugPort, elementId[(marker + DomMarker.Length)..], entity.Label, ct,
            focusOnly: kind == ActionKind.Focus, expected: expected,
            scrollOnly: kind == ActionKind.ScrollIntoView).ConfigureAwait(false);
    }

    /// <summary>Acts on a named control through its UI Automation pattern, or null when that does not apply: the
    /// action names no control, or the control has no pattern that means what was asked. A pattern that was tried
    /// and failed is reported as a failure rather than retried as a blind coordinate click, because a control that
    /// refused to be invoked will not accept a click at its centre either.
    /// </summary>
    private static InjectionResult? ElementPattern(
        nint handle,
        string entityId,
        ActionKind kind,
        ActionParams parameters,
        (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes)? known,
        bool background = false,
        CancellationToken ct = default)
    {
        if (parameters.ElementId is not { Length: > 0 } elementId)
        {
            return null;
        }

        var invocation = UiaTree.TryAct(
            handle, entityId, elementId, kind, known, parameters, background, parameters.ElementIdentity, ct);

        return invocation is null
            ? null
            : FromInvocation(invocation);
    }

    private static InjectionResult FromInvocation(UiaInvocation invocation) =>
        new(invocation.Ok, 0, $"{invocation.Method}：{invocation.Detail}") { Evidence = invocation.Evidence };

    /// <summary>
    /// Whether an action on this window can be delivered without the window being in front.
    /// <para>
    /// The tool layer asks before it applies its foreground rule for keys and text: a key sent while another
    /// window is in front goes to that other window, which is why the rule exists. A page reached through its
    /// debug port is addressed directly, so the rule has nothing to protect there. In
    /// <see cref="InputMode.Background"/> every action is answered here, carried or refused with a reason, so the
    /// foreground rule is moot rather than something to satisfy.
    /// </para>
    /// </summary>
    public bool DeliversInBackground(string entityId) => _inputMode() switch
    {
        InputMode.Background => true,
        InputMode.Auto => HasPage(_lastObservation?.Find(entityId)),
        _ => false,
    };

    /// <summary>Whether the window's process opened a debug port this agent can talk to.</summary>
    internal bool HasPage(UiEntity? entity) =>
        entity is not null && _cdp is not null && _cdpPorts?.PortOf(entity.ProcessId) is not null;

    /// <summary>
    /// Carries an action by a channel that leaves the user's screen alone, or says why none can.
    /// </summary>
    /// <returns>
    /// The result when a channel carried it; both null when none applies and the foreground path should run; a
    /// refusal when none applies and the mode forbids the foreground path.
    /// </returns>
    private async Task<(InjectionResult? Injection, string? Refusal)> RouteInBackgroundAsync(
        InputMode mode,
        ActionKind kind,
        nint handle,
        UiEntity entity,
        ActionParams parameters,
        CancellationToken ct)
    {
        var hasPage = HasPage(entity);

        switch (BackgroundRoute.Decide(mode, kind, hasPage))
        {
            case Route.RestoreOnly:
                return (_injector.FocusInBackground(handle), null);

            case Route.Refuse:
                return (null, BackgroundRoute.Refusal(kind, entity.Label));

            case Route.Cdp:
                var carried = await CdpInputAsync(kind, handle, entity, parameters, ct).ConfigureAwait(false);
                if (carried is not null)
                {
                    return (carried, null);
                }

                // The page stopped answering (it navigated, or the app closed its port). Auto falls back to the
                // foreground; Background has nothing else it is allowed to try.
                return mode == InputMode.Background
                    ? (null, $"后台模式：'{entity.Label}' 的页面调试端口没有应答（页面刚跳转，或程序关掉了端口）：重新 desktop_observe 看它还在不在，"
                        + "必要时关掉后用 desktop_launch 重新启动")
                    : (null, null);

            default:
                return (null, null);
        }
    }

    /// <summary>
    /// An action delivered to the page itself. Null when the page cannot be reached, so the caller can tell a
    /// channel that is down from a page that answered no.
    /// </summary>
    private async Task<InjectionResult?> CdpInputAsync(
        ActionKind kind,
        nint handle,
        UiEntity entity,
        ActionParams parameters,
        CancellationToken ct)
    {
        if (_cdp is null || _cdpPorts?.PortOf(entity.ProcessId) is not { } port)
        {
            return null;
        }

        var title = entity.Label;
        UiaInvocation? done;

        switch (kind)
        {
            case ActionKind.Focus:
                // A minimized window is restored first (without being activated); the page is then told to
                // behave as the focused one, which is what lets key input reach it from the background.
                var restored = NativeMethods.IsIconic(handle) ? _injector.FocusInBackground(handle) : null;
                if (restored is { Posted: false })
                {
                    return restored;
                }

                done = await _cdp.FocusAsync(port, title, ct).ConfigureAwait(false);
                break;

            case ActionKind.KeyPress:
                done = await _cdp.PressKeyAsync(port, title, parameters.VirtualKey, parameters.Modifiers, ct).ConfigureAwait(false);
                break;

            case ActionKind.TypeText:
                done = await _cdp.TypeAsync(port, title, parameters.Text ?? string.Empty, ct).ConfigureAwait(false);
                break;

            case ActionKind.MovePointer or ActionKind.LeftClick or ActionKind.RightClick or ActionKind.DoubleClick
                or ActionKind.Scroll or ActionKind.Drag:
                var viewport = await _cdp.ViewportAsync(port, title, ct).ConfigureAwait(false);
                if (viewport is null)
                {
                    return null;
                }

                var placed = PageCoordinates(handle, parameters, kind == ActionKind.Drag, viewport, out var failure);
                if (placed is not { } points)
                {
                    return failure;
                }

                done = kind switch
                {
                    ActionKind.MovePointer => await _cdp.MoveAsync(port, title, points.From.X, points.From.Y, ct).ConfigureAwait(false),
                    ActionKind.Scroll => await _cdp.WheelAsync(port, title, points.From.X, points.From.Y, parameters.ScrollDelta, ct).ConfigureAwait(false),
                    ActionKind.Drag => await _cdp.DragAsync(port, title, points.From.X, points.From.Y, points.To.X, points.To.Y, ct).ConfigureAwait(false),
                    _ => await _cdp.ClickAsync(
                        port,
                        title,
                        points.From.X,
                        points.From.Y,
                        right: kind == ActionKind.RightClick,
                        count: kind == ActionKind.DoubleClick || parameters.ClickCount == 2 ? 2 : 1,
                        ct).ConfigureAwait(false),
                };
                break;

            default:
                return null;
        }

        return done is null ? null : FromInvocation(done);
    }

    /// <summary>
    /// The action's screen points as page CSS pixels, or the reason they cannot be.
    /// <para>
    /// A refusal here is an <see cref="InjectionResult"/> with <c>Ok = false</c>, not a null: the channel is up,
    /// and what it was asked is something it cannot do safely. Guessing an origin is a click on the neighbouring
    /// control with every step reporting success, so a geometry that does not fit is refused outright.
    /// </para>
    /// </summary>
    private ((double X, double Y) From, (double X, double Y) To)? PageCoordinates(
        nint handle,
        ActionParams parameters,
        bool needsEnd,
        CdpDomSource.CdpViewport viewport,
        out InjectionResult? failure)
    {
        failure = null;

        if (_clientRect(handle) is not { } client)
        {
            failure = new InjectionResult(false, 0, "cdp.coordinates：读不到窗口的客户区，没法把屏幕坐标换算成页面坐标");
            return null;
        }

        if (CdpInput.ViewportOrigin(client, viewport.InnerWidth, viewport.InnerHeight, viewport.DevicePixelRatio) is not { } origin)
        {
            failure = new InjectionResult(
                false,
                0,
                $"cdp.coordinates：页面视口（{viewport.InnerWidth:0}×{viewport.InnerHeight:0} CSS 像素，缩放 {viewport.DevicePixelRatio:0.##}）"
                + $"和窗口客户区（{client.Width}×{client.Height}）对不上，没法确定页面从屏幕哪里开始——"
                + "不猜，免得点到旁边的控件。点名控件（elementId）不依赖这个换算");
            return null;
        }

        var from = CdpInput.ToViewport(parameters.X, parameters.Y, origin, viewport.InnerWidth, viewport.InnerHeight, viewport.DevicePixelRatio);
        var to = needsEnd
            ? CdpInput.ToViewport(parameters.ToX, parameters.ToY, origin, viewport.InnerWidth, viewport.InnerHeight, viewport.DevicePixelRatio)
            : from;

        if (from is null || to is null)
        {
            failure = new InjectionResult(
                false,
                0,
                $"cdp.coordinates：({parameters.X},{parameters.Y}) 不在页面内容上（在窗口边框、标题栏，或浏览器的标签栏/地址栏上）："
                + "页面调试协议只能操作页面里的东西");
            return null;
        }

        return (from.Value, to.Value);
    }

    /// <summary>
    /// Whether a positional action would land somewhere other than the window it names.
    /// <para>
    /// Pointer input is global: the OS delivers it to whatever top-level window is under the point, and
    /// nothing in the call says which window was meant. So a point can be inside the target's rectangle and
    /// still be covered by another application's window — the agent's own UI is the usual cover, because
    /// that is what the user is looking at — in which case the click is delivered there, the target never
    /// sees it, and the injection still reports success. Refusing, and naming what is in the way, is what
    /// turns that silence into something the model can act on: focus the target first, which raises it over
    /// the cover.
    /// </para>
    /// A window the target owns is not a cover: menus, popups and dialogs of the application answer their
    /// owner, and a click on one is what a person's click would do. The point of the check is to stop a click
    /// from silently landing on a window the model did not name — including another window of the same
    /// program, which is a different window however it was launched.
    /// </summary>
    /// <param name="at">The top-level window at a point — injected so the rule can be exercised without a
    /// desktop.</param>
    public static string? Occlusion(
        ActionKind kind,
        ActionParams parameters,
        nint handle,
        Func<int, int, PointTarget> at)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(at);

        foreach (var (x, y) in DeliveryPoints(kind, parameters))
        {
            var landed = at(x, y);

            if (landed.Handle == handle || landed.RootOwner == handle)
            {
                continue;
            }

            var who = landed.Handle == 0
                ? "这个点上没有窗口"
                : $"这个点上是 '{landed.Title}'（进程 {landed.ProcessId}）";

            return $"({x},{y}) {who}，不是目标窗口：点会落在它上面，目标收不到。"
                + "先 desktop_act focus 目标窗口把它带到前台，再点；或把挡住的窗口挪开。";
        }

        return null;
    }

    /// <summary>
    /// Whether every point a positional action delivers to is inside the rectangle. Re-checked after a window
    /// is raised, because focusing can restore or move it — and a coordinate that no longer lands on the
    /// target is worse than a refusal.
    /// </summary>
    public static bool PointsInside(ActionKind kind, ActionParams parameters, PixelRect rect)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return DeliveryPoints(kind, parameters).All(point => rect.Contains(point.X, point.Y));
    }

    /// <summary>
    /// The points an action delivers to. Only the kinds that deliver to a coordinate are listed:
    /// <c>MovePointer</c>'s whole contract is "put the pointer there", which no window can swallow, and
    /// <c>Focus</c> carries no point at all.
    /// </summary>
    private static IReadOnlyList<(int X, int Y)> DeliveryPoints(ActionKind kind, ActionParams parameters) => kind switch
    {
        ActionKind.LeftClick or ActionKind.RightClick or ActionKind.Scroll or ActionKind.DoubleClick =>
            new[] { (parameters.X, parameters.Y) },
        ActionKind.Drag =>
            new[] { (parameters.X, parameters.Y), (parameters.ToX, parameters.ToY) },
        _ => Array.Empty<(int X, int Y)>(),
    };

    /// <summary>
    /// Brings the target over whatever covers the point, or explains why that did not work.
    /// <para>
    /// Focus is not only about the keyboard: a window can be the active one and still be covered, and then the
    /// click lands on the cover. Raising it is the move the refusal would otherwise ask the model to make, done
    /// in the same action because the action was already decided on this window. It is not silent — the result says
    /// the window was raised — and it is bounded: a window that moved while being raised (a restore) makes
    /// the coordinates stale, and then the action is refused rather than aimed at a rectangle that no longer
    /// holds the point.
    /// </para>
    /// </summary>
    /// <returns>Null when the point is now reachable, or the reason it is not.</returns>
    private string? TryRaise(ActionKind kind, ActionParams parameters, nint handle, string covered)
    {
        var focused = _injector.Focus(handle);
        if (!focused.Posted)
        {
            return $"{covered}（尝试把它带到前台失败：{focused.Detail}）";
        }

        var bounds = WindowEnumerator.GetBounds(handle);
        if (!PointsInside(kind, parameters, new PixelRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height)))
        {
            return "窗口在带到前台时移动或还原了，之前的坐标可能已经过期：重新 desktop_observe 再决定";
        }

        return Occlusion(kind, parameters, handle, _hitTest) is { } remaining
            ? $"{remaining}（已把它带到前台，仍然被挡住：把挡住的窗口挪开）"
            : null;
    }

    /// <summary>
    /// Whether an action travels through <c>SendInput</c>, and is therefore subject to UIPI. A UI Automation
    /// pattern is not: it is a per-process RPC to the control itself, which is part of why it is the one way
    /// to reach a control this process is too low to click.
    /// </summary>
    internal static bool DeliversInput(ActionKind kind) => kind switch
    {
        // Focus does not inject: it is a window-manager call (SetForegroundWindow), and activating an
        // elevated window is exactly what a person's alt-tab does. Everything else here ends in an input
        // event, and an input event sent toward a higher-integrity window is dropped by the OS.
        ActionKind.Focus => false,
        ActionKind.ScrollIntoView => false,
        _ => true,
    };

    /// <summary>
    /// Whether the action's effect is measurable in pixels, so a before-frame is worth keeping. The aim-only
    /// kinds change where the next action goes — the pointer's position, the focused control, a control
    /// scrolled to the edge — and any repaint that follows belongs to the next action, not this one.
    /// Verifying them anyway reported "no change" as a verdict on an effect that was never the claim, and a
    /// real session then treated that verdict as its click having failed.
    /// </summary>
    internal static bool NeedsVerification(ActionKind kind) => kind
        is not (ActionKind.Focus or ActionKind.MovePointer or ActionKind.ScrollIntoView);

    /// <summary>Injected input — the path used for everything a pattern cannot express.</summary>
    private InjectionResult Inject(ActionKind kind, nint handle, ActionParams parameters) => kind switch
    {
        ActionKind.Focus => _injector.Focus(handle),
        ActionKind.MovePointer => _injector.MovePointer(parameters.X, parameters.Y),
        ActionKind.LeftClick => parameters.ClickCount == 2
            ? _injector.DoubleClick(parameters.X, parameters.Y)
            : _injector.LeftClick(parameters.X, parameters.Y),
        ActionKind.DoubleClick => _injector.DoubleClick(parameters.X, parameters.Y),
        ActionKind.RightClick => _injector.RightClick(parameters.X, parameters.Y),
        ActionKind.KeyPress => _injector.KeyPress(parameters.VirtualKey, parameters.Modifiers),
        ActionKind.TypeText => _injector.TypeText(parameters.Text ?? string.Empty),
        ActionKind.Scroll => ScrollIn(parameters),
        ActionKind.Drag => _injector.Drag(parameters.X, parameters.Y, parameters.ToX, parameters.ToY),
        _ => new InjectionResult(
            false,
            0,
            $"{kind} cannot be performed as injected input here"
            + (kind == ActionKind.ScrollIntoView
                ? "：这个控件没有 ScrollItem/ScrollPattern（可能它并不在一个可滚动容器里）"
                : string.Empty)),
    };

    /// <summary>Action latency statistics. Latency must be measured, never assumed.</summary>
    public DesktopLatency Latency()
    {
        List<double> sorted;
        lock (_latencyGate)
        {
            if (_latencyCount == 0)
            {
                return new DesktopLatency(0, 0, 0);
            }

            sorted = _actionLatenciesMs.Take(_latencyCount).OrderBy(v => v).ToList();
        }

        return new DesktopLatency(
            sorted[sorted.Count / 2],
            sorted[(int)Math.Ceiling(sorted.Count * 0.99) - 1],
            sorted[^1]);
    }

    public void Dispose()
    {
        SuccessfulMediaMethods.Dispose();
    }

    /// <summary>
    /// One picture event, from either screenshot tool shape (explicit or zoom). The tuning question it
    /// feeds is "how much of the token budget goes to pictures", and the zoom flag separates the cheap
    /// whole-window picture from the deliberate second-stage crop.
    /// </summary>
    public void RecordToolPicture(string tool, string? target, int width, int height, bool zoom)
    {
        if (_telemetry is null)
        {
            return;
        }

        try
        {
            _telemetry.Record(new Telemetry.DesktopTelemetryEvent(
                _clockLocal.GetUtcNow(),
                tool,
                zoom ? "zoom" : null,
                target,
                Ok: true,
                Snapped: null,
                Verify: null,
                width,
                height,
                LatencyMs: 0,
                StopReason: null));
        }
        catch (Exception)
        {
            // Telemetry must not fail the capture that fed it.
        }
    }

    private DesktopAction Refused(
        string actionId,
        string obsId,
        string entityId,
        ActionKind kind,
        ActionParams parameters,
        string reason) => new()
        {
            ActionId = actionId,
            ObsId = obsId,
            EntityId = entityId,
            Kind = kind,
            ParamsJson = parameters.Describe(),
            LeaseExpiresAt = default,
            GuardPassed = false,
            GuardReason = reason,
        };

    private static nint ParseHandle(string entityId) =>
        nint.Parse(entityId, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
}
