using System;
using System.Diagnostics;
using System.Threading;
using PipSentry.Interop;

namespace PipSentry.Capture;

/// <summary>Fallback when WGC is unavailable.</summary>
public sealed class GdiCaptureEngine : ICaptureEngine
{
    private readonly object _gate = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _paused;
    private int _pauseRevision;
    private volatile int _fps = 15;
    private RegionSelection _selection;
    private int _outputWidth, _outputHeight;
    private int _width, _height;

    public event Action<CapturedFrame>? FrameReady;
    public event Action<Exception>? Failed;
    public event Action? SourceClosed;
    public event Action<int, int>? SourceSizeChanged;

    public void Start(WindowInfo source, PixelRect? region, int fps) => Start(source, new RegionSelection(region), fps);

    public void Start(WindowInfo source, RegionSelection selection, int fps)
    {
        var bounds = GdiFrameReader.GetBounds(source, out _);
        _width = bounds.Width;
        _height = bounds.Height;
        SetSelection(selection);
        SetFps(fps);
        SourceSizeChanged?.Invoke(_width, _height);
        _running = true;
        _thread = new Thread(() => Loop(source)) { IsBackground = true, Name = "PipSentry GDI capture" };
        _thread.Start();
    }

    public void SetRegion(PixelRect? region) => SetSelection(new RegionSelection(region));

    public void SetSelection(RegionSelection selection)
    {
        lock (_gate) _selection = selection.WithSourceSizeIfMissing(_width, _height);
    }

    public void SetFps(int fps)
    {
        lock (_gate) { _fps = Math.Clamp(fps, 1, 60); Monitor.PulseAll(_gate); }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (_paused == paused) return;
            _paused = paused;
            _pauseRevision++;
            Monitor.PulseAll(_gate);
        }
    }
    public void SetCaptureCursor(bool enabled) { }

    public void SetOutputSize(int width, int height)
    {
        lock (_gate) { _outputWidth = width; _outputHeight = height; }
    }

    private void Loop(WindowInfo source)
    {
        using var reader = new GdiFrameReader();
        while (_running)
        {
            var started = Stopwatch.GetTimestamp();
            bool paused = _paused;
            try
            {
                if (!source.IsDisplay && !Native.IsWindow(source.Handle))
                {
                    SourceClosed?.Invoke();
                    break;
                }
                if (!paused) CaptureOnce(source, reader);
            }
            catch (Exception ex)
            {
                if (_running) Failed?.Invoke(ex);
            }

            // Keep detecting source closure while paused without waking at the capture frame rate.
            var delay = paused ? 1000 : (1000.0 / _fps) - Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (_gate)
            {
                if (_running && paused == _paused && delay > 0) Monitor.Wait(_gate, (int)Math.Ceiling(delay));
            }
        }
    }

    private void CaptureOnce(WindowInfo source, GdiFrameReader reader)
    {
        var bounds = GdiFrameReader.GetBounds(source, out var window);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        bool resized;
        RegionSelection selection;
        int maxWidth, maxHeight, revision;
        lock (_gate)
        {
            if (_paused) return;
            revision = _pauseRevision;
            resized = bounds.Width != _width || bounds.Height != _height;
            _width = bounds.Width;
            _height = bounds.Height;
            _selection = _selection.WithSourceSizeIfMissing(_width, _height);
            selection = _selection;
            maxWidth = _outputWidth;
            maxHeight = _outputHeight;
        }
        if (resized) SourceSizeChanged?.Invoke(bounds.Width, bounds.Height);
        var frame = reader.Read(source, bounds, window, selection, maxWidth, maxHeight, _fps);
        if (frame is null) return;
        lock (_gate)
        {
            var handler = FrameReady;
            if (_running && revision == _pauseRevision && handler is not null) handler(frame);
            else frame.Release();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _running = false;
            Monitor.PulseAll(_gate);
        }
        if (_thread != Thread.CurrentThread) _thread?.Join(400);
    }
}
