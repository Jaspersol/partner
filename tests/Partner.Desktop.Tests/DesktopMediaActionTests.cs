using System.Diagnostics;
using System.Runtime.InteropServices;
using Partner.Desktop.Input;
using Partner.Desktop.Perception;
using Partner.Desktop.Tools;
using Partner.Desktop.Windows;

namespace Partner.Desktop.Tests;

public sealed class DesktopMediaActionTests
{
    [Fact]
    public async Task Pause_targets_one_session_and_the_second_pause_needs_no_delivery()
    {
        using var window = new NativeFixture();
        var player = new Player(PlaybackState.Playing, accepts: true);
        var other = new Player(PlaybackState.Playing, accepts: true);
        using var desktop = window.Automation((app, _) => Task.FromResult(new MediaSessionLookup(
            app.Matches(window.Executable) ? player : other)));

        var first = await window.Act(desktop, MediaAction.Pause);
        var second = await window.Act(desktop, MediaAction.Pause);

        Assert.Equal(DesktopResultContract.DeliveredVerified, DesktopResultContract.Classify(first).Delivery);
        Assert.Equal("smtc", first.Method);
        Assert.Equal(DesktopResultContract.AlreadySatisfied, DesktopResultContract.Classify(second).Code);
        Assert.Equal(1, player.Calls);
        Assert.Equal(0, other.Calls);
        Assert.Equal(PlaybackState.Playing, other.Playback);
    }

    [Fact]
    public async Task A_paused_session_rejects_an_explicit_unrelated_control()
    {
        using var window = new NativeFixture();
        var player = new Player(PlaybackState.Paused, accepts: true);
        var settings = window.Control("Settings");
        using var desktop = window.Automation((_, _) => Task.FromResult(new MediaSessionLookup(player)), [settings]);

        var result = await window.Act(desktop, MediaAction.Pause, settings);

        Assert.Equal(DesktopResultContract.InvalidArgs, DesktopResultContract.Classify(result).Code);
        Assert.Equal(0, player.Calls);
    }

    [Theory]
    [InlineData(WalkStopReason.None, false, false)]
    [InlineData(WalkStopReason.Time, false, true)]
    [InlineData(WalkStopReason.Produced, false, true)]
    [InlineData(WalkStopReason.None, true, true)]
    public async Task Cached_uia_is_evicted_only_when_a_complete_read_confirms_absence(
        WalkStopReason stopped, bool offscreen, bool retained)
    {
        using var window = new NativeFixture();
        var player = new Player(PlaybackState.Playing, accepts: false);
        var elements = offscreen ? new[] { window.Control("Pause") with { IsOffscreen = true } } : [];
        using var desktop = window.Automation((_, _) => Task.FromResult(new MediaSessionLookup(player)), elements, stopped);
        var key = window.CacheKey(MediaAction.Pause);
        desktop.SuccessfulMediaMethods.Put(key, MediaMethod.Uia, DateTimeOffset.UtcNow);

        await window.Act(desktop, MediaAction.Pause);

        Assert.Equal(retained ? MediaMethod.Uia : MediaMethod.None,
            desktop.SuccessfulMediaMethods.Get(key, DateTimeOffset.UtcNow));
        Assert.Equal(1, player.Calls);
    }

    [Fact]
    public async Task Unknown_skip_is_polled_in_place_without_invoking_the_next_control()
    {
        using var window = new NativeFixture();
        var player = new Player(PlaybackState.Playing, accepts: true, timeoutAfterDelivery: true);
        using var desktop = window.Automation((_, _) => Task.FromResult(new MediaSessionLookup(player)));

        var result = await window.Act(desktop, MediaAction.NextTrack);

        Assert.Equal(DeliveryEvidence.Unknown, result.Injection?.Evidence);
        Assert.Equal(DesktopResultContract.DeliveredVerified, DesktopResultContract.Classify(result).Delivery);
        Assert.Equal(1, player.Calls);
        Assert.Equal(2u, player.Track);
    }

    [Fact]
    public async Task An_unconfirmed_action_is_unsafe_to_retry_even_when_the_channel_stopped_answering()
    {
        using var window = new NativeFixture();
        var player = new Player(PlaybackState.Playing, accepts: true, timeoutAfterDelivery: true, updateState: false);
        using var desktop = window.Automation((_, _) => Task.FromResult(new MediaSessionLookup(player)));

        var result = await window.Act(desktop, MediaAction.NextTrack);

        Assert.Equal(VerifyDecision.Indeterminate, result.PostVerify?.Decision);
        Assert.Equal((DesktopResultContract.Timeout, DesktopResultContract.DeliveryUncertain, DesktopResultContract.RetryUnsafe),
            DesktopResultContract.Classify(result));
        Assert.Equal(1, player.Calls);
    }

