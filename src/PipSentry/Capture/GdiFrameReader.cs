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

    public static Native.RECT GetBounds(WindowInfo source, out Native.RECT window)
    {
        if (!source.IsDisplay) return ScreenGeometry.GetCaptureBounds(source.Handle, out window);
        window = default;
        return ScreenGeometry.GetMonitorBounds(source.Monitor);
    }

    public CapturedFrame? Read(WindowInfo source, Native.RECT bounds, Native.RECT window, RegionSelection selection,
        int maxWidth, int maxHeight)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        var crop = selection.Resolve(bounds.Width, bounds.Height) ?? new PixelRect(0, 0, bounds.Width, bounds.Height);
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

            return CopyRegion(sourceDc, crop with { X = x, Y = y }, maxWidth, maxHeight);
        }
        finally
        {
            Native.ReleaseDC(hwnd, dc);
        }
    }

    internal CapturedFrame? CopyRegion(IntPtr sourceDc, PixelRect crop, int maxWidth, int maxHeight)
    {
        var (width, height) = CaptureMath.FitOutput(crop.Width, crop.Height, maxWidth, maxHeight);
        _output.Ensure(sourceDc, width, height, readable: true);
        bool copied = width == crop.Width && height == crop.Height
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

    private sealed class Surface : IDisposable
    {
        private IntPtr _bitmap, _previous;
        private int _width, _height;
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
                const int halftone = 4;
                Native.SetStretchBltMode(Dc, halftone);
                Native.SetBrushOrgEx(Dc, 0, 0, IntPtr.Zero);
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

        public void Dispose()
        {
            if (_previous != IntPtr.Zero && _previous != new IntPtr(-1)) Native.SelectObject(Dc, _previous);
            if (_bitmap != IntPtr.Zero) Native.DeleteObject(_bitmap);
            if (Dc != IntPtr.Zero) Native.DeleteDC(Dc);
            _previous = _bitmap = Dc = Bits = IntPtr.Zero;
        }
    }
}
