using Partner.Desktop.Input;
using Partner.Desktop.Interop;
using Partner.Desktop.Perception;
using Partner.Desktop.Tools;
using Partner.Desktop.Windows;

namespace Partner.Desktop;

public sealed partial class DesktopAutomation
{
    private readonly IReadOnlyList<IMediaKeyboardDevice> _mediaKeyboards;
    internal SuccessfulMethods SuccessfulMediaMethods { get; } = new();
    internal Func<MediaApplication, CancellationToken, Task<MediaSessionLookup>> FindMediaSession { get; init; } = MediaSessions.FindAsync;

    internal async Task<DesktopAction> ActOnMediaAsync(
        UiEntity target, string obsId, MediaAction goal, UiElement? control,
        DesktopToolPolicy policy, Func<string, CancellationToken, Task<bool>> authorizeShortcut, CancellationToken ct)
    {
        var handle = ParseHandle(target.EntityId);
        var identity = WindowEnumerator.IdentityOf(handle);
        var actionId = $"act-{_clock.GetUtcNow().UtcDateTime:O}";
        var lease = _leases.Peek(target.EntityId);
        var parameters = new ActionParams { ElementId = control?.ElementId, ElementIdentity = control?.IdentityDigest };
        if (identity is null || _lastObservation is not { } current || current.ObsId != obsId || !HasLease(current))
            return Fail("stale_element");

        if (!SameTarget()) return Fail("window_gone");
        if (control is not null && (control.WindowId != target.EntityId || !IsMediaControl(control, goal)))
            return Fail("指定控件与媒体动作不匹配");

        var port = _cdp is null ? null : _cdpPorts?.PortOf(target.ProcessId);
        var browser = port is not null;
        var app = MediaApplication.Of(target.ProcessId);
        var context = WindowEnumerator.GetClass(handle);
        var mode = Mode;
        var probe = WindowProbe.Check(handle);
        if (!probe.Ok) return Fail(probe.Status == WindowProbeStatus.Gone ? "window_gone" : "app_unresponsive");

        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
        discovery.CancelAfter(TimeSpan.FromSeconds(2));
        IMediaSession? session = null;
        CdpMediaObservation? page = null;
        var state = new MediaState(PlaybackState.Unknown, null);
        if (port is { } debugPort)
        {
            var read = await _cdp!.MediaStateAsync(debugPort, target.Label, discovery.Token).ConfigureAwait(false);
            if (read is { } observed)
            {
                page = new CdpMediaObservation(_cdp, debugPort, target.Label, observed.DocumentId);
                state = observed.State;
                context += "|media|" + observed.Origin;
            }
        }
        else if (app is not null && !IsBrowserProcess(target.Value))
        {
            try
            {
                var matches = await FindMediaSession(app, discovery.Token).ConfigureAwait(false);
                if (matches.Ambiguous) return Fail("ambiguous_media_session");
                session = matches.Session;
                if (session is not null) state = await session.ReadAsync(goal, discovery.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (MediaReadFailed(error, ct)) { session = null; }
        }

        if (!SameTarget()) return Fail("stale_element");
        var explicitBrowserUia = browser && control is not null && !IsDomElementOf(control, target.EntityId);
        if (explicitBrowserUia && page is not null && (!HasDomRead(current, target.EntityId, page.DocumentId)
            || !string.Equals(WindowEnumerator.GetTitle(handle), target.Label, StringComparison.Ordinal)))
            return Fail("stale_element");
        if (state.Satisfies(goal)) return Complete(null, Satisfied(), null, alreadySatisfied: true);
        _recentWindowId = target.EntityId;
        var key = (!browser || page is not null) && app?.CacheIdentity is { } stableApp
            ? MethodKey.Create(stableApp.ToUpperInvariant(), goal, context) : null;
        var cached = key is { } cacheKey ? SuccessfulMediaMethods.Get(cacheKey, _clock.GetUtcNow()) : MediaMethod.None;

        MediaShortcut? shortcut = null;
        (IReadOnlyList<UiElement> Elements, IReadOnlyList<IUiNode> Nodes, WalkStopReason Stopped)? freshUia = null;
        if (!browser && mode != InputMode.Background && session is not null && CanVerifyControl(goal, state) && _isForeground(handle)
            && (mode == InputMode.Foreground || BackgroundRoute.NeedsForeground(cached) || control is not null
                || current.Elements.Any(element => element.WindowId == target.EntityId
                    && element.Shortcuts?.AcceleratorKey is not null && IsMediaControl(element, goal))))
        {
            var binding = ReadNativeBinding();
            shortcut = binding.Shortcut;
            if (BackgroundRoute.NeedsForeground(cached) && key is { } shortcutKey && binding.Missing)
                SuccessfulMediaMethods.Remove(shortcutKey, cached);
        }

        var candidates = new[] { MediaMethod.PageShortcut, MediaMethod.Shortcut, cached, MediaMethod.Smtc, MediaMethod.Uia,
            MediaMethod.Dom, MediaMethod.Win32, MediaMethod.VirtualHid, MediaMethod.ExternalHardware };
        foreach (var method in BackgroundRoute.MediaCandidates(mode, candidates))
        {
            if (!SameTarget() || _lastObservation?.ObsId != obsId || !HasLease(current)) return Fail("stale_element");
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            if (Mode != mode) return Fail("桌面输入模式在执行前发生变化");

            InjectionResult? result = null;
            var unavailable = false;
            if (method == MediaMethod.PageShortcut && page is not null && CanVerifyControl(goal, state))
            {
                var matches = MatchingMediaControls(current.Elements, target.EntityId, goal, control, dom: true);
                if (matches.Length > 1 || matches.FirstOrDefault() is { Ambiguous: true }) return Fail("ambiguous_media_control");
                var candidate = matches.SingleOrDefault();
                if (candidate is not null && candidate.Shortcuts?.AriaKeyShortcuts is { } binding
                    && MediaShortcut.ParseAria(binding) is { } pageChord)
                {
                    var marker = candidate.ElementId[(target.EntityId.Length + DomMarker.Length)..];
                    if (!marker.StartsWith(page.DocumentId + "-", StringComparison.Ordinal)) return Fail("stale_element");
                    var carried = await page.Source.PressMediaShortcutAsync(page.Port, page.Title, page.DocumentId,
                        marker, candidate.Name, binding, pageChord, ct).ConfigureAwait(false);
                    if (carried?.Method == "cdp.stale") return Fail("stale_element");
                    unavailable = carried?.Method == "cdp.shortcut.binding";
                    if (carried is not null) result = FromInvocation(carried);
                }
                else if (control is null && HasCompleteDomRead(current, target.EntityId, page.DocumentId))
                {
                    unavailable = !MatchingMediaControls(current.Elements, target.EntityId, goal, null, dom: true, includeOffscreen: true)
                        .Any(element => MediaShortcut.ParseAria(element.Shortcuts?.AriaKeyShortcuts) is not null);
                }
            }
            else if (BackgroundRoute.NeedsForeground(method) && shortcut is { } chord && ShortcutCanReceive(handle, target.ProcessId, chord))
            {
                IMediaKeyboardDevice? device = null;
                if (method != MediaMethod.Shortcut)
                {
                    var kind = method == MediaMethod.VirtualHid ? MediaKeyboardDeviceKind.VirtualHid : MediaKeyboardDeviceKind.ExternalHardware;
                    var devices = _mediaKeyboards.Where(candidate => candidate.Kind == kind && candidate.CanSend(chord.Key, chord.Modifiers)).Take(2).ToArray();
                    if (devices.Length != 1) continue;
                    device = devices[0];
                }
                var approval = System.Text.Json.JsonSerializer.Serialize(new
                {
                    kind = "KeyPress", entityId = target.EntityId, targetTitle = target.Label, mediaAction = goal.ToString(),
                    virtualKey = chord.Key, modifiers = InputInjector.ModifierKeys.Where(pair => chord.Modifiers.Contains(pair.Value))
                        .Select(pair => pair.Key).ToArray(),
                    shortcut = SystemShortcutGuard.Name(chord.Key, chord.Modifiers),
                    inputMethod = MethodName(method),
                    foregroundImpact = "使用当前前台窗口及系统键盘输入，不激活其他窗口",
                });
                if (!await authorizeShortcut(approval, ct).ConfigureAwait(false)) return Fail("快捷键授权被拒绝或已失效");
                if (!SameTarget() || Mode != mode || _lastObservation?.ObsId != obsId) return Fail("stale_element");
                if (!HasLease(current))
                {
                    var refreshed = Observe(walkWindow: _ => false);
                    if (DesktopActTool.Revalidate(target, refreshed) is not null) return Fail("stale_element");
                    current = refreshed;
                    obsId = refreshed.ObsId;
                    lease = _leases.Peek(target.EntityId);
                    if (!HasLease(current)) return Fail("stale_element");
                }
                DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
                using var refresh = CancellationTokenSource.CreateLinkedTokenSource(ct);
                refresh.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var matches = await FindMediaSession(app!, refresh.Token).ConfigureAwait(false);
                    if (matches.Ambiguous) return Fail("ambiguous_media_session");
                    session = matches.Session;
                    if (session is null) return Fail("媒体会话已变化");
                    state = await session.ReadAsync(goal, refresh.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (MediaReadFailed(error, ct)) { return Fail("无法重新读取媒体会话"); }
                if (state.Satisfies(goal)) return Complete(null, Satisfied(), null, alreadySatisfied: true);
                if (!CanVerifyControl(goal, state)) return Fail("无法重新确认播放状态");
                var liveBinding = ReadNativeBinding();
                if (liveBinding.Shortcut is not { } now || now.Key != chord.Key || !now.Modifiers.SequenceEqual(chord.Modifiers))
                {
                    if (liveBinding.Missing && cached == method && key is { } invalidShortcut)
                        SuccessfulMediaMethods.Remove(invalidShortcut, method);
                    return Fail("快捷键绑定已变化");
                }
                if (!SameTarget() || !ShortcutCanReceive(handle, target.ProcessId, chord) || Mode != mode)
                    return Fail("快捷键目标焦点或输入模式已变化");
                DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
                if (device is not null && !device.CanSend(chord.Key, chord.Modifiers)) continue;
                if (!_isForeground(handle)) return Fail("快捷键目标焦点已变化");
                result = device is null ? _injector.KeyPress(chord.Key, chord.Modifiers)
                    : await SendDeviceChordAsync(device, chord, ct).ConfigureAwait(false);
            }
            else if (method == MediaMethod.Smtc && session is not null)
            {
                result = await SendMediaCommandAsync(session, goal, ct).ConfigureAwait(false);
            }
            else if (CanVerifyControl(goal, state)
                && ((method is MediaMethod.Uia or MediaMethod.Win32) && session is not null
                    || page is not null && (method == MediaMethod.Dom || method == MediaMethod.Uia && explicitBrowserUia)))
            {
                var dom = method == MediaMethod.Dom;
                var walked = current.WalkedWindows is null || current.WalkedWindows.Contains(target.EntityId);
                if (!dom && !walked && control is null)
                    freshUia ??= _walk(handle, target.EntityId, false);
                var controls = !dom && freshUia is { } reread ? reread.Elements : current.Elements;
                var matches = MatchingMediaControls(controls, target.EntityId, goal, control, dom);
                if (matches.Length > 1 || matches.FirstOrDefault() is { Ambiguous: true }) return Fail("ambiguous_media_control");
                var complete = dom ? HasCompleteDomRead(current, target.EntityId, page!.DocumentId)
                    : freshUia is { } inspected ? inspected.Stopped == WalkStopReason.None
                    : walked && !current.Find(target.EntityId)!.ElementsTruncated;
                if (matches.Length == 0)
                {
                    // An explicit control from another channel, and an offscreen control, say nothing about
                    // whether the cached method still works elsewhere in this window.
                    unavailable = complete && control is null
                        && MatchingMediaControls(controls, target.EntityId, goal, null, dom, includeOffscreen: true).Length == 0;
                }
                else
                {
                    if (!SameTarget() || _lastObservation?.ObsId != obsId || !HasLease(current)) return Fail("stale_element");
                    if (Mode != mode) return Fail("桌面输入模式在执行前发生变化");
                    var candidate = matches[0];
                    if (method == MediaMethod.Win32)
                    {
                        result = ButtonMessage.TryClick(handle, candidate, ct);
                        if (result?.Detail.StartsWith("win32.ambiguous", StringComparison.Ordinal) == true)
                            return Fail("ambiguous_media_control");
                        if (result?.Detail.StartsWith("win32.denied", StringComparison.Ordinal) == true)
                            return Fail("系统拒绝向目标控件发送 Win32 消息");
                    }
                    else
                    {
                        if (explicitBrowserUia && method == MediaMethod.Uia
                            && !string.Equals(WindowEnumerator.GetTitle(handle), target.Label, StringComparison.Ordinal))
                            return Fail("stale_element");
                        if (page is not null && method == MediaMethod.Dom
                            && !candidate.ElementId.StartsWith($"{target.EntityId}#cdp:{page.DocumentId}-", StringComparison.Ordinal))
                            return Fail("stale_element");
                        var walk = freshUia is { } local ? (local.Elements, local.Nodes) : WalkOf(target.EntityId);
                        var carried = dom
                            ? await TryActDomAsync(handle, target.EntityId, candidate.ElementId, ActionKind.LeftClick, ct).ConfigureAwait(false)
                            : UiaTree.TryAct(handle, target.EntityId, candidate.ElementId, ActionKind.LeftClick,
                                walk, background: true, expectedIdentity: candidate.IdentityDigest, ct: ct);
                        if (carried?.Method is "uia.stale" or "cdp.stale") return Fail("stale_element");
                        if (carried is not null) result = FromInvocation(carried);
                        else if (!dom && complete && walk is { } inspectedWalk
                            && UiaTree.NodeOf(target.EntityId, candidate.ElementId, inspectedWalk) is { } node)
                            unavailable = !node.Info.InvokeAvailable && !node.Info.SelectionItemAvailable;
                    }
                }
            }

            if (result is null || result.Evidence == DeliveryEvidence.NotDelivered)
            {
                if (method == cached && key is { } invalid
                    && unavailable)
                    SuccessfulMediaMethods.Remove(invalid, method);
                continue;
            }

            Func<MediaAction, CancellationToken, Task<MediaState>>? readState = page is not null ? page.ReadAsync
                : session is not null ? session.ReadAsync : null;
            var verify = await VerifyMediaAsync(readState,
                page is null ? "smtc.state" : "cdp.media-state", goal, state, SameTarget, ct).ConfigureAwait(false);
            if (verify.Decision == VerifyDecision.AnyChange && key is { } verifiedKey)
                SuccessfulMediaMethods.Put(verifiedKey, method, _clock.GetUtcNow());
            return Complete(result, verify, method);
        }

        return Fail("当前窗口没有适用的媒体动作通道");

        (MediaShortcut? Shortcut, bool Missing) ReadNativeBinding()
        {
            var walk = _walk(handle, target.EntityId, true);
            var matches = walk.Elements.Where(element => IsMediaControl(element, goal)
                && (control is null || control.IdentityDigest == element.IdentityDigest)).Take(2).ToArray();
            if (matches.Length != 1)
                return (null, control is null && matches.Length == 0 && walk.Stopped == WalkStopReason.None);
            var match = matches[0];
            var chord = MediaShortcut.Parse(match.Shortcuts?.AcceleratorKey);
            if (match.IsOffscreen || match.Ambiguous) return (null, false);
            return (chord, control is null && chord is null && walk.Stopped == WalkStopReason.None);
        }

        bool HasLease(DesktopObservation observation) =>
            _leases.Validate(lease, obsId, observation.Entities, _clock.GetUtcNow()).Ok;

        bool SameTarget()
        {
            var live = WindowEnumerator.IdentityOf(handle);
            return identity is { } original && live is { } actual && actual.ProcessStartTicks is not null
                && original.ProcessId == actual.ProcessId && original.ProcessStartTicks == actual.ProcessStartTicks
                && WindowEnumerator.ApplicationProcessId(handle) == (uint)target.ProcessId && target.ProcessStartTicks is not null
                && WindowEnumerator.TryGetProcessStartTicks((uint)target.ProcessId) == target.ProcessStartTicks
                && policy.Allows(WindowEnumerator.GetTitle(handle));
        }

        DesktopAction Fail(string reason) => Refused(actionId, obsId, target.EntityId, ActionKind.Media, parameters, reason);

        VerifyResult Satisfied() => new(VerifyDecision.NoChange, 0,
            page is null ? "smtc.state" : "cdp.media-state", "目标播放状态在执行前已满足", 0);

        DesktopAction Complete(InjectionResult? injection, VerifyResult? verify, MediaMethod? method, bool alreadySatisfied = false) => new()
        {
            ActionId = actionId, ObsId = obsId, EntityId = target.EntityId, Kind = ActionKind.Media,
            ParamsJson = goal.ToString(), LeaseExpiresAt = lease!.ExpiresAt, GuardPassed = true,
            AlreadySatisfied = alreadySatisfied, Injection = injection, PostVerify = verify,
            Method = method is { } used ? MethodName(used) : null,
        };
    }

    private static string MethodName(MediaMethod method) => method switch
    {
        MediaMethod.Shortcut => "sendinput.shortcut",
        MediaMethod.PageShortcut => "cdp.shortcut",
        MediaMethod.VirtualHid => "virtual-hid.shortcut",
        MediaMethod.ExternalHardware => "hardware.shortcut",
        _ => method.ToString().ToLowerInvariant(),
    };

    internal static async Task<InjectionResult> SendDeviceChordAsync(IMediaKeyboardDevice device, MediaShortcut chord, CancellationToken ct)
    {
        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await device.SendAsync(chord.Key, chord.Modifiers, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (MediaReadFailed(error, ct) || error is System.IO.IOException)
        {
            return new InjectionResult(false, 0, "键盘设备未确认投递结果") { Evidence = DeliveryEvidence.Unknown };
        }
    }

    private static bool CanVerifyControl(MediaAction goal, MediaState state) =>
        goal == MediaAction.NextTrack ? state.Track is not null : state.Playback != PlaybackState.Unknown;

    internal static UiElement[] MatchingMediaControls(IReadOnlyList<UiElement> elements, string windowId, MediaAction goal,
        UiElement? control, bool dom, bool includeOffscreen = false) => elements
        .Where(element => element.WindowId == windowId && IsDomElementOf(element, windowId) == dom
            && (includeOffscreen || !element.IsOffscreen) && IsMediaControl(element, goal)
            && (control is null || element.ElementId == control.ElementId && element.IdentityDigest == control.IdentityDigest))
        .Take(2).ToArray();

    private static bool IsBrowserProcess(string? processName) => processName?.ToUpperInvariant()
        is "CHROME" or "MSEDGE" or "FIREFOX" or "BRAVE" or "OPERA" or "VIVALDI";

    internal static async Task<InjectionResult?> SendMediaCommandAsync(IMediaSession session, MediaAction action, CancellationToken ct)
    {
        try { if (!session.Supports(action)) return null; }
        catch (Exception error) when (MediaReadFailed(error, ct)) { return null; }

        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var accepted = await session.SendAsync(action, timeout.Token).ConfigureAwait(false);
            return new InjectionResult(accepted, 0, accepted ? "SMTC 已接受命令" : "SMTC 拒绝命令");
        }
        catch (Exception error) when (MediaReadFailed(error, ct))
        {
            return new InjectionResult(false, 0, "SMTC 未返回投递结果") { Evidence = DeliveryEvidence.Unknown };
        }
    }

    internal static async Task<VerifyResult> VerifyMediaAsync(Func<MediaAction, CancellationToken, Task<MediaState>>? read,
        string source, MediaAction action, MediaState before,
        Func<bool> sameTarget, CancellationToken ct)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (read is null) return VerifyResult.Indeterminate("缺少播放状态来源", 0, source);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1200));
        try
        {
            while (sameTarget())
            {
                var after = await read(action, budget.Token).ConfigureAwait(false);
                if (after.Confirms(action, before) && sameTarget())
                    return new VerifyResult(VerifyDecision.AnyChange, 1, source, "已确认目标媒体会话达到请求状态", watch.Elapsed.TotalMilliseconds);
                await Task.Delay(100, budget.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (MediaReadFailed(error, ct)) { }
        return VerifyResult.Indeterminate("尚未确认目标媒体状态。请复查状态", watch.Elapsed.TotalMilliseconds, source);
    }

    private sealed record CdpMediaObservation(CdpDomSource Source, int Port, string Title, string DocumentId)
    {
        public async Task<MediaState> ReadAsync(MediaAction action, CancellationToken ct) =>
            await Source.MediaStateAsync(Port, Title, ct).ConfigureAwait(false) is { } next && next.DocumentId == DocumentId
                ? next.State : new MediaState(PlaybackState.Unknown, null);
    }

    private static bool MediaReadFailed(Exception error, CancellationToken ct) => !ct.IsCancellationRequested
        && error is (OperationCanceledException or TimeoutException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException or InvalidOperationException);

    private bool ShortcutCanReceive(nint handle, int pid, MediaShortcut shortcut)
    {
        if (!_isForeground(handle) || _integrity(handle) is not null) return false;
        var focused = UiaSession.FocusedNode()?.Info;
        return focused is { IsEnabled: true, HasKeyboardFocus: true, IsPassword: false, ProcessId: var owner }
            && owner == pid && focused.Role is ("Window" or "Pane" or "Button" or "MenuItem" or "Group")
            && (shortcut.Key != 0x20 || shortcut.Modifiers.Count != 0 || focused.Role is ("Window" or "Pane"))
            && !focused.ValueAvailable && !focused.TextAvailable
            && _isForeground(handle) && !SystemShortcutGuard.IsBlocked(shortcut.Key, shortcut.Modifiers)
            && !new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C, (int)shortcut.Key }
                .Any(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0);
    }

    internal static bool IsMediaControl(UiElement element, MediaAction action)
    {
        if (element.Role is not ("Button" or "MenuItem" or "SplitButton")) return false;
        var name = element.Name.Split('\t', 2)[0].Trim().ToUpperInvariant();
        return action switch
        {
            MediaAction.Play => name is "PLAY" or "RESUME" or "播放" or "继续播放" or "繼續播放",
            MediaAction.Pause => name is "PAUSE" or "PAUSE PLAYBACK" or "暂停" or "暫停" or "暂停播放" or "暫停播放",
            MediaAction.NextTrack => name is "NEXT TRACK" or "NEXT SONG" or "下一首" or "下一曲",
            _ => false,
        };
    }
}
