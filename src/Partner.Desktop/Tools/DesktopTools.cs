using System.Text.Json;
using Partner.Core.Agent.Tools;
using Partner.Core.Media;
using Partner.Desktop.Input;
using Partner.Desktop.Perception;

namespace Partner.Desktop.Tools;

/// <summary>
/// Which windows the model may act on.
/// <para>
/// An empty list means any window. The approval gear is the guard that protects the user; a title filter
/// that matched nothing would look like a broken tool rather than a policy, so this narrows an
/// installation rather than serving as the only guard.
/// </para>
/// </summary>
public sealed record DesktopToolPolicy(IReadOnlyList<string> AllowedWindowTitles)
{
    public static DesktopToolPolicy Any { get; } = new(Array.Empty<string>());

    /// <summary>True when the window's title is inside the policy (or the policy is open).</summary>
    public bool Allows(string? title)
    {
        if (AllowedWindowTitles.Count == 0)
        {
            return true;
        }

        if (string.IsNullOrEmpty(title))
        {
            return false;
        }

        return AllowedWindowTitles.Any(allowed =>
            !string.IsNullOrWhiteSpace(allowed)
            && title.Contains(allowed, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Looks at the desktop: the windows, and the controls inside them.
/// <para>
/// This is the discover half of discover-then-act. Returning controls — with names and click points — is what
/// makes "click 播放" possible instead of "click at (412,338)".
/// Read-only, so it never needs approval.
/// </para>
/// </summary>
public sealed class DesktopObserveTool(DesktopAutomation automation, DesktopToolPolicy policy) : ITool
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public ToolSpec Spec { get; } = new(
        "desktop_observe",
        "看当前桌面：可见窗口（entityId、标题、进程、矩形）以及窗口内的可交互控件（elementId、名称、类型、点击点）。"
        + "动作只能针对这里返回的 entityId / elementId。若你要操作的程序不在列表里，它就没在运行：先用 desktop_launch 打开它，不要对别的窗口动手。"
        + "不传参数时只展开前台窗口和刚操作过的窗口的控件，其余窗口只列窗口本身（elementsOmitted）；要看某个窗口的控件，传它的 entityId 或 titleContains。"
        + "确实需要整桌面所有控件时才传 all=true——每个窗口的每个控件都读一遍，又慢又贵。",
        """
        {"type":"object","properties":{
          "entityId":{"type":"string","description":"只看这一个窗口（来自上一次观察）"},
          "titleContains":{"type":"string","description":"只看标题包含这个文字的窗口"},
          "all":{"type":"boolean","description":"读取所有窗口的控件（慢）；默认只读前台与刚操作过的窗口"},
          "maxElements":{"type":"integer","description":"每个窗口最多列出多少个控件，默认 40，上限 200；被截掉的数量在 elementsMore 里"},
          "roles":{"type":"array","items":{"type":"string"},"description":"只列这些类型的控件，如 [\"Button\",\"Edit\"]"},
          "nameContains":{"type":"string","description":"只列名称包含这个文字的控件"},
          "offset":{"type":"integer","description":"每个窗口跳过前多少个匹配的控件，用来翻页；上一次结果里的 nextOffset 就是下一页的起点"},
          "compact":{"type":"boolean","description":"true 时不返回每个控件的 clickAt（按 elementId 操作不需要坐标），结果更短"},
          "includeNative":{"type":"boolean","description":"需要浏览器地址栏、标签栏等原生控件时设为 true"},
          "includeShortcuts":{"type":"boolean","description":"配合 entityId 或 titleContains 返回对应控件的快捷键和菜单访问键"}
        },"additionalProperties":false}
        """);

    public async Task<ToolResult> InvokeAsync(string argumentsJson, CancellationToken ct = default)
    {
        var filter = DesktopObserveFilter.Parse(argumentsJson);
        var includeShortcuts = filter.IncludeShortcuts && !filter.IsEmpty;
        var selector = filter.WalkSelector(automation.RecentWindowId);

        // The filter decides which windows are *read*, not which are shown afterwards: reading every window's
        // control tree is the expensive part (seconds for a nine-window desktop), and a result that is then
        // thrown away has still been paid for.
        DesktopObservation observation;
        try
        {
            observation = await automation.ObserveAsync(
                window => policy.Allows(window.Title) && (filter.WholeDesktop && filter.IsEmpty || selector(window)),
                includeShortcuts, ct, includeNative: filter.IncludeNative || filter.WholeDesktop).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new ToolResult(false, $"观察失败：{error.Message}");
        }

        // Narrowed before serializing, not after: the point of the filter is that a nine-window desktop does
        // not have to arrive as nine windows' worth of controls in every turn.
        var visible = observation.Entities
            .Where(entity => policy.Allows(entity.Label))
            .Where(filter.Matches)
            .ToList();

        if (visible.Count == 0 && !filter.IsEmpty)
        {
            return new ToolResult(
                false,
                $"没有窗口匹配这个筛选（{filter.Describe()}）：本次观察到 "
                + $"{string.Join("；", observation.Entities.Take(6).Select(entity => $"'{entity.Label}'"))}"
                + (observation.Entities.Count > 6 ? $"；…共 {observation.Entities.Count} 个" : string.Empty));
        }

        var visibleIds = visible.Select(entity => entity.EntityId).ToHashSet(StringComparer.Ordinal);
        var matching = observation.Elements.Where(element => visibleIds.Contains(element.WindowId)
            && (observation.WalkedWindows is not { } inspected || inspected.Contains(element.WindowId))
            && filter.Keeps(element)).ToLookup(element => element.WindowId);
        var domElements = matching.Sum(group => group.Count(element => DesktopAutomation.IsDomElementOf(element, group.Key)));
        var entities = visible
            .Select(entity => new
            {
                entityId = entity.EntityId,
                title = entity.Label,
                process = entity.Value,
                foreground = entity.IsForeground,
                minimized = entity.IsMinimized ? true : (bool?)null,
                // A window cut off mid-walk has not been fully seen, and saying so — with the reason — is the
                // difference between "there is no such control" and "we stopped looking".
                elementsComplete = entity.ElementsTruncated ? (bool?)null : true,
                elementsTruncated = entity.ElementsTruncation == WalkStopReason.None
                    ? null
                    : entity.ElementsTruncation.ToString(),
                rect = new
                {
                    x = entity.Rect.X,
                    y = entity.Rect.Y,
                    width = entity.Rect.Width,
                    height = entity.Rect.Height,
                },
                // A window that was not looked into says so, instead of looking like a window with no controls.
                elementsOmitted = observation.WalkedWindows is { } walked && !walked.Contains(entity.EntityId) ? true : (bool?)null,
                // How many matching controls the cap left out, so a short list is not mistaken for a whole one.
                hidden = matching[entity.EntityId].Count() is var total && total > filter.Skip + filter.Limit
                    ? total - filter.Skip - filter.Limit
                    : (int?)null,
                elementsMore = matching[entity.EntityId].Count() is var moreTotal && moreTotal > filter.Skip + filter.Limit
                    ? moreTotal - filter.Skip - filter.Limit
                    : (int?)null,
                // Where to continue: pass this as offset to read the next page of this window.
                nextOffset = matching[entity.EntityId].Count() > filter.Skip + filter.Limit
                    ? filter.Skip + filter.Limit
                    : (int?)null,
                elements = matching[entity.EntityId]
                    .Skip(filter.Skip)
                    .Take(filter.Limit)
                    .Select(element => new
                    {
                        elementId = element.ElementId,
                        name = element.Name,
                        role = element.Role,
                        text = string.IsNullOrEmpty(element.Text) || element.Text == element.Name ? null : element.Text,
                        shortcuts = includeShortcuts ? element.Shortcuts : null,
                        // Null for a password field by construction; said out loud so the model knows the
                        // empty value is a refusal to report, not an empty field.
                        value = Clip(element.Value),
                        secret = element.Secret ? true : (bool?)null,
                        ambiguous = element.Ambiguous ? true : (bool?)null,
                        // Its click point is outside the window, so it is not somewhere to click yet — it is
                        // somewhere to scroll to first.
                        offscreen = element.IsOffscreen ? true : (bool?)null,
                        // Omitted in compact mode: an action given the elementId works the click point out itself.
                        clickAt = filter.Compact ? null : new { x = element.Centre.X, y = element.Centre.Y },
                    })
                    .ToList(),
            })
            .ToList();

        return new ToolResult(
            true,
            JsonSerializer.Serialize(new { obsId = observation.ObsId, count = entities.Count, entities }, Json)
            + (domElements > 0
                ? $"\n（其中 {domElements} 个控件来自浏览器页面的 DOM：直接用 elementId 按名字点就行，"
                    + "不需要窗口在前台，也不受窗口被别的程序挡住影响。）"
                : string.Empty)
            + BlindWindows(observation));
    }

    private static string? Clip(string? value) =>
        value is null || value.Length <= DesktopObserveFilter.ValueChars ? value : value[..DesktopObserveFilter.ValueChars] + "…";

    /// <summary>
    /// What an incomplete or nearly empty window means, said in terms of the next step rather than a guess.
    /// A hung window, a window that refused inspection and a Chromium surface whose tree is simply deep are
    /// three different problems; folding them into "Electron" taught the model to relaunch the wrong thing.
    /// </summary>
    internal static string BlindWindows(DesktopObservation observation)
    {
        var notes = new List<string>(3);

        foreach (var entity in observation.Entities
                     .Where(entity => !entity.IsMinimized)
                     .Where(entity => observation.WalkedWindows is not { } walked || walked.Contains(entity.EntityId))
                     .Take(6))
        {
            if (observation.Elements.Any(element => DesktopAutomation.IsDomElementOf(element, entity.EntityId))) continue;
            var count = observation.Elements.Count(element =>
                string.Equals(element.WindowId, entity.EntityId, StringComparison.Ordinal));

            switch (entity.ElementsTruncation)
            {
                case WalkStopReason.Unresponsive:
                    notes.Add($"'{entity.Label}' 未响应：UI 线程可能被阻塞，先 desktop_wait 或等它恢复，不要反复观察");
                    continue;

                case WalkStopReason.Refused:
                    notes.Add($"'{entity.Label}' 拒绝了 UI Automation 检查（权限或 UIPI）：只能走截图坐标路径");
                    continue;

                case WalkStopReason.Gone:
                    notes.Add($"'{entity.Label}' 在观察期间关闭了：重新观察后再决定");
                    continue;

                case WalkStopReason.Fault:
                    notes.Add($"'{entity.Label}' 的控件遍历中断（provider 故障）：列表可能不完整，可重试 observe");
                    continue;

                case WalkStopReason.Visited or WalkStopReason.Time:
                    notes.Add($"'{entity.Label}' 的控件很多，遍历到了预算上限：用 nameContains / roles / offset 缩小范围，不要当作全部");
                    continue;

                case WalkStopReason.Produced:
                    notes.Add($"'{entity.Label}' 达到了每窗口控件上限：用 nameContains / roles / offset 缩小范围，不要当作全部");
                    continue;

                case WalkStopReason.Depth:
                    notes.Add($"'{entity.Label}' 还有更深的控件没有展开：可在应用里展开目标区域后再观察");
                    continue;
            }

            if (count >= 2)
            {
                continue;
            }

            notes.Add(LooksLikeChromium(entity)
                ? $"'{entity.Label}' 只露出了极少控件——它可能是 Chromium/Electron 界面。若这个程序是用 desktop_launch 启动的，"
                    + "重启时在 arguments 里带上 --remote-debugging-port=9222，页面里的控件就能直接按名字点；否则用截图坐标。"
                : $"'{entity.Label}' 只露出了极少控件：可能是应用不暴露 UI Automation，或控件在未展开的容器里；"
                    + "先尝试 focus / 展开，再用截图坐标兜底");
        }

        return notes.Count == 0 ? string.Empty : $"\n（{string.Join("；", notes)}）";
    }

    private static bool LooksLikeChromium(UiEntity entity) =>
        entity.Value is { Length: > 0 } process
        && new[] { "chrome", "chromium", "msedge", "webview", "electron", "code", "discord", "slack", "teams", "spotify", "brave", "opera", "vivaldi" }
            .Any(name => process.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Which windows this observation is about.
    /// <para>
    /// A filter is a statement about what the model is looking for, so one that matches nothing is answered
    /// with what <i>is</i> on screen rather than an empty list — an empty list reads as "the desktop is
    /// empty", which sends the model off launching programs that are already running.
    /// </para>
    /// </summary>
    public sealed record DesktopObserveFilter(
        string? EntityId,
        string? TitleContains,
        bool All = false,
        int? MaxElements = null,
        IReadOnlyList<string>? Roles = null,
        string? NameContains = null,
        int? Offset = null,
        bool Compact = false,
        bool IncludeShortcuts = false,
        bool IncludeNative = false)
    {
        /// <summary>How many matching controls to skip per window: the cursor for reading a long list in pages.</summary>
        public int Skip => Math.Max(0, Offset ?? 0);

        /// <summary>The most controls listed per window unless asked for fewer or more.</summary>
        public const int DefaultMaxElements = 40;

        /// <summary>The longest value printed for a control; a text box holding a document is not worth its length.</summary>
        public const int ValueChars = 80;

        /// <summary>Whether a control passes the role and name filters (the window filters decide the windows).</summary>
        public bool Keeps(UiElement element) =>
            (Roles is not { Count: > 0 } || Roles.Any(role => string.Equals(role, element.Role, StringComparison.OrdinalIgnoreCase)))
            && (NameContains is not { Length: > 0 }
                || (element.Name ?? string.Empty).Contains(NameContains, StringComparison.OrdinalIgnoreCase));

        public int Limit => Math.Clamp(MaxElements ?? DefaultMaxElements, 1, 200);

        public bool IsEmpty => EntityId is not { Length: > 0 } && TitleContains is not { Length: > 0 };

        /// <summary>Every window's controls were asked for, with `all`.</summary>
        public bool WholeDesktop => All;

        /// <summary>
        /// Which windows get their controls read. A filter names them; with none, the window in front and the one
        /// the last action went to, the two a next step is almost always about. The rest are listed as windows only.
        /// </summary>
        public Func<Partner.Desktop.Windows.DesktopWindow, bool> WalkSelector(string? recentWindowId) => window =>
        {
            var id = window.Handle.ToString("x");

            if (IsEmpty)
            {
                return window.IsForeground || string.Equals(id, recentWindowId, StringComparison.Ordinal);
            }

            return (EntityId is not { Length: > 0 } || string.Equals(EntityId, id, StringComparison.Ordinal))
                && (TitleContains is not { Length: > 0 }
                    || (window.Title ?? string.Empty).Contains(TitleContains, StringComparison.OrdinalIgnoreCase));
        };
        /// <summary>What was asked for, for the refusal that says nothing matched it.</summary>
        public string Describe() =>
            (EntityId is { Length: > 0 } ? $"entityId={EntityId}" : string.Empty) +
            (TitleContains is { Length: > 0 } ? $"标题包含'{TitleContains}'" : string.Empty);

        public bool Matches(UiEntity entity) =>
            (EntityId is not { Length: > 0 } || string.Equals(EntityId, entity.EntityId, StringComparison.Ordinal))
            && (TitleContains is not { Length: > 0 }
                || (entity.Label ?? string.Empty).Contains(TitleContains, StringComparison.OrdinalIgnoreCase));

        /// <summary>A malformed call widens rather than narrows: guessing a filter would hide windows.</summary>
        /// <remarks>
        /// Parsed with the same options the answer is written with, so <c>entityId</c> here means the same
        /// <c>entityId</c> that comes back out — a filter silently matching nothing is worse than no filter.
        /// </remarks>
        public static DesktopObserveFilter Parse(string argumentsJson)
        {
            try
            {
                var arguments = JsonSerializer.Deserialize<ObserveArguments>(argumentsJson, Json);
                return new DesktopObserveFilter(
                    arguments?.EntityId,
                    arguments?.TitleContains,
                    arguments?.All ?? false,
                    arguments?.MaxElements,
                    arguments?.Roles,
                    arguments?.NameContains,
                    arguments?.Offset,
                    arguments?.Compact ?? false,
                    arguments?.IncludeShortcuts ?? false,
                    arguments?.IncludeNative ?? false);
            }
            catch (JsonException)
            {
                return new DesktopObserveFilter(null, null);
            }
        }
    }

    private sealed record ObserveArguments(
        string? EntityId,
        string? TitleContains,
        bool? All,
        int? MaxElements,
        List<string>? Roles,
        string? NameContains,
        int? Offset,
        bool? Compact,
        bool? IncludeShortcuts,
        bool? IncludeNative);
}

/// <summary>
/// Acts on a window, or on a control inside it.
/// <para>
/// Irreversible: it moves the user's pointer, sends keystrokes, or types text. Governance decides whether it
/// runs unattended (see the approval gear). Two rules survive every gear:
/// </para>
/// <list type="bullet">
///   <item><b>The target is re-checked, not the lease.</b> A human can take minutes to answer, which outlives
///   any sane lease; refusing then would make approval useless. The desktop is observed again and the action
///   proceeds only if the window — and the control, when one was named — is still the same.</item>
///   <item><b>Global inputs are guarded.</b> Keystrokes and typed text go to whatever has focus, and pointer
///   actions go to whatever is at those coordinates, so anything that would land outside the named window is
///   refused before input is injected.</item>
/// </list>
/// </summary>
public sealed class DesktopActTool(
    DesktopAutomation automation,
    DesktopToolPolicy policy,
    IMediaStore media,
    bool supportsImages = true,
    Func<bool>? isEnabled = null) : ITool
{
    public ToolSpec Spec { get; } = new(
        "desktop_act",
        "对 desktop_observe 返回的窗口或控件执行一次动作。kind 取 focus / movePointer / leftClick / rightClick / "
        + "doubleClick / keyPress / typeText / scroll / scrollIntoView / drag。"
        + "浏览器页面可用 kind=Batch、entityId 和 steps 顺序执行多步，Wait 等页面控件出现，失败即停，已执行的步骤不可重放。"
        + "媒体目标使用 kind=Media、mediaAction=Play/Pause/NextTrack 和指定窗口的 entityId（也可指定控制该动作的 elementId）。"
        + "给了 elementId 就按控件操作（leftClick / focus / scrollIntoView 优先走 UI Automation 的 "
        + "Invoke / Select / Toggle / ScrollItem 允许后台操作；原生控件 SetFocus 可能激活窗口；控件没有对应 pattern 时才考虑其中心点），不必再给坐标；"
        + "否则用 x/y——"
        + "**屏幕坐标**（desktop_observe 的 clickAt 就是屏幕坐标，可直接用），且必须落在虚拟桌面范围内。"
        + "或者更稳：用 px/py + mediaId——直接给 desktop_screenshot（含 zoomAt 放大图）结果那张图上的像素，换算由服务端做。"
        + "x/y 落在哪个已观察窗口里，就作用于那个窗口；跨多个窗口有歧义时会拒绝并列出候选，此时要显式传 entityId。"
        + "使用系统鼠标时，若落点被挡，工具会按模式尝试把目标置前，或拒绝动作。后台模式只使用可定向的通道。"
        + "若结果里写「已在后台执行」，说明这次没有动用户的前台窗口和指针：桌面输入模式为 auto / background 时，"
        + "desktop_launch 启动的浏览器 / Electron 程序，坐标、按键、打字、滚轮都走页面协议在后台完成；"
        + "background 下做不到后台的动作会被拒绝并列出替代办法——照着换通道，不要重试同一个动作。"
        + "offset 是控件内部的相对位置（0..1，左上角为 0,0）：拆分按钮的箭头这类「一个控件里两个作用」才需要它，"
        + "不传就是控件中心。"
        + "typeText 需要 text；keyPress 需要 virtualKey，可选 modifiers（[\"ctrl\"]、[\"ctrl\",\"shift\"] 这样的组合键）；"
        + "scroll 需要 scrollDelta（**格数**：正数向上滚，负数向下滚，一次 3 格比较合适）；"
        + "scrollIntoView 只需 elementId（由控件自己报距离，不用猜滚多少）；drag 需要 x/y + toX/toY。"
        + "执行前会重新观察并核对目标是否仍是同一个窗口/控件。"
        + "已有一项证据表明目标已达成即可继续。投递可能已发生且证据不足时，最多做一次定向只读复查。"
        + "默认仅在校验未确认效果时尝试附图（含网格与标记，mediaId 可供 px/py 使用）；feedback=auto 为可验证的动作附图；feedback=off 关闭附图。",
        """
        {"type":"object","properties":{
          "entityId":{"type":"string","description":"窗口 id；给了 elementId 或 x/y 时可省略"},
          "elementId":{"type":"string","description":"控件 id，来自 desktop_observe"},
          "target":{"type":"object","properties":{"name":{"type":"string"},"role":{"type":"string"},"text":{"type":"string"},"exact":{"type":"boolean"}},"description":"按 name 或可见 text 及可选 role 唯一定位；默认先精确再包含，exact=true 仅精确匹配"},
          "toElementId":{"type":"string","description":"拖拽终点控件 id（与 toX/toY 二选一）"},
          "kind":{"type":"string","enum":["Focus","MovePointer","LeftClick","RightClick","DoubleClick","KeyPress","TypeText","Scroll","ScrollIntoView","Drag","Media","Batch"]},
          "steps":{"type":"array","minItems":1,"items":{"type":"object","properties":{
            "kind":{"type":"string","enum":["LeftClick","Focus","ScrollIntoView","TypeText","KeyPress","Wait"]},
            "elementId":{"type":"string"},
            "target":{"type":"object","properties":{"name":{"type":"string"},"role":{"type":"string"},"text":{"type":"string"},"exact":{"type":"boolean"}}},
            "text":{"type":"string"},"virtualKey":{"type":"integer"},"modifiers":{"type":"array","items":{"type":"string"}},
            "timeoutMs":{"type":"integer","description":"Wait 最长等待毫秒数，默认 3000，上限 5000"}
          },"required":["kind"],"additionalProperties":false},"description":"每步提供 target 或 elementId；KeyPress 也可直接发送给页面"},
          "mediaAction":{"type":"string","enum":["Play","Pause","NextTrack"],"description":"目标播放状态或下一首。仅用于 kind=Media"},
          "x":{"type":"integer","description":"屏幕坐标 x"},
          "y":{"type":"integer","description":"屏幕坐标 y"},
          "px":{"type":"integer","description":"desktop_screenshot 结果那张图上的像素 x（需要同时给 mediaId）"},
          "py":{"type":"integer","description":"图上像素 y（需要同时给 mediaId）；与 x/y 二选一，换算由服务端做，优先这个"},
          "mediaId":{"type":"string","description":"px/py 所属的那张截图的媒体 id，desktop_screenshot 的结果里有"},
          "toX":{"type":"integer","description":"拖拽终点屏幕坐标 x"},
          "toY":{"type":"integer","description":"拖拽终点屏幕坐标 y"},
          "virtualKey":{"type":"integer"},
          "text":{"type":"string"},
          "modifiers":{"type":"array","items":{"type":"string","enum":["shift","ctrl","alt","win"]},"description":"按住不放的修饰键，如 [\"ctrl\"]"},
          "scrollDelta":{"type":"integer","description":"滚轮格数：正数向上，负数向下，一次 3 格比较合适"},
          "offset":{"type":"object","properties":{"x":{"type":"number"},"y":{"type":"number"}},"description":"控件内部的相对位置 0..1，不传就是控件中心"},
          "clickCount":{"type":"integer","enum":[1,2],"description":"1 = 单击，2 = 双击（仅 leftClick）"},
          "feedback":{"type":"string","enum":["auto","off","on-failure"],"default":"on-failure","description":"on-failure（默认）= 仅当校验未能确认效果（NoChange/Indeterminate）时才附图，省 token；auto = 每次动作后都附新截图；off = 不要图"}
        },"required":["kind"],"additionalProperties":false}
        """);

    public Task<ToolResult> InvokeAsync(string argumentsJson, CancellationToken ct = default)
    {
        try { return ExecuteAsync(Json.Deserialize<DesktopActArguments>(argumentsJson), null, ct); }
        catch (JsonException) { return Task.FromResult(DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "参数不是合法 JSON")); }
    }

    public async Task<(DesktopAction? Action, ToolResult Result)> InvokeLocalAsync(
        DesktopActArguments arguments, CancellationToken ct = default)
    {
        DesktopAction? action = null;
        var result = await ExecuteAsync(arguments with { Feedback = "off" }, value => action = value, ct).ConfigureAwait(false);
        return (action, result);
    }

    private async Task<ToolResult> ExecuteAsync(
        DesktopActArguments? arguments, Action<DesktopAction>? recordAction, CancellationToken ct)
    {
        using var mutation = new ReleasableMutation(await DesktopMutationLock.AcquireAsync(ct).ConfigureAwait(false));
        if (arguments is null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "参数不是合法 JSON");
        }

        if (arguments.IsBatch) return await ExecuteBatchAsync(arguments, mutation, ct).ConfigureAwait(false);
        return await ExecuteStepAsync(arguments, recordAction, mutation, ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> ExecuteBatchAsync(DesktopActArguments arguments, ReleasableMutation mutation, CancellationToken ct)
    {
        if (arguments.EntityId is not { Length: > 0 } id || arguments.Steps is not { Count: > 0 } steps)
            return BatchError(DesktopResultContract.InvalidArgs, "Batch 需要 entityId 和非空 steps");
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index] is not { } candidate || !candidate.ValidFor(id))
                return BatchError(DesktopResultContract.InvalidArgs, "请检查步骤类型、目标窗口、页面控件或按键参数", index + 1);
        }
        var window = automation.LastObservation?.Find(id);
        if (window is null || !automation.HasPage(window))
            return BatchError(DesktopResultContract.StaleRef, "Batch 需要已观察的 CDP 页面窗口");

        static ToolResult BatchError(string code, string error, int? failedStep = null) => new(false, JsonSerializer.Serialize(new
        {
            code, error, completed = 0, failedStep, retry = DesktopResultContract.RetrySafe,
        }));

        var wait = new DesktopWaitTool(automation);
        var results = new List<object>();
        var completed = 0;
        var delivered = false;
        foreach (var step in steps)
        {
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            DesktopAction? action = null;
            ToolResult result;
            var current = automation.LastObservation?.Find(id);
            if (current is null || current.IdentityDigest != window.IdentityDigest || !automation.HasPage(current))
                result = DesktopResultContract.Refuse(DesktopResultContract.StaleRef, "页面窗口已变化");
            else if (!policy.Allows(current.Label) || isEnabled?.Invoke() == false)
                result = DesktopResultContract.Refuse(DesktopResultContract.PolicyDenied, "窗口当前不可操作");
            else if (step.IsWait)
                result = await wait.WaitForElementAsync(id, step.ElementId, step.Target,
                    TimeSpan.FromMilliseconds(Math.Clamp(step.TimeoutMs ?? 3000, 50, 5000)), ct).ConfigureAwait(false);
            else
                result = await ExecuteStepAsync(step.ToArguments(id), value => action = value, mutation, ct, pageOnly: true)
                    .ConfigureAwait(false);

            var ok = result.Ok && (step.IsWait || action?.Injection?.Posted == true);
            delivered |= action?.Injection?.Evidence is DeliveryEvidence.Posted or DeliveryEvidence.Unknown;
            var contract = action is null ? default : DesktopResultContract.Classify(action);
            results.Add(new
            {
                step = completed + 1, kind = step.Kind, ok,
                delivery = contract.Delivery, verificationSource = action?.PostVerify?.Source,
                detail = action is null ? result.Content : result.Content[(result.Content.IndexOf('\n') + 1)..],
            });
            if (!ok) break;
            completed++;
        }

        var success = completed == steps.Count;
        return new ToolResult(success, JsonSerializer.Serialize(new
        {
            completed, failedStep = success ? null : (int?)(completed + 1),
            retry = delivered ? DesktopResultContract.RetryUnsafe : DesktopResultContract.RetrySafe, results,
        }));
    }

    private async Task<ToolResult> ExecuteStepAsync(DesktopActArguments arguments, Action<DesktopAction>? recordAction,
        ReleasableMutation mutation, CancellationToken ct, bool pageOnly = false)
    {
        if (isEnabled is not null && !isEnabled())
            return DesktopResultContract.Refuse(DesktopResultContract.PolicyDenied, "桌面能力未启用");

        if (!Enum.TryParse<ActionKind>(arguments.Kind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, $"未知动作 '{arguments.Kind}'；可用：{string.Join(", ", Enum.GetNames<ActionKind>())}");
        }

        var mediaAction = default(MediaAction);
        if (kind == ActionKind.Media ? !Enum.TryParse(arguments.MediaAction, true, out mediaAction) || !Enum.IsDefined(mediaAction)
            : arguments.MediaAction is not null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "kind=Media 需要 mediaAction=Play / Pause / NextTrack");
        }

        if (kind == ActionKind.Media && (arguments.VirtualKey is not null || arguments.Text is not null
            || arguments.Modifiers is not null || arguments.X is not null || arguments.Y is not null
            || arguments.Px is not null || arguments.Py is not null || arguments.MediaId is not null || arguments.Offset is not null
            || arguments.ClickCount is not null || arguments.ScrollDelta is not null || arguments.ToX is not null
            || arguments.ToY is not null || arguments.ToElementId is not null))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "媒体动作需要指定窗口或控件，按键、文本与坐标需使用对应的显式动作");
        }

        // What the model decided on, before looking again.
        var before = automation.LastObservation;
        if (before is null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, "还没有观察过：先调用 desktop_observe");
        }

        // A control named instead of numbered. Exactly one match is the control; none or several is a refusal
        // that says what there is, because guessing between two "确定" buttons is how the wrong one gets pressed.
        var semantic = arguments.ElementId is not { Length: > 0 } ? arguments.Target : null;
        if (semantic is { } wanted && arguments.EntityId is not { Length: > 0 })
        {
            var found = ResolveByName(before, arguments.EntityId, wanted);
            if (found.Error is not null)
            {
                return DesktopResultContract.Refuse(
                    found.Error.Contains("不止一个", StringComparison.Ordinal)
                        ? DesktopResultContract.AmbiguousTarget
                        : DesktopResultContract.NotFound,
                    found.Error);
            }

            arguments = arguments with { ElementId = found.Element!.ElementId };
        }

        var seenElement = arguments.ElementId is { Length: > 0 } elementId ? before.FindElement(elementId) : null;
        var snapped = false;
        if (arguments.ElementId is { Length: > 0 } && seenElement is null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, $"未知控件 '{arguments.ElementId}'：先调用 desktop_observe");
        }

        if (seenElement is not null && arguments.EntityId is { Length: > 0 } namedWindow
            && !string.Equals(namedWindow, seenElement.WindowId, StringComparison.Ordinal))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "elementId 和 entityId 必须属于同一个窗口");
        }

        var point = arguments.X is { } x && arguments.Y is { } y ? (x, y) : ((int X, int Y)?)null;

        // A picture pixel, plus the picture it belongs to. The server owns the conversion: reading a position
        // off a picture is what the model is good at; turning it into a screen coordinate is arithmetic
        // against a window offset.
        ShownPicture? picture = null;
        var picturePoint = arguments.Px is { } px && arguments.Py is { } py
            ? (X: px, Y: py)
            : ((int X, int Y)?)null;
        var fromPicture = picturePoint is not null;
        if (picturePoint is not null)
        {
            if (arguments.MediaId is not { Length: > 0 } mediaId)
            {
                return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "px/py 需要 mediaId（哪张图上的像素）：desktop_screenshot 的结果里带它");
            }

            picture = automation.PictureOf(arguments.MediaId);
            if (picture is null)
            {
                return DesktopResultContract.Refuse(
                    DesktopResultContract.NotFound,
                    $"媒体 '{arguments.MediaId}' 不在记录里（可能已过期）：重新 desktop_screenshot，再用新结果里的 mediaId");
            }
        }

        var entityId = seenElement?.WindowId ?? arguments.EntityId ?? picture?.EntityId;
        if (picture is not null && arguments.EntityId is { Length: > 0 } named && !named.Equals(picture.EntityId, StringComparison.Ordinal))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, $"媒体 '{arguments.MediaId}' 是窗口 '{picture.EntityId}' 的，entityId 却是 '{named}'：两者指同一个窗口，或分开调用");
        }

        if (point is not null && picturePoint is not null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "x/y 和 px/py 同时给了：留一种（前者是屏幕坐标，后者是某张截图上的像素）");
        }

        // A picture of the whole desktop carries no window identity: its pixel maps to a screen coordinate,
        // and from there the action targets whatever window the fresh observation shows at that point —
        // exactly the bare-point path, with the same hit-test and occlusion guards. Carrying "desktop"
        // forward as an entityId would instead sink every such call into "未知窗口", because the desktop
        // has no UiEntity and never will — it is the thing windows live on.
        if (picture is not null && string.Equals(picture.EntityId, "desktop", StringComparison.Ordinal))
        {
            if (seenElement is not null || arguments.EntityId is { Length: > 0 })
            {
                return DesktopResultContract.Refuse(
                    DesktopResultContract.InvalidArgs,
                    "这张媒体是桌面全景（scope=desktop），不对应单一窗口：要么给 x/y 屏幕坐标，"
                    + "要么用 desktop_observe 拿某个窗口的 entityId，或用全屏图上的窗口编号标记中的 id");
            }

            point = MapPicturePoint(picture, picturePoint!.Value.X, picturePoint.Value.Y);
            picture = null;
            picturePoint = null;
            entityId = null;
        }

        if (string.IsNullOrWhiteSpace(entityId))
        {
            if (kind == ActionKind.Media)
                return DesktopResultContract.Refuse(DesktopResultContract.InvalidArgs, "媒体动作需要 entityId 或 elementId");
            // No window named, but a point is: the point itself says where the click lands, so derive the window
            // from it. Models look at the picture, then click the coordinates they worked out, and refusing that
            // on a technicality turns "operate the app" into a loop of refusals.
            entityId = ResolveByPoint(before, point, "desktop".Equals(automation.LastShownEntityId, StringComparison.Ordinal)
                ? null
                : automation.LastShownEntityId)?.EntityId;
            if (entityId is null)
            {
                return DesktopResultContract.Refuse(DesktopResultContract.NotFound, DescribeRefusal(before, point));
            }
        }

        var seenWindow = before.Find(entityId);
        if (seenWindow is null)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, $"未知窗口 '{entityId}'：先调用 desktop_observe");
        }

        if (!policy.Allows(seenWindow.Label))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.PermDenied, $"窗口 '{seenWindow.Label}' 不在允许列表内（设置里的桌面段）");
        }

        // Refresh the window lease on every action. A semantic target needs a current list of candidates,
        // while an explicit DOM marker can validate the exact node during dispatch.
        DesktopObservation fresh;
        var directDom = seenElement is not null && DesktopAutomation.IsDomElementOf(seenElement, entityId)
            && arguments.Offset is null && arguments.ClickCount is null or 1 && arguments.ToElementId is null
            && kind is ActionKind.LeftClick or ActionKind.Focus or ActionKind.TypeText or ActionKind.KeyPress or ActionKind.ScrollIntoView;
        try
        {
            if (semantic is null && (directDom || pageOnly && kind == ActionKind.KeyPress && seenElement is null)
                && automation.HasPage(seenWindow))
            {
                // The action checks the live node, role and name in the same evaluation that uses it.
                fresh = automation.Observe(walkWindow: _ => false);
            }
            else if (semantic is null && seenElement is null && arguments.ToElementId is null && kind != ActionKind.Media
                && !automation.HasPage(seenWindow))
            {
                fresh = automation.ObserveForAct(entityId, coordinateOnly: true, out var reused);
                if (!reused) await automation.AddDomElementsAsync(entityId, ct).ConfigureAwait(false);
            }
            else
            {
                var native = kind == ActionKind.Drag
                    || seenElement is not null && !DesktopAutomation.IsDomElementOf(seenElement, entityId)
                    || semantic is not null && !pageOnly && before.Elements.Any(candidate => candidate.WindowId == entityId
                        && !DesktopAutomation.IsDomElementOf(candidate, entityId) && semantic.Matches(candidate, semantic.Exact));
                fresh = await automation.ObserveAsync(window => window.Handle.ToString("x") == entityId,
                    kind == ActionKind.Media, ct, includeNative: native).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return DesktopResultContract.Refuse(
                error is TimeoutException ? DesktopResultContract.Timeout : DesktopResultContract.AppUnresponsive,
                $"重新观察失败：{error.Message}");
        }

        if (Revalidate(seenWindow, fresh) is { } stale)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, stale);
        }

        var target = fresh.Find(entityId)!;
        if (!policy.Allows(target.Label))
        {
            return DesktopResultContract.Refuse(DesktopResultContract.PermDenied, $"窗口 '{target.Label}' 不在允许列表内");
        }

        if (semantic is not null)
        {
            var match = ResolveByName(fresh, entityId, semantic);
            if (match.Error is { } error)
                return DesktopResultContract.Refuse(error.Contains("不止一个", StringComparison.Ordinal)
                    ? DesktopResultContract.AmbiguousTarget : DesktopResultContract.NotFound, error);
            seenElement = match.Element!;
            arguments = arguments with { ElementId = seenElement.ElementId };
        }

        // The picture the coordinate comes from is only as fresh as the window's position. A pixel on the
        // picture maps to a screen position through the rectangle the picture was taken at — and when the
        // window has moved or changed shape since, that map points somewhere else with no error on either
        // side. A picture that no longer matches the fresh rectangle is refused outright rather than
        // remapped somewhere it was not taken.
        if (picture is not null && StalePicture(target.Rect, picture) is { } stalePicture)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, stalePicture);
        }

        if (point is null && picturePoint is { } pp && picture is not null)
        {
            point = MapPicturePoint(picture, pp.X, pp.Y);
        }

        // The snap: a pixel read off a picture carries a couple of pixels of double rounding (a downscaled
        // full-window or full-desktop picture cannot avoid it), and a vision model's read adds its own. When
        // no element was named, a point that lands within a control's neighbourhood is upgraded to that
        // control: the click goes to the centre the server computed, where the pattern or the verification
        // knows exactly what it is acting on. Beyond the radius the point keeps its own coordinate — snapping
        // to a control the model did not aim at would be a different click.
        if (point is { } mapped && seenElement is null && fromPicture)
        {
            seenElement = SnapToElement(fresh, entityId, mapped);
            snapped = seenElement is not null;
        }

        // The tree may have shifted since the observation (a control inserted above it): the id then names some
        // other control. The control itself is found again by what it is, and only when exactly one matches.
        if (seenElement is not null)
        {
            seenElement = Reresolve(seenElement, fresh);
        }

        if (seenElement is not null && RevalidateElement(seenElement, fresh) is { } staleElement)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, staleElement);
        }

        var element = seenElement is null ? null : fresh.FindElement(seenElement.ElementId);

        if (pageOnly && (element is not null && !DesktopAutomation.IsDomElementOf(element, entityId)
            || !automation.HasPage(target)))
            return DesktopResultContract.Refuse(DesktopResultContract.NotFound, "批量操作需要页面控件和可用的页面输入通道");

        // Two controls that report the same name, role and stable key are indistinguishable by id: the id is
        // an index, and the index now names one of two equally plausible controls. Acting would be a coin
        // flip, so the refusal asks for a coordinate or a narrower observation instead.
        if (element is { Ambiguous: true } ambiguous)
        {
            return DesktopResultContract.Refuse(DesktopResultContract.AmbiguousTarget,
                $"'{ambiguous.Name}' [{ambiguous.Role}] 在这个窗口里不止一个，控件身份相同，"
                + "elementId 无法说明是哪一个。改用 x/y 坐标点选，或先用 nameContains / roles / offset 观察后再决定");
        }

        var background = pageOnly || (element is not null && DesktopAutomation.IsDomElementOf(element, entityId))
            || automation.DeliversInBackground(entityId);

        // Being in front is necessary before SetFocus, not just before typing: focusing a control in a
        // background window can raise that window, and then the keystroke lands in a window the user was not
        // looking at. Refuse while it is still background; the model can focus the window as its own step.
        if (!background
            && element is not null
            && kind is (ActionKind.KeyPress or ActionKind.TypeText)
            && !target.IsForeground)
        {
            return DesktopResultContract.Refuse(
                DesktopResultContract.PermDenied,
                $"'{target.Label}' 不在前台，输入会打到别的窗口：先对它执行 focus，再重试"
                + (element is null ? string.Empty : $" · 目标 '{element.Name}' [{element.Role}]")
                + (snapped ? " · px/py 卷到了控件邻域，已按控件中心点执行" : string.Empty));
        }

        // The window being in front is not the same as the named control having the caret. Typing into a form
        // whose focus sits in the previous field writes into that field, reports success and leaves the model
        // to discover the misplaced text later. Give the control the focus first, confirm it took it, or refuse
        // with the control that has it now.
        if (!background
            && element is not null
            && kind is (ActionKind.KeyPress or ActionKind.TypeText)
            && !DesktopAutomation.IsDomElementOf(element, entityId))
        {
            if (isEnabled is not null && !isEnabled())
            {
                return DesktopResultContract.Refuse(DesktopResultContract.PolicyDenied, "桌面能力未启用");
            }
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);

            if (automation.EnsureElementFocus(entityId, element.ElementId, element.IdentityDigest, ct) is { } focusRefusal)
            {
                return DesktopResultContract.Refuse(DesktopResultContract.CodeForRefusal(focusRefusal), focusRefusal);
            }
        }

        // Not a refusal: the window is the same window, it just moved or retitled. Reported so the model knows
        // its picture is stale — without spending a step re-observing to find out.
        var drift = DescribeDrift(seenWindow, target);

        // A named control carries its own click point: the model should not have to do geometry, and the point
        // is inside the window by construction. An offset moves it within the control — the only case where
        // "inside" is not enough, because a split button's arrow and its text are one element.
        var resolved = element is null
            ? point
            : Within(element, arguments.Offset);

        // A scroll with no coordinates and no control means "scroll this window": the wheel lands on whoever
        // owns the cursor, so an empty point defaults to the window's centre — the position the model is
        // looking at — rather than being refused.
        if (kind is ActionKind.Scroll && resolved is null)
        {
            resolved = (target.Rect.X + target.Rect.Width / 2, target.Rect.Y + target.Rect.Height / 2);
        }

        // A drag's end named as a control: its centre in the same fresh observation the start came from.
        if (kind == ActionKind.Drag && arguments.ToElementId is { Length: > 0 } toId)
        {
            if (before.FindElement(toId) is not { } seenDestination || seenDestination.WindowId != entityId)
            {
                return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, $"未知的终点控件 '{toId}'：先 desktop_observe");
            }

            var destination = Reresolve(seenDestination, fresh);
            if (RevalidateElement(destination, fresh) is { } staleDestination)
                return DesktopResultContract.Refuse(DesktopResultContract.StaleRef, staleDestination);
            destination = fresh.FindElement(destination.ElementId)!;
            if (destination.Ambiguous || destination.IsOffscreen)
                return DesktopResultContract.Refuse(DesktopResultContract.AmbiguousTarget, "无法确认拖拽终点控件的落点");

            arguments = arguments with { ToX = destination.Centre.X, ToY = destination.Centre.Y };
        }

        var byNode = element is not null && DesktopAutomation.IsDomElementOf(element, entityId)
            && arguments.Offset is null && arguments.ClickCount is null or 1;
        if (Guard(kind, target, resolved, arguments, background, byNode) is { } blocked)
        {
            // The refusal names the control that was resolved, when one was: the model's next decision
            // turns on whether it was aiming at that control — snap or named — not at the window overall.
            // A point-outside refusal also names the nearest interactive control the fresh observation
            // holds, so the model need not re-observe to find where to aim instead.
            var near = element is null && resolved is not null
                ? NearestControl(fresh, entityId, resolved.Value)
                : null;

            return DesktopResultContract.Refuse(
                DesktopResultContract.CodeForRefusal(blocked),
                element is null
                    ? near is null ? blocked : $"{blocked}\n离这个点最近的控件：'{near.Value.Element.Name}' [{near.Value.Element.Role}] "
                        + $"elementId {near.Value.Element.ElementId}，点击点 ({near.Value.Element.Centre.X},{near.Value.Element.Centre.Y})"
                    : $"{blocked} · 目标 '{element.Name}' [{element.Role}]");
        }

        // A control that is below the fold has a click point outside the window, so every containment check
        // would either refuse it for the wrong reason or, worse, pass once the window is tall enough. Scrolling
        // it into view is the action that means "make this reachable", and the control reports the distance.
        if (element is { IsOffscreen: true }
            && !(byNode && kind is ActionKind.LeftClick or ActionKind.TypeText or ActionKind.KeyPress)
            && kind is not (ActionKind.ScrollIntoView or ActionKind.Focus or ActionKind.Media))
        {
            return new ToolResult(
                false,
                $"'{element.Name}' [{element.Role}] 不在可见区域（点击点 ({element.Centre.X},{element.Centre.Y}) 在窗口外）："
                + $"先 desktop_act kind=scrollIntoView elementId={element.ElementId}，滚进视野后再操作");
        }

        var parameters = new ActionParams
        {
            X = resolved?.X ?? 0,
            Y = resolved?.Y ?? 0,
            Within = arguments.Offset is { } offset && element is not null ? offset : null,
            ClickCount = arguments.ClickCount ?? 1,
            ElementId = seenElement?.ElementId,
            ElementIdentity = seenElement?.IdentityDigest,
            VirtualKey = arguments.VirtualKey ?? 0,
            Text = arguments.Text,
            Modifiers = Modifiers(arguments.Modifiers),
            ScrollDelta = arguments.ScrollDelta ?? 0,
            ToX = arguments.ToX ?? 0,
            ToY = arguments.ToY ?? 0,
        };

        if (isEnabled is not null && !isEnabled())
        {
            return DesktopResultContract.Refuse(DesktopResultContract.PolicyDenied, "桌面能力未启用");
        }
        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);

        var actWatch = System.Diagnostics.Stopwatch.StartNew();
        var action = kind == ActionKind.Media
            ? await automation.ActOnMediaAsync(target, fresh.ObsId, mediaAction, element, policy, mutation.ApproveAsync, ct).ConfigureAwait(false)
            : await automation.ActAsync(entityId, kind, parameters, ct, fresh.ObsId, policy, pageOnly).ConfigureAwait(false);
        recordAction?.Invoke(action);
        actWatch.Stop();

        var described = Describe(action, kind, target, element)
            + (snapped ? " · px/py 卷到了控件邻域，已按控件中心点执行" : string.Empty);

        // The state after the action rides along with the result: the server just re-checked this window and
        // has its fresh elements in hand, so the picture and the ids it labels are a matched set by
        // construction. Degradation is deliberately silent — the text result already stands on its own, and
        // a failed save costing the model one desktop_screenshot call must not cost it the action.
        DesktopScreenshotTool.PostActionPicture? post = null;
        if (!action.AlreadySatisfied && WantsPicture(kind, arguments.Feedback, supportsImages, action.GuardPassed, action.PostVerify?.Decision))
        {
            var postElements = fresh.Elements
                .Where(candidate => string.Equals(candidate.WindowId, entityId, StringComparison.Ordinal))
                .ToList();

            post = await DesktopScreenshotTool.RenderAfterActionAsync(
                automation, media, target, postElements, fresh.ObsId, ct).ConfigureAwait(false);
        }

        RecordAct(action, kind, target, element, snapped, post is null ? null : (post.Width, post.Height), actWatch.Elapsed.TotalMilliseconds);

        var contract = DesktopResultContract.Classify(action);
        var header = DesktopResultContract.Header(contract.Code, contract.Delivery, contract.Retry);
        var success = action.GuardPassed && (kind != ActionKind.Media
            || action.AlreadySatisfied || contract.Delivery == DesktopResultContract.DeliveredVerified);

        if (post is null)
        {
            return new ToolResult(
                success,
                header + "\n" + (drift is null ? described : $"{described} · {drift}"));
        }

        var withPicture = described
            + $"\n已附截图 {post.MediaId}（{post.Width}×{post.Height}，动作后画面 @ 屏幕 "
            + $"({post.ScreenRect.X},{post.ScreenRect.Y}) {post.ScreenRect.Width}×{post.ScreenRect.Height}；"
            + "px/py 可直接对它用）"
            + (post.Marks.Count > 0
                ? $"，图上叠标记 {post.Marks.Count} 个"
                : "，图上无标记（该窗口无可寻址控件），坐标沿网格读") + post.Source;
        return new ToolResult(
            success,
            header + "\n" + (drift is null ? withPicture : $"{withPicture} · {drift}"),
            new[] { post.DataUri });
    }

    internal sealed class ReleasableMutation(IDisposable initial) : IDisposable
    {
        private IDisposable? _lease = initial;

        public async Task<bool> ApproveAsync(string arguments, CancellationToken ct)
        {
            Dispose();
            if (!await ToolExecutionAuthorization.ApproveResolvedAsync(arguments, ct).ConfigureAwait(false)) return false;
            _lease = await DesktopMutationLock.AcquireAsync(ct).ConfigureAwait(false);
            return true;
        }

        public void Dispose()
        {
            _lease?.Dispose();
            _lease = null;
        }
    }

    /// <summary>
    /// Writes one act event, when telemetry is wired. The fields are what the result text already says, so
    /// aggregates do not have to parse result strings back. Silent on a null sink and never throws into the
    /// result path.
    /// </summary>
    private void RecordAct(
        DesktopAction action,
        Input.ActionKind kind,
        UiEntity target,
        UiElement? element,
        bool snapped,
        (int Width, int Height)? picture,
        double latencyMs)
    {
        if (automation.Telemetry is not { } sink)
        {
            return;
        }

        try
        {
            sink.Record(new Telemetry.DesktopTelemetryEvent(
                DateTimeOffset.UtcNow,
                "desktop_act",
                Kind: kind.ToString(),
                Target: element?.Name ?? target.Label,
                Ok: action.GuardPassed && action.Injection?.Posted == true,
                Snapped: snapped ? true : (bool?)null,
                Verify: action.PostVerify?.Decision.ToString(),
                MediaWidth: picture?.Width,
                MediaHeight: picture?.Height,
                LatencyMs: latencyMs,
                StopReason: null));
        }
        catch (Exception)
        {
            // Telemetry must not fail the action that fed it.
        }
    }

    /// <summary>
    /// Whether a fresh observation still shows the same window the decision was made on. Returns the reason it
    /// does not, or null when it is safe to act.
    /// <para>
    /// The bar is identity, not immobility: same handle, same process, same process start time, so a recycled
    /// handle is caught. It is <b>not</b> required to have kept its title or its rectangle: a music player
    /// retitles itself on every track, a browser on every tab change, an editor on its dirty marker, and
    /// restoring a minimized window moves it by definition. Treating those as a mismatch would make "act only
    /// on what you saw" mean "you may never act" on exactly the applications the model is pointed at. What did
    /// change is reported by <see cref="DescribeDrift"/>; the coordinates are recomputed from the fresh
    /// rectangle wherever that matters.
    /// </para>
    /// </summary>
    public static string? Revalidate(UiEntity seen, DesktopObservation fresh)
    {
        ArgumentNullException.ThrowIfNull(seen);
        ArgumentNullException.ThrowIfNull(fresh);

        var now = fresh.Find(seen.EntityId);
        if (now is null)
        {
            return $"窗口 '{seen.Label}' 已经不在了：重新 desktop_observe 再决定";
        }

        return now.IdentityDigest == seen.IdentityDigest
            ? null
            : $"句柄 {seen.EntityId} 现在属于别的窗口了（观察时是 {seen.Value ?? "?"}，现在是 {now.Value ?? "?"}）："
                + "重新 desktop_observe 再决定";
    }

    /// <summary>
    /// What moved or retitled since the decision, as a note to keep in the result.
    /// <para>
    /// Deliberately not a refusal. A screen coordinate stays valid as long as it still lands inside the window
    /// it names — which the guard checks against the <i>fresh</i> rectangle — and an element-addressed action
    /// recomputes its click point from the fresh rectangle as well. Saying it out loud lets the model notice
    /// that its picture is stale without spending a step.
    /// </para>
    /// </summary>
    public static string? DescribeDrift(UiEntity seen, UiEntity now)
    {
        ArgumentNullException.ThrowIfNull(seen);
        ArgumentNullException.ThrowIfNull(now);

        var notes = new List<string>(2);

        if (!string.Equals(seen.Label, now.Label, StringComparison.Ordinal))
        {
            notes.Add($"标题从 '{seen.Label}' 变成 '{now.Label}'");
        }

        if (seen.LayoutDigest != now.LayoutDigest)
        {
            notes.Add($"矩形从 ({seen.Rect.X},{seen.Rect.Y}) {seen.Rect.Width}×{seen.Rect.Height} "
                + $"变成 ({now.Rect.X},{now.Rect.Y}) {now.Rect.Width}×{now.Rect.Height}");
        }

        return notes.Count == 0 ? null : $"注意：窗口已变化（{string.Join("；", notes)}）";
    }

    /// <summary>
    /// The control the model meant, in the fresh observation. If the element id still names the same control it is
    /// returned unchanged; if it now names a different one, the control with the same identity is looked up in the
    /// same window and returned when there is exactly one. Otherwise the original comes back and the revalidation
    /// refuses it, which is the right answer for a control that is gone or cannot be told from its twin.
    /// </summary>
    public static UiElement Reresolve(UiElement seen, DesktopObservation fresh)
    {
        ArgumentNullException.ThrowIfNull(seen);
        ArgumentNullException.ThrowIfNull(fresh);

        if (fresh.FindElement(seen.ElementId) is { } at && at.IdentityDigest == seen.IdentityDigest)
        {
            return seen;
        }

        var same = fresh.Elements
            .Where(candidate => candidate.WindowId == seen.WindowId && candidate.IdentityDigest == seen.IdentityDigest)
            .Take(2)
            .ToList();

        return same.Count == 1 ? same[0] : seen;
    }

    /// <summary>
    /// The same check for a named control. Identity is name, role and what the control says it is (see ElementIdentity), not the rectangle: a layout shift moves a
    /// control without replacing it, and the click point is recomputed from the fresh rectangle anyway.
    /// </summary>
    public static string? RevalidateElement(UiElement seen, DesktopObservation fresh)
    {
        ArgumentNullException.ThrowIfNull(seen);
        ArgumentNullException.ThrowIfNull(fresh);

        var now = fresh.FindElement(seen.ElementId);
        if (now is null)
        {
            return $"控件 '{seen.Name}' 已经不在了：重新 desktop_observe 再决定";
        }

        return now.IdentityDigest == seen.IdentityDigest
            ? null
            : $"控件 '{seen.Name}' 与观察时不同（名称或类型变了，现在是 '{now.Name}' [{now.Role}]）："
                + "重新 desktop_observe 再决定";
    }

    /// <summary>
    /// What would make this action land somewhere other than the window it names. Pointer and key input are
    /// global — the OS sends them to a coordinate or to whatever has focus — so without these the model can
    /// type into the user's editor while believing it is talking to another window.
    /// </summary>
    /// <remarks>
    /// A missing point is refused rather than defaulted: the fields arrive from a model, and "no coordinates"
    /// silently becoming (0,0) is a click in the corner of the screen that nobody asked for.
    /// </remarks>
    public static string? Guard(ActionKind kind, UiEntity target, (int X, int Y)? point, DesktopActArguments arguments, bool background = false, bool byNode = false) => kind switch
    {
        // A minimized window's rect is a 160×28 stub at -32000,-32000, so a point "inside" it passes every
        // containment check and still lands in the void. Focus first — that also restores it.
        ActionKind.MovePointer or ActionKind.LeftClick or ActionKind.RightClick or ActionKind.Scroll
            or ActionKind.Drag or ActionKind.DoubleClick
            when target.IsMinimized =>
            $"'{target.Label}' 已最小化（矩形是 -32000 处的占位值）：先用 desktop_window restore 还原并重新观察，再操作",

        ActionKind.MovePointer or ActionKind.LeftClick or ActionKind.RightClick or ActionKind.Scroll
            or ActionKind.DoubleClick when point is null =>
            $"{kind} 需要 elementId 或 x/y（屏幕坐标）",

        ActionKind.ScrollIntoView when arguments.ElementId is not { Length: > 0 } =>
            "scrollIntoView 需要 elementId：滚动到某个控件，由控件自己报距离，不需要猜滚多少",

        ActionKind.Drag when point is null || arguments.ToX is null || arguments.ToY is null =>
            "drag 需要 x/y（起点）+ toX/toY（终点），都是屏幕坐标",

        ActionKind.KeyPress or ActionKind.TypeText when !target.IsForeground && !background =>
            $"'{target.Label}' 不在前台，输入会打到别的窗口：先对它执行 focus",

        ActionKind.MovePointer or ActionKind.LeftClick or ActionKind.RightClick or ActionKind.Scroll
            or ActionKind.DoubleClick
            when !(byNode && kind == ActionKind.LeftClick) && !target.Rect.Contains(point!.Value.X, point.Value.Y) =>
            $"({point!.Value.X},{point.Value.Y}) 不在 '{target.Label}' 的矩形内：坐标是屏幕坐标，会点到别处",

        ActionKind.Drag when !target.Rect.Contains(point!.Value.X, point.Value.Y)
            || !target.Rect.Contains(arguments.ToX!.Value, arguments.ToY!.Value) =>
            $"拖拽的起点或终点不在 '{target.Label}' 的矩形内",

        ActionKind.KeyPress when arguments.VirtualKey is null or 0 => "keyPress 需要 virtualKey",
        ActionKind.TypeText when string.IsNullOrEmpty(arguments.Text) => "typeText 需要 text",
        ActionKind.Scroll when arguments.ScrollDelta is null or 0 => "scroll 需要 scrollDelta",

        ActionKind.LeftClick or ActionKind.DoubleClick
            when arguments.ClickCount is { } count && count is not (1 or 2) =>
            $"clickCount 只能是 1（单击）或 2（双击），收到 {count}",

        _ when arguments.Offset is { } offset && !offset.IsInside =>
            $"offset ({offset.X:0.###},{offset.Y:0.###}) 不在 0..1 之间：它是控件内部的相对位置，超出就不是这个控件了",

        _ when UnknownModifiers(arguments.Modifiers) is { Count: > 0 } unknown =>
            $"修饰键只能是 {string.Join("/", InputInjector.ModifierKeys.Keys)}，不认识：{string.Join("、", unknown)}",

        _ => null,
    };

    /// <summary>
    /// The interactive control whose centre is nearest to the point, inside the named window and within
    /// <see cref="SnapRadius"/>. Static text (a <c>Document</c>) is skipped for the same reason the
    /// screenshot marks skip it: its rectangle is the whole content area, so "snap to its centre" is
    /// "snap to the middle of the document" — a click the caller did not ask for. Offscreen controls are
    /// skipped for the same reason element marks skip them: their rectangle is somewhere else.
    /// </summary>
    public const int SnapRadius = 8;

    public static UiElement? SnapToElement(DesktopObservation fresh, string? entityId, (int X, int Y) at)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (string.IsNullOrWhiteSpace(entityId) || at.X is < -1_000_000 or > 10_000_000)
        {
            return null;
        }

        return fresh.Elements
            .Where(candidate =>
                string.Equals(candidate.WindowId, entityId, StringComparison.Ordinal)
                && !candidate.IsOffscreen
                && candidate.Rect.Width > 0
                && candidate.Rect.Height > 0
                && !string.Equals(candidate.Role, "Document", StringComparison.Ordinal))
            .Select(candidate => (candidate, Distance(candidate.Centre, at)))
            .Where(pair => pair.Item2 <= SnapRadius * SnapRadius)
            .OrderBy(pair => pair.Item2)
            .ThenBy(pair => pair.candidate.ElementId, StringComparer.Ordinal)
            .Select(pair => pair.candidate)
            .FirstOrDefault();
    }

    private static int Distance((int X, int Y) a, (int X, int Y) b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    /// <summary>
    /// The control nearest to a refused point, whatever its distance. The snap path is bounded by the
    /// 8 px radius; this one has no radius because the point was refused — the answer is not "act here"
    /// but "this is what exists near where you aimed", and for that the nearest control is the honest one.
    /// </summary>
    public static (UiElement Element, int Distance)? NearestControl(
        DesktopObservation fresh,
        string? entityId,
        (int X, int Y) at)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return null;
        }

        return fresh.Elements
            .Where(candidate =>
                string.Equals(candidate.WindowId, entityId, StringComparison.Ordinal)
                && !candidate.IsOffscreen
                && candidate.Rect.Width > 0
                && candidate.Rect.Height > 0
                && !string.Equals(candidate.Role, "Document", StringComparison.Ordinal))
            .Select(candidate => (Element: candidate, Distance: Distance(candidate.Centre, at)))
            .OrderBy(pair => pair.Distance)
            .FirstOrDefault() is { Distance: > 0 } found
                ? found
                : null;
    }

    public static (int X, int Y) Within(UiElement element, RelativePoint? offset)
    {
        var at = offset ?? RelativePoint.Centre;
        return (
            element.Rect.X + (int)Math.Round(element.Rect.Width * at.X),
            element.Rect.Y + (int)Math.Round(element.Rect.Height * at.Y));
    }

    /// <summary>
    /// The modifier names a caller wrote, as virtual keys. Names that are not modifiers are refused rather
    /// than passed on: silently dropping a misspelt modifier would send a plain "C" and report a Ctrl+C, and
    /// a name that is a real key ("a") is not a modifier at all.
    /// </summary>
    public static IReadOnlyList<ushort> Modifiers(IReadOnlyList<string>? names)
    {
        if (names is not { Count: > 0 })
        {
            return Array.Empty<ushort>();
        }

        return names
            .Where(name => InputInjector.ModifierKeys.ContainsKey(name ?? string.Empty))
            .Select(name => InputInjector.ModifierKeys[name])
            .ToList();
    }

    /// <summary>Which of the modifier names a caller wrote are not modifiers.</summary>
    public static IReadOnlyList<string> UnknownModifiers(IReadOnlyList<string>? names) =>
        names is not { Count: > 0 }
            ? Array.Empty<string>()
            : names.Where(name => !InputInjector.ModifierKeys.ContainsKey(name ?? string.Empty)).ToList();

    /// <summary>
    /// The refusal for a picture that no longer shows the window where it is. A pixel on the picture maps to
    /// a screen position through the rectangle the picture was taken at; when the window has moved or changed
    /// shape since, that map points somewhere else with no error on either side. Such a picture is refused
    /// outright rather than remapped: remapping is the arithmetic this path exists to keep away from the model.
    /// </summary>
    public static string? StalePicture(PixelRect now, ShownPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);

        if (now == picture.ScreenRect)
        {
            return null;
        }

        return $"媒体里的截图拍摄时窗口在 ({picture.ScreenRect.X},{picture.ScreenRect.Y}) "
            + $"{picture.ScreenRect.Width}×{picture.ScreenRect.Height}，"
            + $"现在在 ({now.X},{now.Y}) {now.Width}×{now.Height}："
            + "这张图的 px/py 已过期（或窗口已改变大小），重新 desktop_screenshot（可用 zoomAt 对准目标点）";
    }

    /// <summary>
    /// A position on the picture the model is looking at, as a screen coordinate — the server does the
    /// arithmetic, from the rectangle the picture was taken at. Two scales, one per axis: a capture cropped
    /// to the visible frame and rescaled to the token budget need not keep the aspect it started with.
    /// Rounding to nearest: both sides of the map are restitutions of a real point, not floorings of a grid.
    /// </summary>
    public static (int X, int Y) MapPicturePoint(ShownPicture picture, int px, int py)
    {
        var scale = picture.Scale;
        return (
            picture.ScreenRect.X + (int)Math.Round(px * scale.X),
            picture.ScreenRect.Y + (int)Math.Round(py * scale.Y));
    }

    /// <summary>
    /// Which window a bare point belongs to. An absolute-coordinate click physically goes to whatever is at
    /// that point, so deriving the window from the point is not a guess — but ambiguity is still refused: with
    /// several windows over one point, the model has to say which it meant.
    /// </summary>
    /// <remarks>
    /// The tie-breaker is the window whose picture the model was last shown: that is the one it was reasoning
    /// about when it worked the coordinates out.
    /// </remarks>
    public static UiEntity? ResolveByPoint(DesktopObservation observation, (int X, int Y)? point, string? lastShownEntityId)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (point is not { } at)
        {
            return null;
        }

        var covering = observation.Entities.Where(entity => entity.Rect.Contains(at.X, at.Y)).ToList();
        if (covering.Count == 1)
        {
            return covering[0];
        }

        return covering.FirstOrDefault(entity =>
            string.Equals(entity.EntityId, lastShownEntityId, StringComparison.Ordinal));
    }

    /// <summary>
    /// The refusal, with the observed windows in it. "Call desktop_observe first" is useless to a model that
    /// has just observed — what it needs is the ids it could have named.
    /// </summary>
    public static string DescribeRefusal(DesktopObservation observation, (int X, int Y)? point)
    {
        ArgumentNullException.ThrowIfNull(observation);

        var why = point is { } at
            ? $"屏幕坐标 ({at.X},{at.Y}) 不落在唯一一个已观察窗口内"
            : "缺少 entityId，也没有 x/y 可以判断目标窗口";

        var windows = string.Join("；", observation.Entities.Take(8).Select(entity =>
            $"{entity.EntityId} '{entity.Label}'（{entity.Value ?? "?"}）@{entity.Rect.X},{entity.Rect.Y} "
            + $"{entity.Rect.Width}×{entity.Rect.Height}"));

        var more = observation.Entities.Count > 8 ? $"；…共 {observation.Entities.Count} 个" : string.Empty;

        return $"{why}：把 entityId 一起传过来。本次观察到：{windows}{more}";
    }

    /// <summary>
    /// The one control called <paramref name="wanted"/>, in <paramref name="entityId"/> (or anywhere when no window
    /// was named). Name matching is exact first, containment second; a role narrows both.
    /// </summary>
    internal static (UiElement? Element, string? Error) ResolveByName(DesktopObservation observation, string? entityId, ElementTarget wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted.Name) && string.IsNullOrWhiteSpace(wanted.Text))
            return (null, "target 需要 name 或 text（控件的名字或可见文本）");

        var name = string.IsNullOrWhiteSpace(wanted.Name) ? wanted.Text : wanted.Name;
        var pool = observation.Elements.Where(element => entityId is not { Length: > 0 } || element.WindowId == entityId);
        var matches = pool.Where(element => wanted.Matches(element, exact: true)).ToList();
        if (matches.Count == 0 && !wanted.Exact)
            matches = pool.Where(element => wanted.Matches(element, exact: false)).ToList();

        if (matches.Count == 1)
        {
            return (matches[0], null);
        }

        if (matches.Count == 0)
        {
            return (null, $"没有叫 '{name}' 的控件" + (entityId is { Length: > 0 } ? $"（窗口 {entityId}）" : string.Empty)
                + "：重新 desktop_observe 看现在有什么");
        }

        var listed = string.Join("；", matches.Take(6).Select(element => $"'{element.Name}' [{element.Role}] elementId {element.ElementId}"));
        return (null, $"叫 '{name}' 的控件不止一个（共 {matches.Count} 个），按 elementId 指定：{listed}");
    }

    /// <summary>
    /// Whether this action's answer carries the post-action picture, and why not when it does not: a refusal
    /// injected nothing, so there is nothing new to see; kinds without a visual consequence walk the pointer
    /// or prepare an aim without changing anything; a caller who said off, or a model that cannot take
    /// pictures, gets no picture at all.
    /// <para>
    /// <c>on-failure</c> narrows the third axis: the picture is only for the result where seeing matters —
    /// the action ran but the verification could not confirm the effect. A verified action does not need
    /// its after-picture.
    /// </para>
    /// </summary>
    internal static bool WantsPicture(
        ActionKind kind,
        string? feedback,
        bool supportsImages,
        bool guardPassed,
        VerifyDecision? verify = null) =>
        guardPassed
        && feedback is not "off"
        && supportsImages
        && kind is not (ActionKind.Focus or ActionKind.MovePointer or ActionKind.ScrollIntoView)
        && (feedback is "auto"
            || verify is VerifyDecision.NoChange or VerifyDecision.Indeterminate);

    /// <summary>
    /// The result, with injection and verification kept apart: they answer different questions, and collapsing
    /// them into one word makes "it clicked" and "nothing visibly happened" look identical.
    /// </summary>
    private static string Describe(DesktopAction action, ActionKind kind, UiEntity target, UiElement? element)
    {
        var who = element is null
            ? $"{target.Label}（{target.Value ?? "?"}）"
            : $"'{element.Name}' [{element.Role}] @ {target.Label}";

        if (!action.GuardPassed)
        {
            return $"未注入：{action.GuardReason} · 目标 {who}";
        }

        if (kind == ActionKind.Media)
        {
            return action.AlreadySatisfied
                ? $"{action.ParamsJson} · 目标已满足 · {who}"
                : $"{action.ParamsJson} · 通道 {action.Method} · {action.Injection?.Detail} · {action.PostVerify?.Reason} · 目标 {who}";
        }

        var viaPattern = action.Injection?.Detail.StartsWith("uia.", StringComparison.Ordinal) == true;

        // The page's debug protocol and the no-activate restore are neither a pattern call nor injected input,
        // and the difference is the one the user cares about: nothing of theirs was touched.
        var viaBackground = action.Injection?.Detail.StartsWith("cdp.", StringComparison.Ordinal) == true
            || action.Injection?.Detail.StartsWith("bg.", StringComparison.Ordinal) == true;
        var injected = action.Injection?.Posted == true
            ? viaPattern ? "已通过界面自动化执行" : viaBackground ? "已在后台执行（没有动你的前台窗口和指针）" : "已发出（Windows 已接收输入，投递结果以下面的校验为准）"
            : $"{(viaPattern ? "自动化调用未能完成" : viaBackground ? "后台执行失败" : "未能发出")}（{action.Injection?.Detail}）";

        // The user's foreground window moved, so it is said out loud rather than left for them to notice.
        var raised = action.Raised ? " · 目标原来被挡住，已把它带到前台" : string.Empty;

        var verified = action.PostVerify?.Decision switch
        {
            VerifyDecision.AnyChange when action.PostVerify.Source is "uia.state" or "dom.state" => "校验：目标控件状态已变化",
            VerifyDecision.AnyChange => "校验：画面已变化",
            VerifyDecision.NoChange when action.PostVerify.Source is "uia.state" or "dom.state" => "校验：目标控件状态无变化（效果未被确认）",
            VerifyDecision.NoChange => action.PostVerify?.IntersectedAreaRatio > 0
                ? "校验：画面变化未达到目标区域的判定阈值（效果未被确认）"
                : "校验：画面无变化（效果未被确认）",
            VerifyDecision.Indeterminate => $"校验：无法判断（{action.PostVerify?.Reason}）",
            _ => "校验：未执行",
        };

        return $"{kind} · {action.Method} · {injected}{raised} · {verified} · 目标 {who}";
    }

    /// <summary>What the model asked for.</summary>
    /// <remarks>
    /// The coordinates are nullable because "absent" and "zero" are different answers: a click with no point
    /// is a malformed call, not a click at the screen corner.
    /// </remarks>
    public sealed record DesktopActArguments(
        string? EntityId,
        string? ElementId,
        string? Kind,
        int? X,
        int? Y,
        int? ToX,
        int? ToY,
        ushort? VirtualKey,
        string? Text,
        int? ScrollDelta,
        IReadOnlyList<string>? Modifiers = null,
        RelativePoint? Offset = null,
        int? ClickCount = null,
        int? Px = null,
        int? Py = null,
        string? MediaId = null,
        string? Feedback = null,
        string? ToElementId = null,
        ElementTarget? Target = null,
        string? MediaAction = null,
        IReadOnlyList<BrowserStep>? Steps = null)
    {
        public static int? BatchCost(string argumentsJson)
        {
            var request = Json.Deserialize<DesktopActArguments>(argumentsJson);
            return request is { IsBatch: true, EntityId: { Length: > 0 } id, Steps: { Count: > 0 } steps }
                && steps.All(step => step is not null && step.ValidFor(id))
                ? steps.Count(step => !step.IsWait) : null;
        }

        internal bool IsBatch => string.Equals(Kind, "Batch", StringComparison.OrdinalIgnoreCase);
    }

    public sealed record BrowserStep(string? Kind, string? ElementId, ElementTarget? Target, string? Text,
        ushort? VirtualKey, IReadOnlyList<string>? Modifiers, int? TimeoutMs)
    {
        internal bool IsWait => string.Equals(Kind, "Wait", StringComparison.OrdinalIgnoreCase);
        internal bool ValidFor(string entityId)
        {
            var prefix = entityId + "#cdp:";
            if (ElementId is not null && (!ElementId.StartsWith(prefix, StringComparison.Ordinal) || ElementId.Length == prefix.Length))
                return false;
            if (Target is not null && string.IsNullOrWhiteSpace(Target.Name) && string.IsNullOrWhiteSpace(Target.Text))
                return false;
            if (UnknownModifiers(Modifiers).Count != 0) return false;
            var named = ElementId is not null || Target is not null;
            if (IsWait) return named;
            if (!Enum.TryParse<ActionKind>(Kind, true, out var kind)) return false;
            return kind switch
            {
                ActionKind.KeyPress => VirtualKey is { } key && CdpInput.KeyOf(key) is not null,
                ActionKind.TypeText => named && !string.IsNullOrEmpty(Text),
                ActionKind.Focus or ActionKind.LeftClick or ActionKind.ScrollIntoView => named,
                _ => false,
            };
        }

        internal DesktopActArguments ToArguments(string id) => new(id, ElementId, Kind, null, null, null, null,
            VirtualKey, Text, null, Modifiers, Target: Target, Feedback: "off");
    }

    /// <summary>A control named by what it is called rather than by an id, for a model that remembers a button's name better than its number.</summary>
    public sealed record ElementTarget(string? Name, string? Role, string? Text = null, bool Exact = false)
    {
        internal bool Matches(UiElement element, bool exact)
        {
            static bool Match(string? value, string? term, bool full) => string.IsNullOrWhiteSpace(term)
                || (full ? string.Equals(value, term, StringComparison.OrdinalIgnoreCase)
                    : value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true);

            return (Match(element.Role, Role, true) || Match(element.DomRole, Role, true))
                && Match(element.Name, Name, exact)
                && Match(element.Text ?? (element.DomRole is null ? element.Name : null), Text, exact);
        }
    }
}
