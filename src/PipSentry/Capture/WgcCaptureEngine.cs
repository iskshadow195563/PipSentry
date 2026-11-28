using System;
using System.Diagnostics;
using PipSentry.Interop;
using PipSentry.Platform;
using SharpDX.Direct3D11;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using SharpDX.Direct3D;
using D3D11Device = SharpDX.Direct3D11.Device;

namespace PipSentry.Capture;

public interface ICaptureEngine : IDisposable
{
    event Action<CapturedFrame>? FrameReady;
    event Action<Exception>? Failed;
    event Action? SourceClosed;
    event Action<int, int>? SourceSizeChanged;

    void Start(WindowInfo source, PixelRect? region, int fps);
    void Start(WindowInfo source, RegionSelection selection, int fps) =>
        Start(source, selection.Resolve(source.Width, source.Height), fps);
    void SetRegion(PixelRect? region);
    void SetSelection(RegionSelection selection) => SetRegion(selection.Region);
    void SetFps(int fps);
    void SetPaused(bool paused);
    void SetCaptureCursor(bool enabled);
    void SetOutputSize(int width, int height);
}

public sealed class WgcCaptureEngine : ICaptureEngine
{
    private readonly object _gate = new();
    private readonly BufferPool _buffers = new();
    private D3D11Device? _d3d;
    private Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice? _device;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private Texture2D? _staging;
    private int _stagingWidth;
    private int _stagingHeight;
    private SizeInt32 _poolSize;
    private RegionSelection _selection;
    private volatile int _fps = 30;
    private long _lastFrameTick;
    private volatile bool _paused;
    private bool _captureCursor;
    private int _outputWidth;
    private int _outputHeight;
    private GpuScaler? _scaler;
    private GpuFramePool? _gpuFrames;
    internal volatile bool UseGpuFrames;
    private readonly System.Collections.Generic.Stack<CapturedFrame> _framePool = new();
    private bool _disposed;

    public event Action<CapturedFrame>? FrameReady;
    public event Action<Exception>? Failed;
    public event Action? SourceClosed;
    public event Action<int, int>? SourceSizeChanged;

    public SizeInt32 SourceSize { get; private set; }

    public void Start(WindowInfo source, PixelRect? region, int fps) => Start(source, new RegionSelection(region), fps);

    public void Start(WindowInfo source, RegionSelection selection, int fps)
    {
        _fps = Math.Clamp(fps, 1, 240);

        _d3d = WgcInterop.CreateD3DDevice();
        _device = WgcInterop.CreateWinRTDevice(_d3d);

        _item = source.IsDisplay
            ? WgcInterop.CreateItemForMonitor(source.Monitor)
            : WgcInterop.CreateItemForWindow(source.Handle);

        SourceSize = _poolSize = _item.Size;
        _selection = selection.WithSourceSizeIfMissing(_poolSize.Width, _poolSize.Height);

        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _device,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            3,
            _poolSize);
        _pool.FrameArrived += OnFrameArrived;

        _item.Closed += OnItemClosed;

        _session = _pool.CreateCaptureSession(_item);
        try
        {
            _session.IsBorderRequired = false;
        }
        catch
        {
        }

        SetCaptureCursor(_captureCursor);