    [Fact]
    public async Task Ambiguous_sessions_stop_before_any_delivery()
    {
        using var window = new NativeFixture();
        using var desktop = window.Automation((_, _) => Task.FromResult(new MediaSessionLookup(null, Ambiguous: true)));

        var result = await window.Act(desktop, MediaAction.Pause);

        Assert.Equal(DesktopResultContract.AmbiguousTarget, DesktopResultContract.Classify(result).Code);
        Assert.Null(result.Injection);
    }

    [Theory]
    [InlineData(false, DeliveryEvidence.NotDelivered)]
    [InlineData(true, DeliveryEvidence.Posted)]
    public async Task Smtc_distinguishes_refusal_from_posting(bool accepted, DeliveryEvidence evidence)
    {
        var result = await DesktopAutomation.SendMediaCommandAsync(new Player(PlaybackState.Playing, accepted),
            MediaAction.Pause, CancellationToken.None);
        Assert.Equal(evidence, result?.Evidence);
    }

    [Fact]
    public void Background_candidates_are_deduplicated_and_auto_prefers_background()
    {
        MediaMethod[] methods = [MediaMethod.Shortcut, MediaMethod.VirtualHid, MediaMethod.Uia, MediaMethod.Smtc,
            MediaMethod.Uia, MediaMethod.ExternalHardware];
        Assert.Equal([MediaMethod.Uia, MediaMethod.Smtc], BackgroundRoute.MediaCandidates(InputMode.Background, methods));
        Assert.Equal([MediaMethod.Uia, MediaMethod.Smtc, MediaMethod.Shortcut, MediaMethod.VirtualHid, MediaMethod.ExternalHardware],
            BackgroundRoute.MediaCandidates(InputMode.Auto, methods));
    }

    [Theory]
    [InlineData(MediaKeyboardDeviceKind.VirtualHid)]
    [InlineData(MediaKeyboardDeviceKind.ExternalHardware)]
    public async Task An_optional_keyboard_with_an_unknown_result_is_called_once(MediaKeyboardDeviceKind kind)
    {
        var device = new Keyboard(kind);
        var chord = MediaShortcut.Parse("Ctrl+P")!;
        var result = await DesktopAutomation.SendDeviceChordAsync(device, chord, CancellationToken.None);

        Assert.Equal(DeliveryEvidence.Unknown, result.Evidence);
        Assert.Equal(1, device.Calls);
        Assert.Equal(chord.Key, device.Key);
        Assert.Equal(chord.Modifiers, device.Modifiers);
    }

    [Theory]
    [InlineData("Control+K", true)]
    [InlineData("Space", true)]
    [InlineData("Space Control+K", false)]
    [InlineData("Meta+R", false)]
    [InlineData("Alt+F4", false)]
    public void Only_one_page_binding_with_an_application_chord_is_eligible(string binding, bool eligible) =>
        Assert.Equal(eligible, MediaShortcut.ParseAria(binding) is not null);

    [Theory]
    [InlineData("Ctrl+P", true)]
    [InlineData("Space", true)]
    [InlineData("Alt+F4", false)]
    [InlineData("Win+R", false)]
    [InlineData("Alt, F, P", false)]
    [InlineData("MediaPlayPause", false)]
    public void Only_application_chords_with_unambiguous_syntax_are_eligible(string hint, bool eligible) =>
        Assert.Equal(eligible, MediaShortcut.Parse(hint) is not null);

    [Fact]
    public void Cache_honors_context_capacity_update_and_expiry()
    {
        using var cache = new SuccessfulMethods();
        var now = DateTimeOffset.UnixEpoch;
        var first = Key("site-A");
        cache.Put(first, MediaMethod.Smtc, now);
        Assert.Equal(MediaMethod.None, cache.Get(Key("site-B"), now));
        cache.Put(first, MediaMethod.Dom, now);
        Assert.Equal(MediaMethod.Dom, cache.Get(first, now));
        Assert.Equal(1, cache.Usage.Count);
        Assert.Null(MethodKey.Create("app", MediaAction.Play, new string('x', 513)));

        for (var i = 0; i < SuccessfulMethods.EntryLimit - 1; i++) cache.Put(Key($"site-{i}"), MediaMethod.Uia, now);
        Assert.Equal(MediaMethod.Dom, cache.Get(first, now));
        cache.Put(Key("another"), MediaMethod.Win32, now);
        Assert.Equal(SuccessfulMethods.EntryLimit, cache.Usage.Count);
        Assert.InRange(cache.Usage.Bytes, 1, SuccessfulMethods.ByteLimit);
        Assert.Equal(MediaMethod.None, cache.Get(Key("site-0"), now));
        Assert.Equal(MediaMethod.None, cache.Get(first, now + SuccessfulMethods.IdleLimit));
        Assert.Equal(0, cache.Usage.Count);
    }

    [Fact]
    public void Cache_remains_bounded_under_parallel_updates_and_lives_only_in_its_instance()
    {
        using var cache = new SuccessfulMethods();
        var now = DateTimeOffset.UnixEpoch;
        Parallel.For(0, 600, i => cache.Put(Key($"origin-{i}"), MediaMethod.Dom, now));
        Assert.Equal(SuccessfulMethods.EntryLimit, cache.Usage.Count);
        cache.Put(Key("last"), MediaMethod.Uia, now);
        cache.Dispose();
        Assert.Equal((0, 0), cache.Usage);
        using var fresh = new SuccessfulMethods();
        Assert.Equal(MediaMethod.None, fresh.Get(Key("last"), now));
    }

