using System.Runtime.InteropServices;
using Partner.Desktop.Input;
using Partner.Desktop.Interop;
using Partner.Desktop.Perception;
using Partner.Desktop.Windows;

namespace Partner.Desktop.Capture;

public enum CaptureScope { Window, Page, ScreenRegion, Desktop }

public readonly record struct WindowCaptureOptions(bool AllowVisibleScreen, Func<bool>? VisibleScreenStillAllowed = null)
{
    internal bool CanReadVisibleScreen => AllowVisibleScreen && VisibleScreenStillAllowed?.Invoke() != false;
}

/// <summary>A captured frame in BGRA32 (top-down rows).</summary>
public sealed record CaptureResult
{
    public required bool Ok { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required byte[] Bgra { get; init; }

    /// <summary>Which backend produced the pixels (audit / manifest evidence).</summary>
    public required string Method { get; init; }

    public CaptureScope Scope { get; init; } = CaptureScope.Window;

    /// <summary>
    /// Where the frame's top-left pixel sits on the screen. A window capture measures the window's bounds as it
    /// renders, so this is the rectangle the picture is aligned to, and the one the grid and marks drawn on the
    /// picture are expressed in. The observation's rectangle can be stale (the window may have moved between
    /// observation and capture); drawing it over the new pixels would silently shift every coordinate.
    /// </summary>
    public PixelRect? ScreenRect { get; init; }

    public string? Error { get; init; }

    public static CaptureResult Failed(string method, string error) => new()
    {
        Ok = false,
        Width = 0,
        Height = 0,
        Bgra = Array.Empty<byte>(),
        Method = method,
        Error = error,
    };
}

public interface IScreenCapture
{
    Task<CaptureResult> CaptureWindowAsync(nint handle, CancellationToken ct = default);

    Task<CaptureResult> CaptureWindowAsync(nint handle, WindowCaptureOptions options, CancellationToken ct = default) =>
        CaptureWindowAsync(handle, ct);

    Task<CaptureResult> CaptureScreenRegionAsync(int x, int y, int width, int height, CancellationToken ct = default);
}

/// <summary>
/// Window rendering and window DC capture, with visible screen pixels available only as an explicit fallback.
/// </summary>
public sealed class GdiScreenCapture : IScreenCapture
{
    private static readonly SemaphoreSlim Slots = new(2, 2);
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    public Task<CaptureResult> CaptureWindowAsync(nint handle, CancellationToken ct = default) =>
        CaptureWindowAsync(handle, default(WindowCaptureOptions), ct);

    public Task<CaptureResult> CaptureWindowAsync(nint handle, WindowCaptureOptions options, CancellationToken ct = default) =>
        WithBudgetAsync(async token =>
        {
            var identity = WindowEnumerator.IdentityOf(handle);
            var frame = CaptureWindow(handle, options);
            if (identity != WindowEnumerator.IdentityOf(handle))
                return CaptureResult.Failed("capture.stale", "window moved or closed during capture");
            if (!CanFallback(frame)) return frame;
            return await FinishWindowAsync(handle, frame, options, token).ConfigureAwait(false);
        }, ct);

    public Task<CaptureResult> CaptureScreenRegionAsync(int x, int y, int width, int height, CancellationToken ct = default) =>
        WithBudgetAsync(_ => Task.FromResult(CaptureRegion(x, y, width, height)), ct);

    internal static async Task<CaptureResult> WithBudgetAsync(
        Func<CancellationToken, Task<CaptureResult>> capture, CancellationToken ct, TimeSpan? timeLimit = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeLimit ?? Budget);
        try
        {
            await Slots.WaitAsync(budget.Token).ConfigureAwait(false);
            var token = budget.Token;
            var work = Task.Run(async () =>
            {
                try { return await capture(token).ConfigureAwait(false); }
                finally { Slots.Release(); }
            });
            // A native call can fail after the caller's wait timed out. Observe the fault once it finishes.
            _ = work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await work.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CaptureResult.Failed("capture.timeout", "capture exceeded its time budget");
        }
    }

