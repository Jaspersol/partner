using System.ComponentModel;
using System.Runtime.InteropServices;
using Partner.Desktop.Input;
using Partner.Desktop.Interop;
using Partner.Desktop.Windows;

namespace Partner.Desktop.Tools;

/// <summary>
/// Starting a program without it landing on top of what the user is doing.
/// <para>
/// A window opened by <c>ShellExecute</c> with the default show command activates itself: the user's editor
/// loses the keyboard in the middle of a sentence. This requests a minimized or non-activating launch, then
/// watches for windows owned by the started process and places them without activating them.
/// </para>
/// <para>
/// None of this is a guarantee: "don't activate" is a request the program can ignore. What the settle step
/// reports is what it actually saw and did.
/// </para>
/// </summary>
internal static class BackgroundLaunch
{
    /// <summary>
    /// Starts <paramref name="path"/> with a non-activating show command. Returns the process id, or 0 when the shell
    /// handled the request without handing back a process (it was passed to one already running).
    /// </summary>
    /// <exception cref="Win32Exception">The shell refused to start it.</exception>
    internal static int Start(string path, string? arguments, bool minimized)
    {
        var info = new NativeMethods.ShellExecuteInfo
        {
            Size = Marshal.SizeOf<NativeMethods.ShellExecuteInfo>(),
            Mask = NativeMethods.SeeMaskNoCloseProcess | NativeMethods.SeeMaskFlagNoUi,
            File = path,
            Parameters = string.IsNullOrEmpty(arguments) ? null : arguments,
            Show = minimized ? NativeMethods.SwShowMinNoActive : NativeMethods.SwShowNoActivate,
        };

        if (!NativeMethods.ShellExecuteEx(ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (info.Process == 0)
        {
            return 0;
        }

        try
        {
            return (int)NativeMethods.GetProcessId(info.Process);
        }
        finally
        {
            NativeMethods.CloseHandle(info.Process);
        }
    }

    /// <summary>
    /// The flags that keep a Chromium window rendering while something else is on top of it.
    /// <para>
    /// A window the browser believes is covered stops painting and throttles its timers: its picture goes stale
    /// and its page stops animating, which from outside looks like an application that hung. These two switches
    /// turn that off. They are merged into an existing <c>--disable-features</c> rather than added beside it,
    /// because a repeated switch is not a union — the last one wins and would silently drop the other's list.
    /// </para>
    /// </summary>
    internal static string WithRenderingFlags(string? arguments)
    {
        const string Feature = "CalculateNativeWinOcclusion";
        const string Backgrounding = "--disable-backgrounding-occluded-windows";

        var result = arguments?.Trim() ?? string.Empty;

        if (!result.Contains(Backgrounding, StringComparison.OrdinalIgnoreCase))
        {
            result = $"{result} {Backgrounding}".Trim();
        }

        var existing = System.Text.RegularExpressions.Regex.Match(
            result,
            @"--disable-features=([^\s""]*)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        if (!existing.Success)
        {
            return $"{result} --disable-features={Feature}".Trim();
        }

        var features = existing.Groups[1].Value;
        if (features.Split(',').Contains(Feature, StringComparer.OrdinalIgnoreCase))
        {
            return result;
        }

        var merged = string.IsNullOrEmpty(features) ? Feature : $"{features},{Feature}";
        return result.Remove(existing.Groups[1].Index, existing.Groups[1].Length).Insert(existing.Groups[1].Index, merged);
    }

    /// <summary>
    /// The windows in <paramref name="now"/> that belong to the program that was just started.
    /// <para>
    /// A concurrent launch may belong to the user. Only place new windows whose process matches the shell's
    /// result and started during this launch. Hand-offs to an existing process are left to that application.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<DesktopWindow> LaunchedWindows(Snapshot before, int processId, IEnumerable<DesktopWindow> now) =>
        now.Where(window => MatchesLaunch(window.Handle, window.ProcessId, window.ProcessStartTicks, before, processId))
            .ToList();

    /// <summary>Whether a window belongs to the started program, by its process (see <see cref="LaunchedWindows"/>).</summary>
    private static bool IsLaunched(nint handle, Snapshot before, int processId)
    {
        var pid = WindowEnumerator.ApplicationProcessId(handle);
        return MatchesLaunch(handle, (int)pid, WindowEnumerator.TryGetProcessStartTicks(pid), before, processId);
    }

    private static bool MatchesLaunch(nint handle, int pid, long? started, Snapshot before, int processId) =>
        processId > 0 && pid == processId && started >= before.StartedAtTicks && !before.Windows.Contains(handle);

    /// <summary>
    /// What the user had in front of them before the launch, so it can be given back.
    /// </summary>
    internal sealed record Snapshot(nint Foreground, IReadOnlySet<nint> Windows, long StartedAtTicks)
    {
        internal static Snapshot Take() => new(
            NativeMethods.GetForegroundWindow(),
            WindowEnumerator.List().Select(window => window.Handle).ToHashSet(),
            DateTime.UtcNow.Ticks);
    }

    /// <summary>What the settle step saw and did, for the launch result to say plainly.</summary>
    internal sealed record Outcome(int WindowsSeen, int WindowsPlaced, bool ForegroundRestored, bool ForegroundTaken);

    /// <summary>One last check after the launch and any debug-port wait have both finished.</summary>
    internal static async Task<string?> CheckForegroundAsync(Snapshot before, int processId, bool minimized, CancellationToken ct)
    {
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground == 0 || foreground == before.Foreground || !IsLaunched(foreground, before, processId)
            || NativeMethods.IsIconic(foreground) || NativeMethods.GetForegroundWindow() != foreground)
        {
            return null;
        }

        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        if (!minimized)
        {
            var parked = Park(foreground);
            RestoreForeground(before, processId, foreground, ct);
            var placement = parked ? "已放到最底层" : "未确认已放到最底层";
            var focus = NativeMethods.GetForegroundWindow() == foreground ? "仍在前台" : "已离开前台";
            return $"启动后检查：目标窗口{placement}，{focus}";
        }

        if (NativeMethods.ShowWindowAsync(foreground, NativeMethods.SwShowMinNoActive))
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (IsLaunched(foreground, before, processId) && NativeMethods.IsIconic(foreground))
                    return "启动后检查：目标窗口抢占了前台，已最小化";
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        return "启动后检查：目标窗口抢占了前台，未确认最小化成功";
    }

    /// <summary>
    /// Watches for the launched program's windows for a bounded time, places each according to the request
    /// without activating it, and returns the foreground if the program took it.
    /// <para>
    /// Polled rather than hooked: a window hook needs a message loop of its own and this runs in a service. It
    /// stops once windows have appeared and then stayed quiet for a few polls — a splash screen that is
    /// replaced by the real window is the common case, and each new window is parked as it shows up.
    /// </para>
    /// </summary>
    internal static async Task<Outcome> SettleAsync(Snapshot before, int processId, bool minimized,
        CancellationToken ct, int budgetMs = 5000, int pollMs = 150)
    {
        if (processId == 0) return new Outcome(0, 0, false, false);

        var seen = new HashSet<nint>();
        var parked = 0;
        var taken = false;
        var restored = false;
        var quiet = 0;
        var waited = 0;

        while (waited < budgetMs && !ct.IsCancellationRequested)
        {
            var fresh = LaunchedWindows(before, processId, WindowEnumerator.List())
                .Where(window => !seen.Contains(window.Handle))
                .ToList();

            var foreground = NativeMethods.GetForegroundWindow();
            var launchedInFront = foreground != before.Foreground && foreground != 0
                && IsLaunched(foreground, before, processId);
            foreach (var window in fresh)
            {
                Place(window.Handle);
            }

            // The foreground holder can be an untitled splash window that enumeration skips.
            if (launchedInFront)
            {
                taken = true;
                Place(foreground);
                restored = RestoreForeground(before, processId, foreground, ct);
            }

            quiet = fresh.Count == 0 ? quiet + 1 : 0;
            if (seen.Count > 0 && quiet >= 8)
            {
                break;
            }

            try
            {
                await Task.Delay(pollMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            waited += pollMs;
        }

        var placed = minimized
            ? seen.Count(handle => IsLaunched(handle, before, processId) && NativeMethods.IsIconic(handle))
            : parked;
        return new Outcome(seen.Count, placed, restored, taken);

        void Place(nint handle)
        {
            if (!IsLaunched(handle, before, processId) || !seen.Add(handle)) return;
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            if (minimized)
            {
                if (!NativeMethods.IsIconic(handle))
                    NativeMethods.ShowWindowAsync(handle, NativeMethods.SwShowMinNoActive);
            }
            else if (Park(handle))
            {
                parked++;
            }
        }
    }

    private static bool Park(nint handle) => NativeMethods.SetWindowPos(handle, NativeMethods.HwndBottom, 0, 0, 0, 0,
        NativeMethods.SwpNomove | NativeMethods.SwpNosize | NativeMethods.SwpNoactivate);

    private static bool RestoreForeground(Snapshot before, int processId, nint launched, CancellationToken ct)
    {
        var current = NativeMethods.GetForegroundWindow();
        if (current == launched && IsLaunched(current, before, processId)
            && before.Foreground != 0 && NativeMethods.IsWindow(before.Foreground)
            && !NativeMethods.IsIconic(before.Foreground))
        {
            DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
            new InputInjector().Focus(before.Foreground);
        }

        return NativeMethods.GetForegroundWindow() == before.Foreground;
    }

    /// <summary>The sentence the launch result carries about what happened to the user's screen.</summary>
    internal static string Describe(Outcome outcome, bool minimized)
    {
        if (outcome.WindowsSeen == 0)
            return "后台启动：没有看到新窗口（程序可能还在启动，或由另一个进程打开），窗口状态未确认";

        var placement = minimized ? "已最小化" : "已放到最底层";
        var result = $"后台启动：{outcome.WindowsPlaced}/{outcome.WindowsSeen} 个新窗口{placement}";
        if (!outcome.ForegroundTaken) return result + "；未观察到目标抢占前台";
        return result + (outcome.ForegroundRestored ? "；前台已还给原来的窗口" : "；目标曾抢占前台，未确认已还给原来的窗口");
    }
}
