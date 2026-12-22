using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Partner.Desktop.Input;
using Partner.Desktop.Perception;
using Partner.Desktop.Tools;
using Partner.Desktop.Windows;

namespace Partner.Desktop.Tests;

/// <summary>
/// The page's debug protocol, spoken to a stand-in for a browser: a loopback HTTP listener that serves the
/// target list, upgrades the page socket, answers every command and records what it was sent. This pins the
/// commands and their order on the wire, the one-time focus emulation, a refusal reported as a refusal, and an
/// unreachable page reported as unreachable, without a browser or a window.
/// </summary>
public sealed class CdpInputWireTests
{
    private sealed record Received(string Method, JsonElement Params);

    private sealed class FakeDebugTarget : IAsyncDisposable
    {
        private readonly HttpListener _http = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Received> _received = new();
        private readonly object _gate = new();

        public FakeDebugTarget(string? failMethod = null, int? disconnectAtInput = null, Func<string, object>? evaluate = null,
            Task? releaseFirstEnable = null, bool rejectFirstEnable = false, bool disconnectOnFirstEnable = false)
        {
            FailMethod = failMethod;
            DisconnectAtInput = disconnectAtInput;
            Evaluate = evaluate;
            _releaseFirstEnable = releaseFirstEnable;
            _rejectFirstEnable = rejectFirstEnable;
            _disconnectOnFirstEnable = disconnectOnFirstEnable;
            Port = CdpRegistry.FreePort();
            _http.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _http.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        /// <summary>A command the stand-in answers with a protocol error, as a page refusing it would.</summary>
        public string? FailMethod { get; }
        public int? DisconnectAtInput { get; }
        private Func<string, object>? Evaluate { get; }
        private readonly Task? _releaseFirstEnable;
        private readonly bool _rejectFirstEnable;
        private readonly bool _disconnectOnFirstEnable;
        private readonly TaskCompletionSource _firstEnable = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _socketUpgrades;

        public Task FirstEnable => _firstEnable.Task;

        public int SocketUpgrades => Volatile.Read(ref _socketUpgrades);

        public CdpPage Page => new("stand-in", "http://stand-in/", $"ws://127.0.0.1:{Port}/devtools/page/1");

        public int RuntimeEnables
        {
            get
            {
                lock (_gate) return _received.Count(command => command.Method == "Runtime.enable");
            }
        }

        public IReadOnlyList<Received> Commands
        {
            get
            {
                lock (_gate)
                {
                    return _received
                        .Where(command => command.Method != "Runtime.enable" && command.Method != "Runtime.evaluate")
                        .ToList();
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _http.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested || !_http.IsListening)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(context));
            }
        }

