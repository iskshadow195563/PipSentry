using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PipSentry.Interop;
using PipSentry.Platform;

namespace PipSentry.Capture;

public enum CaptureState
{
    Idle,
    Running,
    Paused,
    Error,
    SourceClosed,
}

public sealed class CaptureController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<ICaptureEngine> _createPrimary;
    private readonly Func<ICaptureEngine> _createFallback;
    private volatile ICaptureEngine? _engine;
    private volatile bool _disposed;
    private readonly object _frameGate = new();
    private CapturedFrame? _pendingFrame;
    private DispatcherOperation? _delivery;
    private volatile bool _gpuOutput;
    private RegionSelection _selection;
    private int _fps;
    private int _outputWidth;
    private int _outputHeight;
    private bool _captureCursor;
    private volatile bool _paused;
    private long _firstBlank, _nextBlankCheck;
    private bool _blankReported;

    public CaptureController(Dispatcher dispatcher)
        : this(dispatcher, () => new WgcCaptureEngine(), () => new GdiCaptureEngine()) { }

    internal CaptureController(Dispatcher dispatcher, bool gpuOutput) : this(dispatcher) => _gpuOutput = gpuOutput;

    internal void DisableGpuOutput()
    {
        _gpuOutput = false;
        if (_engine is WgcCaptureEngine wgc) wgc.UseGpuFrames = false;
        DiscardPending();
    }

    internal CaptureController(Dispatcher dispatcher, Func<ICaptureEngine> createPrimary, Func<ICaptureEngine> createFallback)
    {
        _dispatcher = dispatcher;
        _createPrimary = createPrimary;
        _createFallback = createFallback;
    }

    public event Action<CapturedFrame>? FrameReady;
    public event Action<CaptureState, string?>? StateChanged;
    public event Action<int, int>? SourceSizeChanged;
    public event Action? BlankDetected;

    public CaptureState State { get; private set; } = CaptureState.Idle;
    public bool CompatibilityMode { get; private set; }
    public WindowInfo? Source { get; private set; }
    public int DeliveredFrames;
    public int DroppedFrames;
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }

    public void Start(WindowInfo source, PixelRect? region, int fps) => Start(source, new RegionSelection(region), fps);

    public void Start(WindowInfo source, RegionSelection selection, int fps, bool paused = false)
    {
        Stop();
        Source = source;
        _selection = selection;
        _fps = fps;
        _paused = paused;
        _firstBlank = _nextBlankCheck = 0;
        _blankReported = false;

        try
        {
            Attach(_createPrimary(), source, compatibility: false);
        }
        catch (Exception)
        {
            Attach(_createFallback(), source, compatibility: true);
        }

        SetState(_paused ? CaptureState.Paused : CaptureState.Running, CompatibilityMode ? L.Get("CompatLabel") : null);
    }

    private void Attach(ICaptureEngine engine, WindowInfo source, bool compatibility)
    {
        CompatibilityMode = compatibility;
        _engine = engine;
        if (engine is WgcCaptureEngine wgc) wgc.UseGpuFrames = _gpuOutput;
        engine.FrameReady += frame => OnEngineFrame(engine, frame);
        engine.Failed += error => _dispatcher.BeginInvoke(new Action(() => OnEngineFailed(engine, error)));
        engine.SourceClosed += () => _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_engine == engine) SetState(CaptureState.SourceClosed, L.Get("SourceClosed"));
        }));
        engine.SourceSizeChanged += (w, h) =>
        {
            if (_dispatcher.CheckAccess()) OnSourceSizeChanged(engine, w, h);
            else _dispatcher.BeginInvoke(new Action(() => OnSourceSizeChanged(engine, w, h)));
        };
        try
        {
            engine.SetOutputSize(_outputWidth, _outputHeight);
            engine.SetCaptureCursor(_captureCursor);
            engine.SetPaused(_paused);
            engine.Start(source, _selection, compatibility ? Math.Min(_fps, 30) : _fps);
        }
        catch
        {
            Detach();
            throw;
        }
    }

    private void Detach()
    {
        var previous = _engine;
        _engine = null;
        DiscardPending();
        previous?.Dispose();
    }

    private void CheckBlank(CapturedFrame frame)
    {
        if (BlankDetected is null || _blankReported || frame.Width < 8 || frame.Height < 8) return;
        long now = Stopwatch.GetTimestamp();
        if (now < _nextBlankCheck) return;
        _nextBlankCheck = now + Stopwatch.Frequency / 2;
        var samples = frame.Gpu?.ReadBlankSamples(frame);
        var buffer = samples ?? frame.Buffer;
        int dark = 0;
        for (int row = 0; row < 4; row++)
        {
            int y = frame.Height * (row + 1) / 5;
            for (int col = 0; col < 6; col++)
            {
                int x = frame.Width * (col + 1) / 7;
                int offset = samples is null ? y * frame.Stride + x * 4 : (row * 6 + col) * 4;
                if (buffer[offset] <= 8 && buffer[offset + 1] <= 8 && buffer[offset + 2] <= 8) dark++;
            }
        }
        if (dark < 21) _firstBlank = 0;
        else if (_firstBlank == 0) _firstBlank = now;
        else if (now - _firstBlank >= 30L * Stopwatch.Frequency / Math.Clamp(_fps, 1, 240))
        {
            _blankReported = true;
            BlankDetected.Invoke();
        }
    }

    private void OnSourceSizeChanged(ICaptureEngine engine, int width, int height)
    {
        if (_engine != engine || width <= 0 || height <= 0) return;
        SourceWidth = width;
        SourceHeight = height;
        _selection = _selection.WithSourceSizeIfMissing(width, height);
        SourceSizeChanged?.Invoke(width, height);
    }

    private void OnEngineFrame(ICaptureEngine engine, CapturedFrame frame)
    {
        CapturedFrame? discard;
        lock (_frameGate)
        {
            if (_disposed || _paused || _engine != engine || (frame.Gpu is not null && !_gpuOutput) || _dispatcher.HasShutdownStarted)
            {
                discard = frame;
            }
            else
            {
                discard = _pendingFrame;
                if (discard is not null) Interlocked.Increment(ref DroppedFrames);
                _pendingFrame = frame;
                if (_delivery is null)
                {
                    _delivery = _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(DeliverLatest));
                    _delivery.Aborted += DeliveryAborted;
                    if (_delivery.Status == DispatcherOperationStatus.Aborted)
                    {
                        _delivery = null;
                        _pendingFrame = null;
                        discard = frame;
                    }
                }
            }
        }
        discard?.Release();
    }

    private void DeliverLatest()
    {
        CapturedFrame? frame;
        lock (_frameGate)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
            _delivery = null;
        }
        if (frame is null) return;
        try
        {
            if (_paused || _disposed) return;
            Interlocked.Increment(ref DeliveredFrames);
            try { CheckBlank(frame); }
            catch (SharpDX.SharpDXException) when (frame.Gpu is not null) { DisableGpuOutput(); return; }
            FrameReady?.Invoke(frame);
        }
        finally { frame.Release(); }
    }

    private void DeliveryAborted(object? sender, EventArgs e)
    {
        CapturedFrame? discard;
        lock (_frameGate)
        {
            if (_delivery != sender) return;
            _delivery = null;
            discard = _pendingFrame;
            _pendingFrame = null;
        }
        discard?.Release();
    }

    private void DiscardPending()
    {
        CapturedFrame? discard;
        lock (_frameGate)
        {
            discard = _pendingFrame;
            _pendingFrame = null;
        }
        discard?.Release();
    }

    private void OnEngineFailed(ICaptureEngine engine, Exception exception)
    {
        if (_disposed || _engine != engine || Source is null) return;
        if (!CompatibilityMode)
        {
            try
            {
                Detach();
                Attach(_createFallback(), Source, compatibility: true);
                SetState(_paused ? CaptureState.Paused : CaptureState.Running, L.Get("MsgCompatFallback"));
            }
            catch (Exception ex)
            {
                SetState(CaptureState.Error, ex.Message);
            }
            return;
        }
        SetState(CaptureState.Error, exception.Message);
    }

    public void Pause()
    {
        _paused = true;
        _engine?.SetPaused(true);
        DiscardPending();
        _firstBlank = 0;
        if (State == CaptureState.Running) SetState(CaptureState.Paused, null);
    }

    public void Resume()
    {
        _paused = false;
        _engine?.SetPaused(false);
        if (State == CaptureState.Paused) SetState(CaptureState.Running, null);
    }

    public void SetRegion(PixelRect? region) => SetSelection(new RegionSelection(region));

    public void SetSelection(RegionSelection selection)
    {
        _selection = selection.WithSourceSizeIfMissing(SourceWidth, SourceHeight);
        _engine?.SetSelection(_selection);
    }

    public void SetFps(int fps)
    {
        _fps = fps;
        _engine?.SetFps(CompatibilityMode ? Math.Min(fps, 30) : fps);
    }

    public void SetCaptureCursor(bool enabled)
    {
        _captureCursor = enabled;
        _engine?.SetCaptureCursor(enabled);
    }

    public void SetOutputSize(int width, int height)
    {
        _outputWidth = width;
        _outputHeight = height;
        _engine?.SetOutputSize(width, height);
    }

    public void Stop()
    {
        Detach();
        SourceWidth = SourceHeight = 0;
        Source = null;
        SetState(CaptureState.Idle, null);
    }

    private void SetState(CaptureState state, string? message)
    {
        State = state;
        if (_dispatcher.CheckAccess()) StateChanged?.Invoke(state, message);
        else _dispatcher.BeginInvoke(() => StateChanged?.Invoke(state, message));
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}