    private static MethodKey Key(string context) => MethodKey.Create("app", MediaAction.Pause, context)!.Value;

    private sealed class Keyboard(MediaKeyboardDeviceKind kind) : IMediaKeyboardDevice
    {
        public MediaKeyboardDeviceKind Kind => kind;
        public int Calls { get; private set; }
        public ushort Key { get; private set; }
        public IReadOnlyList<ushort> Modifiers { get; private set; } = [];

        public bool CanSend(ushort key, IReadOnlyList<ushort> modifiers) => true;

        public Task<InjectionResult> SendAsync(ushort key, IReadOnlyList<ushort> modifiers, CancellationToken ct)
        {
            Calls++;
            Key = key;
            Modifiers = modifiers;
            return Task.FromException<InjectionResult>(new IOException("device disconnected"));
        }
    }

    private sealed class Player(PlaybackState playback, bool accepts, bool timeoutAfterDelivery = false,
        bool updateState = true) : IMediaSession
    {
        public PlaybackState Playback { get; private set; } = playback;
        public uint Track { get; private set; } = 1;
        public int Calls { get; private set; }

        public bool Supports(MediaAction action) => true;
        public Task<MediaState> ReadAsync(MediaAction action, CancellationToken ct) =>
            Task.FromResult(new MediaState(Playback, new MediaTrack($"track-{Track}", "", "", Track)));

        public Task<bool> SendAsync(MediaAction action, CancellationToken ct)
        {
            Calls++;
            if (!accepts) return Task.FromResult(false);
            if (updateState)
            {
                if (action == MediaAction.NextTrack) Track++;
                else Playback = action == MediaAction.Pause ? PlaybackState.Paused : PlaybackState.Playing;
            }
            return timeoutAfterDelivery ? Task.FromException<bool>(new TimeoutException()) : Task.FromResult(true);
        }
    }

    private sealed class NativeFixture : IDisposable
    {
        private readonly Thread _thread;
        private readonly System.Windows.Forms.Control _dispatcher = new();
        private readonly nint _handle;
        private string Id => _handle.ToString("x");
        public string Executable => Environment.ProcessPath!;

        public NativeFixture()
        {
            var ready = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
            _thread = new Thread(() =>
            {
                _ = _dispatcher.Handle;
                var handle = CreateWindowExW(0, "STATIC", "Partner media regression", 0, 0, 0, 100, 100, 0, 0, 0, 0);
                ready.SetResult(handle);
                try { System.Windows.Forms.Application.Run(); }
                finally
                {
                    DestroyWindow(handle);
                    _dispatcher.Dispose();
                }
            }) { IsBackground = true };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _handle = ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        public UiElement Control(string name) => new(Id + ":0", Id, name, "Button", new PixelRect(2, 2, 40, 12), name);

        public MethodKey CacheKey(MediaAction action) => MethodKey.Create(
            MediaApplication.Of(Environment.ProcessId)!.CacheIdentity!.ToUpperInvariant(), action,
            WindowEnumerator.GetClass(_handle))!.Value;

        public DesktopAutomation Automation(Func<MediaApplication, CancellationToken, Task<MediaSessionLookup>> find,
            IReadOnlyList<UiElement>? elements = null, WalkStopReason stopped = WalkStopReason.None)
        {
            var identity = WindowEnumerator.IdentityOf(_handle) ?? throw new InvalidOperationException("Cannot create native test window");
            return new DesktopAutomation(inputMode: () => InputMode.Background,
                windows: () => [new DesktopWindow
                {
                    Handle = _handle, Title = "Partner media regression", ProcessId = Environment.ProcessId,
                    ProcessStartTicks = identity.ProcessStartTicks, IsForeground = false,
                    X = identity.X, Y = identity.Y, Width = identity.Width, Height = identity.Height,
                }], walk: (_, _) => (elements ?? [], [], stopped)) { FindMediaSession = find };
        }

        public Task<DesktopAction> Act(DesktopAutomation desktop, MediaAction action, UiElement? control = null)
        {
            var observation = desktop.Observe();
            return desktop.ActOnMediaAsync(observation.Find(Id)!, observation.ObsId, action, control, DesktopToolPolicy.Any,
                (_, _) => throw new InvalidOperationException("Background input must not request foreground approval"), CancellationToken.None);
        }

        public void Dispose()
        {
            _dispatcher.BeginInvoke(new Action(System.Windows.Forms.Application.ExitThread));
            _thread.Join(TimeSpan.FromSeconds(5));
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint CreateWindowExW(uint exStyle, string cls, string name, uint style, int x, int y, int width,
            int height, nint parent, nint menu, nint instance, nint parameters);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(nint window);
    }
}
