using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PipSentry.Capture;
using D9 = SharpDX.Direct3D9;
using D11 = SharpDX.Direct3D11;

namespace PipSentry.Views;

/// <summary>Shares a D3D11 render target with WPF so overlays, scaling and input stay in the same visual tree.</summary>
internal sealed class GpuImagePresenter : IDisposable
{
    private readonly D9.DeviceEx _displayDevice;
    private readonly D11.Device _device;
    private D11.Texture2D? _shared;
    private D9.Surface? _surface;
    internal GpuFramePool Owner { get; }
    internal D3DImage Image { get; } = new();

    internal GpuImagePresenter(GpuFramePool owner, IntPtr window)
    {
        Owner = owner;
        using var dxgi = owner.Device.QueryInterface<SharpDX.DXGI.Device>();
        using var adapter = dxgi.Adapter;
        using var d3d = new D9.Direct3DEx();
        long luid = adapter.Description.Luid;
        int index = 0;
        while (index < d3d.AdapterCount && d3d.GetAdapterLuid(index) != luid) index++;
        if (index == d3d.AdapterCount) throw new NotSupportedException("No WPF adapter matches the capture device.");
        var parameters = new D9.PresentParameters(1, 1)
        {
            Windowed = true, DeviceWindowHandle = window, SwapEffect = D9.SwapEffect.Discard,
            BackBufferFormat = D9.Format.Unknown, PresentationInterval = D9.PresentInterval.Immediate
        };
        // A paused monitor can outlive its capture engine when hidden.
        _device = owner.Device.QueryInterface<D11.Device>();
        try
        {
            _displayDevice = new D9.DeviceEx(d3d, index, D9.DeviceType.Hardware, window,
                D9.CreateFlags.HardwareVertexProcessing | D9.CreateFlags.Multithreaded | D9.CreateFlags.FpuPreserve, parameters);
        }
        catch { _device.Dispose(); throw; }
    }

    internal bool Present(CapturedFrame frame)
    {
        if (!Image.IsFrontBufferAvailable) throw new InvalidOperationException("WPF front buffer is unavailable.");
        bool writable = Image.TryLock(new Duration(TimeSpan.Zero));
        try
        {
            if (!writable) return false;
            if (_shared is null || Image.PixelWidth != frame.Width || Image.PixelHeight != frame.Height)
                BindSurface(frame.Width, frame.Height);
            lock (Owner.Gate)
            {
                _device.ImmediateContext.CopyResource(frame.Texture, _shared);
                // Submit the D3D11 write before WPF reads the surface on its D3D9Ex device.
                _device.ImmediateContext.Flush();
            }
            Image.AddDirtyRect(new Int32Rect(0, 0, frame.Width, frame.Height));
            return true;
        }
        // D3DImage increments its lock count even when a timed TryLock expires.
        finally { Image.Unlock(); }
    }

    private void BindSurface(int width, int height)
    {
        var handle = IntPtr.Zero;
        using var texture = new D9.Texture(_displayDevice, width, height, 1, D9.Usage.RenderTarget,
            D9.Format.A8R8G8B8, D9.Pool.Default, ref handle);
        var surface = texture.GetSurfaceLevel(0);
        D11.Texture2D? shared = null;
        try
        {
            shared = _device.OpenSharedResource<D11.Texture2D>(handle);
            Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface.NativePointer, true);
        }
        catch
        {
            shared?.Dispose();
            surface.Dispose();
            throw;
        }
        _shared?.Dispose();
        _surface?.Dispose();
        _shared = shared;
        _surface = surface;
    }

    internal BitmapSource? Snapshot()
    {
        if (_shared is null) return null;
        int width = Image.PixelWidth, height = Image.PixelHeight;
        var pixels = new byte[checked(width * height * 4)];
        lock (Owner.Gate)
        {
            using var staging = TextureReadback.Create(_device, width, height);
            _device.ImmediateContext.CopyResource(_shared, staging);
            TextureReadback.Read(_device.ImmediateContext, staging, pixels, width, height);
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    public void Dispose()
    {
        Image.Lock();
        try { Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero); }
        finally
        {
            Image.Unlock();
            _shared?.Dispose();
            _surface?.Dispose();
            _displayDevice.Dispose();
            _device.Dispose();
        }
    }
}