        private async Task ServeAsync(HttpListenerContext context)
        {
            if (!context.Request.IsWebSocketRequest)
            {
                var body = JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        type = "page",
                        title = Page.Title,
                        url = Page.Url,
                        webSocketDebuggerUrl = Page.WebSocketDebuggerUrl,
                    },
                });

                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                context.Response.Close();
                return;
            }

            Interlocked.Increment(ref _socketUpgrades);
            using var socket = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
            var buffer = new byte[64 * 1024];
            var message = new MemoryStream();
            var inputCommands = 0;

            while (socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                using var request = JsonDocument.Parse(message.ToArray());
                message.SetLength(0);
                var id = request.RootElement.GetProperty("id").GetInt32();
                var method = request.RootElement.GetProperty("method").GetString()!;
                var parameters = request.RootElement.TryGetProperty("params", out var found) ? found.Clone() : default;

                bool firstEnable;
                lock (_gate)
                {
                    firstEnable = method == "Runtime.enable" && !_received.Any(command => command.Method == "Runtime.enable");
                    _received.Add(new Received(method, parameters));
                }
                if (firstEnable)
                {
                    _firstEnable.SetResult();
                    if (_releaseFirstEnable is not null) await _releaseFirstEnable.WaitAsync(_stop.Token).ConfigureAwait(false);
                    if (_disconnectOnFirstEnable)
                    {
                        socket.Abort();
                        return;
                    }
                }

                if (method.StartsWith("Input.", StringComparison.Ordinal) && ++inputCommands == DisconnectAtInput)
                {
                    socket.Abort();
                    return;
                }

                var reply = method == FailMethod || firstEnable && _rejectFirstEnable
                    ? $"{{\"id\":{id},\"error\":{{\"code\":-32000,\"message\":\"refused by the page\"}}}}"
                    : method == "Runtime.evaluate"
                        ? JsonSerializer.Serialize(new { id, result = new { result = new { value =
                            Evaluate?.Invoke(parameters.GetProperty("expression").GetString()!) ?? new { w = 1000, h = 640, dpr = 1.5 } } } })
                        : $"{{\"id\":{id},\"result\":{{}}}}";

                await socket.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _http.Close();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_click_reaches_the_page_as_a_press_and_release_after_the_page_is_told_it_is_focused()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        var result = await source.ClickAsync(target.Port, "stand-in", 120.5, 40, right: false, count: 1);

        Assert.NotNull(result);
        Assert.True(result!.Ok, result.Detail);
        Assert.Equal("cdp.click-at", result.Method);

        Assert.Equal(
            new[]
            {
                "Emulation.setFocusEmulationEnabled",
                "Input.dispatchMouseEvent",
                "Input.dispatchMouseEvent",
                "Input.dispatchMouseEvent",
            },
            target.Commands.Select(command => command.Method).ToArray());

        var types = target.Commands.Skip(1).Select(command => command.Params.GetProperty("type").GetString()).ToArray();
        Assert.Equal(new[] { "mouseMoved", "mousePressed", "mouseReleased" }, types);
        Assert.Equal(120.5, target.Commands[2].Params.GetProperty("x").GetDouble());
    }

    [Fact]
    public async Task The_page_is_told_it_is_focused_once_per_connection_not_once_per_action()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        await source.MoveAsync(target.Port, "stand-in", 1, 1);
        await source.MoveAsync(target.Port, "stand-in", 2, 2);

        Assert.Single(target.Commands, command => command.Method == "Emulation.setFocusEmulationEnabled");
    }

    [Fact]
    public async Task Named_input_and_unnamed_readback_share_the_same_debug_endpoint()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        Assert.True((await source.TypeAsync(target.Port, "stand-in", "你好abc"))?.Ok);
        Assert.NotNull(await source.EvaluateAsync(target.Port, "document.activeElement.value"));
        Assert.NotNull(await source.EvaluateAsync(target.Port, "document.activeElement.value"));

        Assert.Equal(1, target.RuntimeEnables);
        Assert.Single(target.Commands, command => command.Method == "Input.insertText");
    }

    [Fact]
    public async Task Concurrent_first_reads_share_one_connection_and_both_receive_their_reply()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new FakeDebugTarget(evaluate: expression => expression, releaseFirstEnable: release.Task);
        var source = new CdpDomSource(connect: (_, _) => Task.FromResult<CdpPage?>(target.Page));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var named = source.EvaluateAsync(target.Port, "named", "stand-in", timeout.Token);
        await target.FirstEnable.WaitAsync(timeout.Token);
        var unnamed = source.EvaluateAsync(target.Port, "unnamed", ct: timeout.Token);
        release.SetResult();

        Assert.Collection(await Task.WhenAll(named, unnamed).WaitAsync(timeout.Token),
            reply => Assert.Equal("(named)", reply), reply => Assert.Equal("(unnamed)", reply));
        Assert.Equal(1, target.SocketUpgrades);
        Assert.Equal(1, target.RuntimeEnables);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_handshake_is_shared_and_the_next_read_can_reconnect(bool disconnect)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new FakeDebugTarget(evaluate: expression => expression, releaseFirstEnable: release.Task,
            rejectFirstEnable: !disconnect, disconnectOnFirstEnable: disconnect);
        var source = new CdpDomSource(connect: (_, _) => Task.FromResult<CdpPage?>(target.Page));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var first = source.EvaluateAsync(target.Port, "first", "stand-in", timeout.Token);
        await target.FirstEnable.WaitAsync(timeout.Token);
        var joined = source.EvaluateAsync(target.Port, "joined", ct: timeout.Token);
        release.SetResult();

        Assert.All(await Task.WhenAll(first, joined).WaitAsync(timeout.Token), Assert.Null);
        Assert.Equal(1, target.RuntimeEnables);
        Assert.Equal("(retry)", await source.EvaluateAsync(target.Port, "retry", ct: timeout.Token));
        Assert.Equal(2, target.RuntimeEnables);
    }

    [Fact]
    public async Task Cancelling_the_first_reader_does_not_cancel_the_shared_handshake()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = new FakeDebugTarget(evaluate: expression => expression, releaseFirstEnable: release.Task);
        var source = new CdpDomSource(connect: (_, _) => Task.FromResult<CdpPage?>(target.Page));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);

        var first = source.EvaluateAsync(target.Port, "first", "stand-in", cancelFirst.Token);
        await target.FirstEnable.WaitAsync(timeout.Token);
        var joined = source.EvaluateAsync(target.Port, "joined", ct: timeout.Token);
        cancelFirst.Cancel();

        Assert.Null(await first.WaitAsync(timeout.Token));
        release.SetResult();
        Assert.Equal("(joined)", await joined.WaitAsync(timeout.Token));
        Assert.Equal(1, target.RuntimeEnables);
    }

    [Fact]
    public async Task Named_input_uses_one_page_for_focus_typing_and_verification()
    {
        await using var first = new FakeDebugTarget(evaluate: expression =>
            expression.Contains("return check();", StringComparison.Ordinal) ? true : new { ok = true });
        await using var other = new FakeDebugTarget();
        var lookups = 0;
        var source = new CdpDomSource(connect: (_, _) => Task.FromResult<CdpPage?>(++lookups == 1 ? first.Page : other.Page));
        var target = CdpDomSource.ToElement(new CdpElementRecord("doc-0", "Query", "textbox", 0, 0, 40, 20), "ab", 0, 0, 1);
        var sent = await source.InputOnElementAsync(first.Port, "stand-in", target, ActionKind.TypeText,
            new ActionParams { Text = "hello" }, default);
        Assert.NotNull(sent);
        Assert.True(sent.Ok);
        Assert.True(sent.StateChanged);
        Assert.Equal(1, lookups);
        Assert.Single(first.Commands, command => command.Method == "Input.insertText");
        Assert.Empty(other.Commands);
    }

    [Fact]
    public async Task Explicit_dom_steps_skip_native_and_page_walks_and_stop_after_a_stale_marker()
    {
        using var window = new DesktopLiveInteractionTests.ButtonWindow(title: "stand-in", topMost: false,
            showWithoutActivation: true, buttonText: "Play");
        var reads = 0;
        var calls = 0;
        var walks = 0;
        await using var target = new FakeDebugTarget(evaluate: expression =>
        {
            if (expression.Contains("el.click()", StringComparison.Ordinal))
                return new { ok = ++calls == 1, changed = true };
            reads++;
            if (reads > 1) return new { documentId = "page", elements = Array.Empty<object>() };
            return new { documentId = "page", elements = new[]
            {
                new { marker = "page-1", role = "button", name = "Send", x = 12, y = 12, width = 20, height = 20 },
            } };
        });
        var registry = new CdpRegistry();
        registry.Register(Environment.ProcessId, target.Port);
        var native = Assert.Single(WindowEnumerator.List(), candidate => candidate.Handle == window.Handle);
        using var desktop = new DesktopAutomation(cdp: new CdpDomSource(), cdpPorts: registry,
            inputMode: () => InputMode.Background, windows: () => [native], walk: (_, _) =>
            {
                walks++;
                return ([], [], WalkStopReason.None);
            });
        var observed = await new DesktopObserveTool(desktop, DesktopToolPolicy.Any).InvokeAsync(
            $$"""{"entityId":"{{window.Handle:x}}"}""");
        Assert.True(observed.Ok, observed.Content);
        var element = Assert.Single(desktop.LastObservation!.Elements);
        var tool = new DesktopActTool(desktop, DesktopToolPolicy.Any, null!, supportsImages: false);
        var invalid = await tool.InvokeAsync($$"""
            {"entityId":"{{element.WindowId}}","kind":"Batch","steps":[
              {"kind":"LeftClick","elementId":"{{element.ElementId}}"},
              {"kind":"KeyPress","virtualKey":65535}
            ]}
            """);
        Assert.False(invalid.Ok);
        using var rejected = JsonDocument.Parse(invalid.Content);
        Assert.Equal(2, rejected.RootElement.GetProperty("failedStep").GetInt32());
        Assert.Equal(0, calls);
        var batch = await tool.InvokeAsync(JsonSerializer.Serialize(new
        {
            entityId = element.WindowId, kind = "Batch",
            steps = Enumerable.Repeat(new { kind = "LeftClick", elementId = element.ElementId }, 3),
        }));
        Assert.False(batch.Ok);
        using var report = JsonDocument.Parse(batch.Content);
        Assert.Equal(1, report.RootElement.GetProperty("completed").GetInt32());
        Assert.Equal(2, report.RootElement.GetProperty("failedStep").GetInt32());
        Assert.Equal("unsafe", report.RootElement.GetProperty("retry").GetString());
        Assert.Equal(1, reads);
        Assert.Equal(2, calls);
        Assert.Equal(0, walks);
        Assert.Empty((await desktop.ObserveAsync()).Elements);
        Assert.Equal(1, walks);
    }

    [Fact]
    public async Task A_named_uia_media_control_is_invoked_once_and_verified_against_its_observed_page()
    {
        const string documentId = "00000000000000000000000000000001";
        using var window = new DesktopLiveInteractionTests.ButtonWindow(title: "stand-in", topMost: false,
            showWithoutActivation: true, buttonText: "Play");
        await using var target = new FakeDebugTarget(evaluate: expression => expression.Contains("paused:", StringComparison.Ordinal)
            ? new { paused = window.ClickCount == 0, track = "test-track", origin = "http://stand-in", documentId }
            : new { documentId, elements = Array.Empty<object>() });
        var registry = new CdpRegistry();
        registry.Register(Environment.ProcessId, target.Port);
        var windowId = window.Handle.ToString("x");
        var native = Assert.Single(WindowEnumerator.List(), candidate => candidate.Handle == window.Handle);
        using var desktop = new DesktopAutomation(cdp: new CdpDomSource(), cdpPorts: registry,
            inputMode: () => InputMode.Background, windows: () => [native]);
        var observation = desktop.Observe(elementsFor: windowId);
        var play = Assert.Single(observation.Elements, element => element.Name == "Play");
        var tool = new DesktopActTool(desktop, DesktopToolPolicy.Any, null!, supportsImages: false);

        var result = await tool.InvokeLocalAsync(new DesktopActTool.DesktopActArguments(windowId, play.ElementId,
            "Media", null, null, null, null, null, null, null, MediaAction: "Play"));

        Assert.True(result.Result.Ok, result.Result.Content);
        Assert.Equal("uia", result.Action?.Method);
        Assert.Equal("cdp.media-state", result.Action?.PostVerify?.Source);
        Assert.Equal(VerifyDecision.AnyChange, result.Action?.PostVerify?.Decision);
        Assert.Equal(1, window.ClickCount);
        Assert.Empty(target.Commands);
    }

    [Fact]
    public async Task Text_goes_in_as_one_insertion_not_as_keystrokes()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        var result = await source.TypeAsync(target.Port, "stand-in", "你好 world");

        Assert.True(result!.Ok, result.Detail);

        var insertion = Assert.Single(target.Commands, command => command.Method == "Input.insertText");
        Assert.Equal("你好 world", insertion.Params.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_page_that_refuses_a_command_is_reported_as_a_refusal_with_its_reason()
    {
        await using var target = new FakeDebugTarget(failMethod: "Input.dispatchMouseEvent");
        var source = new CdpDomSource();

        var result = await source.ClickAsync(target.Port, "stand-in", 10, 10, right: false, count: 1);

        // Not null: the channel was up and the page said no, which is an answer. Null means the page is gone.
        Assert.NotNull(result);
        Assert.False(result!.Ok);
        Assert.Contains("refused by the page", result.Detail, StringComparison.Ordinal);
        Assert.Contains("Input.dispatchMouseEvent", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_port_nothing_is_listening_on_is_a_channel_that_is_down_not_a_refusal()
    {
        var source = new CdpDomSource();

        var result = await source.TypeAsync(CdpRegistry.FreePort(), "stand-in", "x");

        Assert.Null(result);
    }

    [Fact]
    public async Task Disconnect_after_the_press_is_unknown_and_the_batch_is_not_replayed()
    {
        await using var target = new FakeDebugTarget(disconnectAtInput: 2);
        var source = new CdpDomSource();
        var result = await source.ClickAsync(target.Port, "stand-in", 10, 10, right: false, count: 1);

        Assert.Equal(DeliveryEvidence.Unknown, result?.Evidence);
        Assert.Equal(["mouseMoved", "mousePressed"], target.Commands.Where(command => command.Method == "Input.dispatchMouseEvent")
            .Select(command => command.Params.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task A_key_the_protocol_cannot_name_never_reaches_the_page()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        var result = await source.PressKeyAsync(target.Port, "stand-in", 0xFF, Array.Empty<ushort>());

        Assert.False(result!.Ok);
        Assert.Empty(target.Commands);
    }

    [Fact]
    public async Task The_viewport_is_read_from_the_page_at_the_moment_of_the_action()
    {
        await using var target = new FakeDebugTarget();
        var source = new CdpDomSource();

        var viewport = await source.ViewportAsync(target.Port, "stand-in");

        Assert.NotNull(viewport);
        Assert.Equal(1000, viewport!.InnerWidth);
        Assert.Equal(640, viewport.InnerHeight);
        Assert.Equal(1.5, viewport.DevicePixelRatio);
    }
}
