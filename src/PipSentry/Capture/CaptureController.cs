using System;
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
    private int _pendingFrames;
    private RegionSelection _selection;
    private int _fps;
    private int _outputWidth;
    private int _outputHeight;
    private bool _captureCursor;
    private volatile bool _paused;
    private int _blankStreak;
    private bool _blankReported;

    public CaptureController(Dispatcher dispatcher)
        : this(dispatcher, () => new WgcCaptureEngine(), () => new GdiCaptureEngine()) { }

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
        _blankStreak = 0;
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
        previous?.Dispose();
    }

    /// <summary>Samples a small grid; the frame counts as blank when almost every sample is near black.</summary>
    private static bool LooksBlank(CapturedFrame frame)
    {
        if (frame.Width < 8 || frame.Height < 8) return false;

        var buffer = frame.Buffer;
        var stride = frame.Stride;
        var dark = 0;
        var samples = 0;

        for (var gy = 1; gy <= 4; gy++)
        {
            var y = frame.Height * gy / 5;
            for (var gx = 1; gx <= 6; gx++)
            {
                var x = frame.Width * gx / 7;
                var offset = (y * stride) + (x * 4);
                if (offset + 3 >= buffer.Length) continue;
                samples++;
                if (buffer[offset] <= 8 && buffer[offset + 1] <= 8 && buffer[offset + 2] <= 8) dark++;
            }
        }

        return samples > 0 && dark >= samples * 9 / 10;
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
        if (_disposed || _paused || _engine != engine)
        {
            frame.Release();
            return;
        }

        if (Interlocked.Increment(ref _pendingFrames) > 2)
        {
            Interlocked.Decrement(ref _pendingFrames);
            Interlocked.Increment(ref DroppedFrames);
            frame.Release();
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
            {
                Interlocked.Decrement(ref _pendingFrames);
                if (_disposed || _paused || _engine != engine) { frame.Release(); return; }
                Interlocked.Increment(ref DeliveredFrames);
                try
                {
                    if (!_blankReported && LooksBlank(frame))
                    {
                        if (++_blankStreak >= 30)
                        {
                            _blankReported = true;
                            BlankDetected?.Invoke();
                        }
                    }
                    else if (_blankStreak > 0)
                    {
                        _blankStreak = 0;
                    }

                    FrameReady?.Invoke(frame);
                }
                finally
                {
                    frame.Release();
                }
            }));
        }
        catch
        {
            Interlocked.Decrement(ref _pendingFrames);
            frame.Release();
        }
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
