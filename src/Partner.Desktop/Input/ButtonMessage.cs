using Partner.Desktop.Interop;
using Partner.Desktop.Perception;
using Partner.Desktop.Tools;
using Partner.Desktop.Windows;

namespace Partner.Desktop.Input;

internal static class ButtonMessage
{
    // BM_CLICK asks a standard Win32 push button to send BN_CLICKED to its parent. An inactive dialog may
    // ignore BM_CLICK, so its acknowledgement remains delivery evidence and the caller reads the state.
    private const uint BmClick = 0x00F5;
    private const uint AbortIfHung = 0x0002;
    private const uint ErrorOnExit = 0x0020;

    internal static InjectionResult? TryClick(nint window, UiElement element, CancellationToken ct)
    {
        if (element.Role != "Button" || element.IsOffscreen || element.Ambiguous) return null;
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        if (process == 0) return null;
        nint button = 0;
        var ambiguous = false;
        NativeMethods.EnumChildWindows(window, (child, _) =>
        {
            if (!Matches(child)) return true;
            if (button == 0)
            {
                button = child;
                return true;
            }
            ambiguous = true;
            return false;
        }, 0);

        if (ambiguous)
            return new InjectionResult(false, 0, "win32.ambiguous：多个子窗口匹配控件");
        if (button == 0 || !Matches(button)) return null;
        DesktopMutationLock.ThrowIfCancelledOrUnauthorized(ct);
        var sent = NativeMethods.SendMessageTimeoutW(button, BmClick, 0, 0, AbortIfHung | ErrorOnExit, 300, out _);
        if (sent != 0) return new InjectionResult(true, 0, "win32.bm-click：控件已处理消息");
        var error = (uint)System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return new InjectionResult(false, error, error == 5 ? "win32.denied：系统拒绝发送消息" : "win32.bm-click：控件未确认消息结果")
        {
            Evidence = error == 5 ? DeliveryEvidence.NotDelivered : DeliveryEvidence.Unknown,
        };

        bool Matches(nint child)
        {
            NativeMethods.GetWindowThreadProcessId(child, out var childProcess);
            if (childProcess != process || NativeMethods.GetAncestor(child, NativeMethods.GaRoot) != window
                || !NativeMethods.IsWindowVisible(child) || !NativeMethods.IsWindowEnabled(child)
                || NativeMethods.GetDlgCtrlID(child) <= 0 || WindowEnumerator.GetClass(child) != "Button") return false;

            const int style = -16;
            const int buttonTypeMask = 0x0f;
            var buttonType = (int)(NativeMethods.GetWindowLongPtr(child, style) & buttonTypeMask);
            if (buttonType is not (0 or 1) || !NativeMethods.GetWindowRect(child, out var rect)) return false;
            return element.Name == WindowEnumerator.GetTitle(child)
                && element.Rect == new PixelRect(rect.Left, rect.Top, rect.Width, rect.Height);
        }
    }
}
