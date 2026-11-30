using System.Runtime.InteropServices;
using Partner.Desktop.Perception;
using Partner.Desktop.Windows;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace Partner.Desktop.Capture;

internal static class GraphicsCapture
{
    private static readonly Guid CaptureInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid CaptureItemInterface = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid DxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    internal static async Task<CaptureResult?> TryCaptureAsync(nint handle, WindowIdentity identity, CancellationToken ct)
    {
        using var frameBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        frameBudget.CancelAfter(TimeSpan.FromMilliseconds(850));
        try
        {
            if (!GraphicsCaptureSession.IsSupported()) return null;
            var item = CreateItem(handle);
            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 32 * 1024 * 1024)
                return null;

            var outer = WindowEnumerator.GetOuterBounds(handle);
            using var device = CreateDevice();
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
            using var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            session.StartCapture();

            var token = frameBudget.Token;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var frame = pool.TryGetNextFrame();
                if (frame is null)
                {
                    await Task.Delay(25, token).ConfigureAwait(false);
                    continue;
                }

                if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
                    return null;

                var copy = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
                using var cancellation = token.Register(copy.Cancel);
                // Keep the native surface and the capture slot until the async read has actually completed.
                using var bitmap = await copy.AsTask().ConfigureAwait(false);
                if (bitmap.PixelWidth != size.Width || bitmap.PixelHeight != size.Height) return null;
                var pixels = new byte[size.Width * size.Height * 4];
                var buffer = new global::Windows.Storage.Streams.Buffer((uint)pixels.Length);
                bitmap.CopyToBuffer(buffer);
                buffer.Length = (uint)pixels.Length;
                using var reader = DataReader.FromBuffer(buffer);
                reader.ReadBytes(pixels);

                var result = new CaptureResult
                {
                    Ok = true, Width = size.Width, Height = size.Height, Bgra = pixels, Method = "wgc.window",
                };
                if (size.Width != identity.Width || size.Height != identity.Height)
                {
                    if (size.Width != outer.Width || size.Height != outer.Height) return null;
                    result = GdiScreenCapture.Crop(result, identity.X - outer.Left, identity.Y - outer.Top,
                        identity.Width, identity.Height);
                }

                return result with { ScreenRect = new PixelRect(identity.X, identity.Y, identity.Width, identity.Height) };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or InvalidOperationException or UnauthorizedAccessException
            or NotSupportedException or EntryPointNotFoundException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static GraphicsCaptureItem CreateItem(nint handle)
    {
        const string runtimeClass = "Windows.Graphics.Capture.GraphicsCaptureItem";
        const uint multithreaded = 1;
        Marshal.ThrowExceptionForHR(RoInitialize(multithreaded));
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(runtimeClass, runtimeClass.Length, out var name));
            try
            {
                Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, CaptureInterop, out var factory));
                try
                {
                    var vtable = Marshal.ReadIntPtr(factory);
                    // IGraphicsCaptureItemInterop inherits IUnknown and CreateForWindow is its first method.
                    var create = Marshal.GetDelegateForFunctionPointer<CreateForWindow>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
                    Marshal.ThrowExceptionForHR(create(factory, handle, CaptureItemInterface, out var item));
                    try { return MarshalInterface<GraphicsCaptureItem>.FromAbi(item); }
                    finally { Marshal.Release(item); }
                }
                finally { Marshal.Release(factory); }
            }
            finally { WindowsDeleteString(name); }
        }
        finally { RoUninitialize(); }
    }

    private static IDirect3DDevice CreateDevice()
    {
        const uint hardware = 1;
        const uint bgraSupport = 0x20;
        const uint sdkVersion = 7;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0, sdkVersion, out var device, 0, 0));
        try
        {
            var iid = DxgiDevice;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out var dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable));
                try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                finally { Marshal.Release(inspectable); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally { Marshal.Release(device); }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateForWindow(nint self, nint hwnd, in Guid iid, out nint item);

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string value, int length, out nint result);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint value);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);

    [DllImport("combase.dll")]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll")]
    private static extern void RoUninitialize();

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, nint featureLevel, nint context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
