using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace Elvi.VisionSuite.Core;

[ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphicsCaptureItemInterop
{
    [PreserveSig] int CreateForWindow(IntPtr hwnd, [In] ref Guid iid, out IntPtr ppv);
    [PreserveSig] int CreateForMonitor(IntPtr hmonitor, [In] ref Guid iid, out IntPtr ppv);
}

[ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDirect3DDxgiInterfaceAccess
{
    [PreserveSig] int GetInterface([In] ref Guid iid, out IntPtr ppObj);
}

public sealed class WindowInfo
{
    public IntPtr Handle { get; set; }
    public string Title { get; set; } = "";
    public bool IsMinimized { get; set; }
    public override string ToString() => $"[0x{Handle:X8}] {(IsMinimized ? "(最小化)" : "")} {Title}";
}

/// <summary>
/// 移植自 Alife.Function.Vision：基于 Windows Graphics Capture (WGC + Direct3D11) 的窗口与全屏截图工具。
/// </summary>
public static class WindowCaptureHelper
{
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_MINIMIZE = 6;

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc cb, IntPtr data);

    [DllImport("d3d11.dll", PreserveSig = false)]
    static extern void CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("api-ms-win-core-winrt-l1-1-0.dll", PreserveSig = false)]
    static extern void RoGetActivationFactory(IntPtr activatableClassId, [In] ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int WindowsDeleteString(IntPtr hstring);

    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);

    private static ID3D11Device? _device;
    private static ID3D11DeviceContext? _context;
    private static IDirect3DDevice? _winRtDevice;
    private static readonly object _initLock = new();

    private static void EnsureDevice()
    {
        if (_device != null) return;
        lock (_initLock)
        {
            if (_device != null) return;

            var featureLevels = new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
            D3D11.D3D11CreateDevice(
                null, DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                featureLevels,
                out _device!, out _, out _context!);

            using IDXGIDevice dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr winRtPtr);
            _winRtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winRtPtr);
            Marshal.Release(winRtPtr);
        }
    }

    public static List<WindowInfo> EnumerateWindows()
    {
        var list = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            list.Add(new WindowInfo
            {
                Handle = hwnd,
                Title = title,
                IsMinimized = IsIconic(hwnd)
            });
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<IntPtr> EnumerateMonitors()
    {
        var list = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hm, _, _, _) =>
        {
            list.Add(hm);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static async Task<Bitmap> CaptureWindowAsync(IntPtr hwnd, int timeoutMs = 5000)
    {
        EnsureDevice();

        bool wasMinimized = IsIconic(hwnd);
        if (wasMinimized)
        {
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            await Task.Delay(200);
        }

        try
        {
            var item = CreateItemForWindow(hwnd);
            return await CaptureItemAsync(item, timeoutMs);
        }
        finally
        {
            if (wasMinimized)
                ShowWindow(hwnd, SW_MINIMIZE);
        }
    }

    public static async Task<Bitmap> CaptureFullscreenAsync(IntPtr hMonitor = default, int timeoutMs = 5000)
    {
        EnsureDevice();

        if (hMonitor == default)
        {
            var monitors = EnumerateMonitors();
            if (monitors.Count == 0) throw new InvalidOperationException("未找到任何显示器");
            hMonitor = monitors[0];
        }

        var item = CreateItemForMonitor(hMonitor);
        return await CaptureItemAsync(item, timeoutMs);
    }

    private static async Task<Bitmap> CaptureItemAsync(GraphicsCaptureItem item, int timeoutMs)
    {
        SizeInt32 size = item.Size;

        using var framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _winRtDevice!,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            size);

        using var session = framePool.CreateCaptureSession(item);
        TrySetSessionProp(session, "IsBorderRequired", false);
        TrySetSessionProp(session, "IsCursorCaptureEnabled", false);

        static void TrySetSessionProp(GraphicsCaptureSession s, string propName, bool value)
        {
            try
            {
                var prop = s.GetType().GetProperty(propName);
                if (prop != null && prop.CanWrite) prop.SetValue(s, value);
            }
            catch { }
        }

        var tcs = new TaskCompletionSource<Direct3D11CaptureFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        framePool.FrameArrived += (pool, _) =>
        {
            if (tcs.Task.IsCompleted) return;
            var f = pool.TryGetNextFrame();
            if (!tcs.TrySetResult(f))
                f?.Dispose();
        };

        session.StartCapture();

        using var cts = new CancellationTokenSource(timeoutMs);
        cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));

        using Direct3D11CaptureFrame? frame = await tcs.Task;
        if (frame == null)
            throw new TimeoutException("WGC 捕获超时，未收到帧");

        return ConvertFrameToBitmap(frame, size);
    }

    private static unsafe Bitmap ConvertFrameToBitmap(Direct3D11CaptureFrame frame, SizeInt32 size)
    {
        IntPtr surfaceAbi = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(frame.Surface);

        Guid dxgiGuid = IID_IDirect3DDxgiInterfaceAccess;
        int hr = Marshal.QueryInterface(surfaceAbi, dxgiGuid, out IntPtr dxgiAccessPtr);
        Marshal.Release(surfaceAbi);
        Marshal.ThrowExceptionForHR(hr);

        var dxgiAccess = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(dxgiAccessPtr);
        Marshal.Release(dxgiAccessPtr);

        Guid texGuid = IID_ID3D11Texture2D;
        hr = dxgiAccess.GetInterface(ref texGuid, out IntPtr texPtr);
        Marshal.ThrowExceptionForHR(hr);

        using ID3D11Texture2D sourceTexture = new ID3D11Texture2D(texPtr);

        Texture2DDescription desc = sourceTexture.Description;
        var stagingDesc = new Texture2DDescription
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = desc.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };
        using ID3D11Texture2D staging = _device!.CreateTexture2D(stagingDesc);
        _context!.CopyResource(staging, sourceTexture);

        MappedSubresource mapped = _context.Map(staging, 0, MapMode.Read);
        try
        {
            Bitmap bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            try
            {
                BitmapData bmpData = bmp.LockBits(
                    new Rectangle(0, 0, bmp.Width, bmp.Height),
                    ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);

                int rowBytes = size.Width * 4;
                for (int y = 0; y < size.Height; y++)
                {
                    void* src = (void*)(mapped.DataPointer + (nint)(y * mapped.RowPitch));
                    void* dst = (void*)(bmpData.Scan0 + (nint)(y * bmpData.Stride));
                    NativeMemory.Copy(src, dst, (nuint)rowBytes);
                }

                bmp.UnlockBits(bmpData);
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }
        finally
        {
            _context.Unmap(staging, 0);
        }
    }

    private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
    {
        var interop = GetCaptureItemInterop();
        Guid itemGuid = IID_IGraphicsCaptureItem;
        int hr = interop.CreateForWindow(hwnd, ref itemGuid, out IntPtr itemPtr);
        Marshal.ThrowExceptionForHR(hr);
        var item = WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);
        return item;
    }

    private static GraphicsCaptureItem CreateItemForMonitor(IntPtr hmonitor)
    {
        var interop = GetCaptureItemInterop();
        Guid itemGuid = IID_IGraphicsCaptureItem;
        int hr = interop.CreateForMonitor(hmonitor, ref itemGuid, out IntPtr itemPtr);
        Marshal.ThrowExceptionForHR(hr);
        var item = WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        Marshal.Release(itemPtr);
        return item;
    }

    private static readonly Lazy<IGraphicsCaptureItemInterop> _interopFactory = new(() =>
    {
        string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(className, className.Length, out IntPtr hString);
        try
        {
            Guid interopGuid = IID_IGraphicsCaptureItemInterop;
            RoGetActivationFactory(hString, ref interopGuid, out IntPtr factoryPtr);
            try
            {
                return (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        finally
        {
            WindowsDeleteString(hString);
        }
    });

    private static IGraphicsCaptureItemInterop GetCaptureItemInterop() => _interopFactory.Value;
}
