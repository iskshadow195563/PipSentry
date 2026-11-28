using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PipSentry.Interop;
using PipSentry.Platform;

namespace PipSentry.Capture;

/// <summary>Worker-owned GDI surfaces. Only output-sized pixels cross into managed memory.</summary>
internal sealed class GdiFrameReader : IDisposable
{
    private readonly Surface _window = new();
    private readonly Surface _output = new();
    private readonly BufferPool _buffers = new();
    private readonly ScaleBudget _scaleBudget = new();

    public static Native.RECT GetBounds(WindowInfo source, out Native.RECT window)
    {
        if (!source.IsDisplay) return ScreenGeometry.GetCaptureBounds(source.Handle, out window);
        window = default;
        return ScreenGeometry.GetMonitorBounds(source.Monitor);
    }

    public CapturedFrame? Read(WindowInfo source, Native.RECT bounds, Native.RECT window, RegionSelection selection,
        int maxWidth, int maxHeight, int targetFps = 0)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        var crop = selection.Resolve(bounds.Width, bounds.Height) ?? new PixelRect(0, 0, bounds.Width, bounds.Height);
        long started = Stopwatch.GetTimestamp();
        var output = CaptureMath.FitOutput(crop.Width, crop.Height, maxWidth, maxHeight);
        bool scaling = output != (crop.Width, crop.Height) && targetFps > 0;
        bool fast = scaling && _scaleBudget.UseFast(crop, output, targetFps, started);
        var hwnd = source.IsDisplay ? IntPtr.Zero : source.Handle;
        var dc = source.IsDisplay ? Native.GetDC(hwnd) : Native.GetWindowDC(hwnd);
        if (dc == IntPtr.Zero) return null;
        try
        {
            var sourceDc = dc;
            int x = bounds.Left + crop.X, y = bounds.Top + crop.Y;
            if (!source.IsDisplay)
            {
                _window.Ensure(dc, window.Width, window.Height, readable: false);
                if (Native.PrintWindow(hwnd, _window.Dc, Native.PW_RENDERFULLCONTENT))
                    sourceDc = _window.Dc;
                x -= window.Left;
                y -= window.Top;
            }

            var frame = CopyRegion(sourceDc, crop with { X = x, Y = y }, maxWidth, maxHeight, fast);
            if (frame is not null && scaling && !fast)
                _scaleBudget.Observe(started, Stopwatch.GetTimestamp(), targetFps);
            return frame;
        }
        finally
        {
            Native.ReleaseDC(hwnd, dc);
        }
    }

    internal CapturedFrame? CopyRegion(IntPtr sourceDc, PixelRect crop, int maxWidth, int maxHeight, bool fastScale = false)
    {
        var (width, height) = CaptureMath.FitOutput(crop.Width, crop.Height, maxWidth, maxHeight);
        _output.Ensure(sourceDc, width, height, readable: true);
        bool nativeSize = width == crop.Width && height == crop.Height;
        if (!nativeSize) _output.SetScaleMode(fastScale);
        bool copied = nativeSize
            ? Native.BitBlt(_output.Dc, 0, 0, width, height, sourceDc, crop.X, crop.Y, Native.SRCCOPY)
            : Native.StretchBlt(_output.Dc, 0, 0, width, height, sourceDc, crop.X, crop.Y, crop.Width, crop.Height, Native.SRCCOPY);
        if (!copied || !Native.GdiFlush()) return null;
        int length = checked(width * height * 4);
        byte[] pixels = _buffers.Rent(length);
        Marshal.Copy(_output.Bits, pixels, 0, length);
        // BI_RGB's fourth byte is reserved. WPF and PNG expect opaque BGRA here.
        var colors = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan(0, length));
        for (int i = 0; i < colors.Length; i++) colors[i] |= 0xff000000;
        return new CapturedFrame(pixels, width, height, Stopwatch.GetTimestamp(), _buffers.Return);
    }

    public void Dispose()
    {
        _output.Dispose();
        _window.Dispose();
    }

    // Prefer halftone for text. After three expensive frames, give the cheaper filter
    // two seconds before trying full quality again. Snapshots always use full quality.
    internal sealed class ScaleBudget
    {
        private (int, int, int, int, int) _geometry;
        private long _fastUntil;
        private int _slowFrames;

        internal bool UseFast(PixelRect crop, (int Width, int Height) output, int fps, long now)
        {
            var geometry = (crop.Width, crop.Height, output.Width, output.Height, fps);
            if (_geometry != geometry)
            {
                _geometry = geometry;
                _fastUntil = 0;
                _slowFrames = 0;
            }
            return now < _fastUntil;
        }

        internal void Observe(long started, long ended, int fps)
        {
            if (ended - started < Stopwatch.Frequency * 0.85 / fps) _slowFrames = 0;
            else if (++_slowFrames >= 3)
            {
                _fastUntil = ended + 2 * Stopwatch.Frequency;
                _slowFrames = 0;
            }
        }
    }

    private sealed class Surface : IDisposable
    {
        private IntPtr _bitmap, _previous;
        private int _width, _height;
        private int _scaleMode;
        public IntPtr Dc { get; private set; }
        public IntPtr Bits { get; private set; }

        public void Ensure(IntPtr compatible, int width, int height, bool readable)
        {
            if (_bitmap != IntPtr.Zero && width == _width && height == _height) return;
            Dispose();
            Dc = Native.CreateCompatibleDC(compatible);
            if (Dc == IntPtr.Zero) throw new InvalidOperationException("Could not create the capture DC.");
            if (readable)
            {
                var info = new Native.BITMAPINFO { bmiHeader = new Native.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(), biWidth = width, biHeight = -height,
                    biPlanes = 1, biBitCount = 32, biCompression = Native.BI_RGB
                }};
                _bitmap = Native.CreateDIBSection(compatible, ref info, Native.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
                Bits = bits;
            }
            else
            {
                _bitmap = Native.CreateCompatibleBitmap(compatible, width, height);
            }
            if (_bitmap != IntPtr.Zero) _previous = Native.SelectObject(Dc, _bitmap);
            if (_previous == IntPtr.Zero || _previous == new IntPtr(-1) || (readable && Bits == IntPtr.Zero))
            {
                Dispose();
                throw new InvalidOperationException("Could not create the capture bitmap.");
            }
            _width = width;
            _height = height;
        }

        public void SetScaleMode(bool fast)
        {
            const int colorOnColor = 3, halftone = 4;
            int mode = fast ? colorOnColor : halftone;
            if (_scaleMode == mode) return;
            if (Native.SetStretchBltMode(Dc, mode) == 0) return;
            _scaleMode = mode;
            if (!fast) Native.SetBrushOrgEx(Dc, 0, 0, IntPtr.Zero);
        }

        public void Dispose()
        {
            if (_previous != IntPtr.Zero && _previous != new IntPtr(-1)) Native.SelectObject(Dc, _previous);
            if (_bitmap != IntPtr.Zero) Native.DeleteObject(_bitmap);
            if (Dc != IntPtr.Zero) Native.DeleteDC(Dc);
            _previous = _bitmap = Dc = Bits = IntPtr.Zero;
            _scaleMode = 0;
        }
    }
}