    internal static CaptureResult CaptureWindow(nint handle, WindowCaptureOptions options)
    {
        if (Unavailable(handle) is { } unavailable) return unavailable;

        var probe = WindowProbe.Check(handle);
        if (!probe.Ok)
        {
            return CaptureResult.Failed("gdi.probe", probe.Detail ?? "window is not responding");
        }

        // Before and after: a window that moved, resized or was replaced during the render produces a frame
        // whose pixels belong to a rectangle that no longer exists. Returning it would silently misplace every
        // coordinate taken from it.
        var before = WindowEnumerator.IdentityOf(handle);

        var bounds = WindowEnumerator.GetBounds(handle);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return CaptureResult.Failed("gdi", "window has no visible bounds");
        }

        // PrintWindow renders from the window rectangle's origin, which on Windows 10+ sits a few pixels
        // outside the visible frame (the invisible resize border). Rendering into a visible-frame-sized bitmap
        // would shift every pixel of the picture while the grid and marks stay in visible-frame coordinates.
        // Render at the outer size and crop the invisible border away instead.
        var outer = WindowEnumerator.GetOuterBounds(handle);

        var printed = RenderToBuffer(
            Math.Max(outer.Width, bounds.Width),
            Math.Max(outer.Height, bounds.Height),
            (hdc, bitmap) => NativeMethods.PrintWindow(handle, hdc, NativeMethods.PwRenderFullContent),
            "gdi.printwindow");