        SourceSizeChanged?.Invoke(SourceSize.Width, SourceSize.Height);
        _session.StartCapture();
    }

    public void SetRegion(PixelRect? region) => SetSelection(new RegionSelection(region));

    public void SetSelection(RegionSelection selection)
    {
        lock (_gate)
        {
            _selection = selection.WithSourceSizeIfMissing(_poolSize.Width, _poolSize.Height);
        }
    }

    public void SetFps(int fps) => _fps = Math.Clamp(fps, 1, 240);

    public void SetPaused(bool paused)
    {
        lock (_gate) _paused = paused;
    }

    /// <summary>Caps the frame handed to the UI; 0 means native size.</summary>
    public void SetOutputSize(int width, int height)
    {
        lock (_gate)
        {
            _outputWidth = width;
            _outputHeight = height;
        }
    }

    public void SetCaptureCursor(bool enabled)
    {
        _captureCursor = enabled;
        if (_session is null) return;
        try
        {
            _session.IsCursorCaptureEnabled = enabled;
        }
        catch
        {
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args) => SourceClosed?.Invoke();

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                SizeInt32 content;
                using (var frame = sender.TryGetNextFrame())
                {
                    if (frame is null) return;
                    content = frame.ContentSize;
                    if (content.Width <= 0 || content.Height <= 0) return;
                    if (content.Width == _poolSize.Width && content.Height == _poolSize.Height)
                    {
                        var now = Stopwatch.GetTimestamp();
                        if (_paused || now - _lastFrameTick < Stopwatch.Frequency / _fps) return;
                        _lastFrameTick = now;
                        PublishFrame(frame);
                        return;
                    }
                }

                // Release the old-size surface before rebuilding the pool. The next frame is complete.
                sender.Recreate(_device, Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 3, content);
                SourceSize = _poolSize = content;
                SourceSizeChanged?.Invoke(content.Width, content.Height);
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
        }
    }

    private void PublishFrame(Direct3D11CaptureFrame frame)
    {
        if (_d3d is null) return;

        using var texture = WgcInterop.GetTexture(frame.Surface);
        var description = texture.Description;
        var frameWidth = (int)description.Width;
        var frameHeight = (int)description.Height;
        if (frameWidth <= 0 || frameHeight <= 0) return;

        var region = _selection.Resolve(frameWidth, frameHeight) ?? new PixelRect(0, 0, frameWidth, frameHeight);

        var (outWidth, outHeight) = CaptureMath.FitOutput(region.Width, region.Height, _outputWidth, _outputHeight);
        var input = texture;
        if (outWidth != region.Width || outHeight != region.Height)
        {
            _scaler ??= new GpuScaler(_d3d);
            if (_scaler.Draw(texture, region, outWidth, outHeight))
            {
                input = _scaler.Output;
                region = new PixelRect(0, 0, outWidth, outHeight);
            }
        }

        var emit = FrameReady;
        if (emit is null) return;
        if (UseGpuFrames)
        {
            _gpuFrames ??= new GpuFramePool(_d3d, _gate);
            emit(_gpuFrames.Copy(input, region));
            return;
        }

        if (_staging is null || _stagingWidth != region.Width || _stagingHeight != region.Height)
        {
            _staging?.Dispose();
            _staging = null;
            _staging = TextureReadback.Create(_d3d, region.Width, region.Height);
            (_stagingWidth, _stagingHeight) = (region.Width, region.Height);
        }
        var context = _d3d.ImmediateContext;
        var box = new ResourceRegion(region.X, region.Y, 0, region.Right, region.Bottom, 1);
        context.CopySubresourceRegion(input, 0, box, _staging, 0);
        var buffer = _buffers.Rent(checked(region.Width * region.Height * 4));
        try { TextureReadback.Read(context, _staging, buffer, region.Width, region.Height); }
        catch { _buffers.Return(buffer); throw; }
        emit(RentFrame(buffer, region.Width, region.Height));
    }

    private CapturedFrame RentFrame(byte[] buffer, int width, int height)
    {
        CapturedFrame frame;
        lock (_framePool)
        {
            frame = _framePool.Count > 0 ? _framePool.Pop() : new CapturedFrame();
        }

        frame.Init(buffer, width, height, Stopwatch.GetTimestamp(), _buffers.Return, ReturnFrame);
        return frame;
    }

    private void ReturnFrame(CapturedFrame frame)
    {
        lock (_framePool)
        {
            if (_framePool.Count < 4) _framePool.Push(frame);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        try
        {
            if (_item is not null) _item.Closed -= OnItemClosed;
            if (_pool is not null) _pool.FrameArrived -= OnFrameArrived;
            _session?.Dispose();
            _pool?.Dispose();
            _item = null;
            lock (_gate)
            {
                _staging?.Dispose();
                _staging = null;
            }
            _gpuFrames?.Dispose();
            _scaler?.Dispose();
            _scaler = null;
            _d3d?.Dispose();
            _d3d = null;
            _device?.Dispose();
            _device = null;
        }
        catch
        {
        }
    }
}