public static class SnapshotService
{
    /// <summary>Grabs one frame from the source, preferring Windows.Graphics.Capture.</summary>
    public static async Task<BitmapSource?> GrabAsync(WindowInfo source, int timeoutMs = 2600)
    {
        var completion = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new WgcCaptureEngine();
        int claimed = 0;

        void OnFrame(CapturedFrame frame)
        {
            try
            {
                if (Interlocked.Exchange(ref claimed, 1) == 0)
                    completion.TrySetResult(FrameBitmap.Create(frame));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally { frame.Release(); }
        }

        engine.FrameReady += OnFrame;
        try
        {
            engine.Start(source, null, 60);
            var finished = await Task.WhenAny(completion.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (finished == completion.Task) return await completion.Task.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            engine.FrameReady -= OnFrame;
            engine.Dispose();
        }

        return GdiSnapshot.Grab(source);
    }
}

public static class FrameBitmap
{
    public static BitmapSource Create(CapturedFrame frame)
    {
        var bitmap = BitmapSource.Create(
            frame.Width,
            frame.Height,
            96,
            96,
            System.Windows.Media.PixelFormats.Bgra32,
            null,
            frame.Buffer,
            frame.Stride);
        bitmap.Freeze();
        return bitmap;
    }
}

public static class GdiSnapshot
{
    public static BitmapSource? Grab(WindowInfo source)
    {
        try
        {
            using var reader = new GdiFrameReader();
            var bounds = GdiFrameReader.GetBounds(source, out var window);
            var frame = reader.Read(source, bounds, window, default, 0, 0);
            if (frame is null) return null;
            try { return FrameBitmap.Create(frame); }
            finally { frame.Release(); }
        }
        catch
        {
            return null;
        }
    }
}