        // Bounds are read at the moment of the render, and that reading is the frame's origin: the picture's
        // grid and marks must be drawn in the rectangle the window occupies now, not the observed one.
        var screenRect = new PixelRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);

        var frame = Align(printed);
        if (options.CanReadVisibleScreen && (!frame.Ok || IsUniform(frame)))
        {
            // Window DCs can depend on what is visible. Check (including owned popups) on both sides.
            if (IsVisible(handle, screenRect))
            {
                var dc = NativeMethods.GetWindowDC(handle);
                if (dc != 0)
                {
                    try
                    {
                        var copied = Align(RenderToBuffer(outer.Width, outer.Height,
                            (hdc, _) => NativeMethods.BitBlt(hdc, 0, 0, outer.Width, outer.Height, dc, 0, 0, NativeMethods.Srccopy),
                            "gdi.window-dc"));
                        if (copied.Ok && options.CanReadVisibleScreen && IsVisible(handle, screenRect)
                            && (!frame.Ok || !IsUniform(copied))) frame = copied;
                    }
                    finally { NativeMethods.ReleaseDC(handle, dc); }
                }
            }
        }

        var after = WindowEnumerator.IdentityOf(handle);
        if (before != after)
        {
            return CaptureResult.Failed(
                "capture.stale",
                "窗口在截图期间发生变化（移动、缩放、关闭或被替换）：这张图与窗口位置对不上，已丢弃");
        }

        if (Unavailable(handle) is { } nowUnavailable) return nowUnavailable;

        return frame;

        CaptureResult Align(CaptureResult result) => result.Ok
            ? Crop(result, bounds.Left - outer.Left, bounds.Top - outer.Top, bounds.Width, bounds.Height)
                with { ScreenRect = screenRect }
            : result;
    }

    internal static CaptureResult? Unavailable(nint handle) =>
        handle == 0 || !NativeMethods.IsWindow(handle) || NativeMethods.IsIconic(handle)
            ? CaptureResult.Failed("capture.unavailable", "window is gone or minimized")
            : NativeMethods.GetWindowDisplayAffinity(handle, out var affinity) && affinity != 0
                ? CaptureResult.Failed("capture.unavailable", "window content is protected")
                : null;

    internal static bool CanFallback(CaptureResult frame) => frame.Ok ? IsUniform(frame) :
        frame.Method is not ("capture.unavailable" or "capture.stale" or "gdi.probe");

    internal static async Task<CaptureResult> FinishWindowAsync(
        nint handle, CaptureResult frame, WindowCaptureOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Unavailable(handle) is { } unavailable) return unavailable;
        if (WindowEnumerator.IdentityOf(handle) is not { } identity || frame.ScreenRect is { } rect
            && rect != new PixelRect(identity.X, identity.Y, identity.Width, identity.Height))
            return CaptureResult.Failed("capture.stale", "window moved or closed during capture");

        var graphics = await GraphicsCapture.TryCaptureAsync(handle, identity, ct).ConfigureAwait(false);
        if (identity != WindowEnumerator.IdentityOf(handle))
            return CaptureResult.Failed("capture.stale", "window moved or closed during capture");
        if (Unavailable(handle) is { } nowUnavailable) return nowUnavailable;
        if (graphics is { Ok: true } && (!frame.Ok || !IsUniform(graphics))) return graphics;
        if (frame.Ok || !options.CanReadVisibleScreen) return frame;

        ct.ThrowIfCancellationRequested();
        var bounds = new PixelRect(identity.X, identity.Y, identity.Width, identity.Height);
        if (!IsVisible(handle, bounds) || !options.CanReadVisibleScreen)
            return CaptureResult.Failed("capture.unavailable", "target is not fully visible on screen");
        var visible = CaptureRegion(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        return identity == WindowEnumerator.IdentityOf(handle) && IsVisible(handle, bounds) && Unavailable(handle) is null
            && options.CanReadVisibleScreen
            ? visible with { Scope = CaptureScope.Window }
            : CaptureResult.Failed("capture.stale", "target visibility changed during capture");
    }

    internal static bool IsVisible(nint handle, PixelRect rect)
    {
        if (rect.IsEmpty || NativeMethods.IsIconic(handle) || !NativeMethods.IsWindowVisible(handle)) return false;
        var desktop = VirtualDesktop.Current();
        if (!desktop.Contains(rect.X, rect.Y) || !desktop.Contains(rect.X + rect.Width - 1, rect.Y + rect.Height - 1))
            return false;

        var reachedTarget = false;
        var enumerated = NativeMethods.EnumWindows((candidate, _) =>
        {
            if (candidate == handle)
            {
                reachedTarget = true;
                return false;
            }
            if (!NativeMethods.IsWindowVisible(candidate) || NativeMethods.IsIconic(candidate)
                || WindowEnumerator.IsCloaked(candidate)) return true;
            var bounds = WindowEnumerator.GetBounds(candidate);
            return rect.Intersect(new PixelRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height)).IsEmpty;
        }, 0);
        return !enumerated && reachedTarget && !WindowEnumerator.IsCloaked(handle) && IsOnMonitor(rect)
            && HitTest.At(rect.X, rect.Y).Handle == handle
            && HitTest.At(rect.X + rect.Width - 1, rect.Y + rect.Height - 1).Handle == handle;
    }

    private static bool IsOnMonitor(PixelRect rect)
    {
        // For a visible-screen fallback, require one display to contain the whole rectangle. The virtual
        // desktop's bounding box can contain gaps when monitors are arranged at different heights.
        var covered = false;
        NativeMethods.EnumDisplayMonitors(0, 0, (nint _, nint _, in NativeMethods.Rect bounds, nint _) =>
        {
            if (rect.X < bounds.Left || rect.Y < bounds.Top || rect.X + rect.Width > bounds.Right
                || rect.Y + rect.Height > bounds.Bottom) return true;
            covered = true;
            return false;
        }, 0);
        return covered;
    }

    private static bool IsUniform(CaptureResult frame) => frame.Width >= 8 && frame.Height >= 8
        && CdpAssistedCapture.LooksBlank(frame, new PixelRect(0, 0, frame.Width, frame.Height),
            new PixelRect(0, 0, frame.Width, frame.Height));

    /// <summary>
    /// Cuts the visible frame out of a window-rectangle-sized render, so the picture's origin matches the
    /// origin every other part of the pipeline uses.
    /// </summary>
    internal static CaptureResult Crop(CaptureResult frame, int x, int y, int width, int height)
    {
        if (x == 0 && y == 0 && width == frame.Width && height == frame.Height)
        {
            return frame;
        }

        if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > frame.Width || y + height > frame.Height)
        {
            // Refused rather than shrunk or returned misaligned: a picture whose pixels do not match its
            // rectangle is exactly the failure this crop exists to prevent.
            return CaptureResult.Failed(
                frame.Method,
                $"the render does not contain the visible frame ({x},{y} {width}x{height} of {frame.Width}x{frame.Height})");
        }

        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            Array.Copy(frame.Bgra, (((y + row) * frame.Width) + x) * 4, pixels, row * width * 4, width * 4);
        }

        return frame with { Width = width, Height = height, Bgra = pixels };
    }

    private static CaptureResult CaptureRegion(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return CaptureResult.Failed("gdi.bitblt", "region has no area");
        }

        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0)
        {
            return CaptureResult.Failed("gdi.bitblt", "GetDC failed");
        }

        try
        {
            return RenderToBuffer(
                width,
                height,
                (hdc, _) => NativeMethods.BitBlt(hdc, 0, 0, width, height, screenDc, x, y, NativeMethods.Srccopy),
                "gdi.bitblt") with { Scope = CaptureScope.ScreenRegion, ScreenRect = new PixelRect(x, y, width, height) };
        }
        finally
        {
            NativeMethods.ReleaseDC(0, screenDc);
        }
    }

    private static CaptureResult RenderToBuffer(int width, int height, Func<nint, nint, bool> render, string method)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 32 * 1024 * 1024)
            return CaptureResult.Failed(method, "capture dimensions exceed bounds");

        var screenDc = NativeMethods.GetDC(0);
        if (screenDc == 0)
        {
            return CaptureResult.Failed(method, "GetDC failed");
        }

        nint memoryDc = 0;
        nint bitmap = 0;
        nint previous = 0;

        try
        {
            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memoryDc == 0)
            {
                return CaptureResult.Failed(method, "CreateCompatibleDC failed");
            }

            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (bitmap == 0)
            {
                return CaptureResult.Failed(method, "CreateCompatibleBitmap failed");
            }

            previous = NativeMethods.SelectObject(memoryDc, bitmap);
            if (previous == 0 || previous == -1) return CaptureResult.Failed(method, "SelectObject failed");
            if (!render(memoryDc, bitmap))
            {
                return CaptureResult.Failed(method, "render call returned false");
            }

            var stride = width * 4;
            var buffer = new byte[stride * height];

            var info = new NativeMethods.BitmapInfo
            {
                Header = new NativeMethods.BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                    Width = width,
                    // Negative height requests a top-down DIB, so row 0 is the top of the image.
                    Height = -height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = NativeMethods.BiRgb,
                    SizeImage = (uint)buffer.Length,
                },
            };

            NativeMethods.SelectObject(memoryDc, previous);
            previous = 0;
            var scanned = NativeMethods.GetDIBits(
                memoryDc, bitmap, 0, (uint)height, buffer, ref info, NativeMethods.DibRgbColors);

            if (scanned != height)
            {
                return CaptureResult.Failed(method, "GetDIBits failed");
            }

            return new CaptureResult
            {
                Ok = true,
                Width = width,
                Height = height,
                Bgra = buffer,
                Method = method,
            };
        }
        finally
        {
            if (previous != 0 && previous != -1 && memoryDc != 0)
            {
                NativeMethods.SelectObject(memoryDc, previous);
            }

            if (bitmap != 0)
            {
                NativeMethods.DeleteObject(bitmap);
            }

            if (memoryDc != 0)
            {
                NativeMethods.DeleteDC(memoryDc);
            }

            NativeMethods.ReleaseDC(0, screenDc);
        }
    }
}
