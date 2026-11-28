using System;
using System.Runtime.InteropServices;
using PipSentry.Capture;
using PipSentry.Interop;
using Xunit;

namespace PipSentry.Tests;

public class GdiCaptureTests
{
    [Fact]
    public void NativeAndDownscaledReadbacksUseOnlyTheSelectedPixels()
    {
        var dc = Native.CreateCompatibleDC(IntPtr.Zero);
        var info = new Native.BITMAPINFO { bmiHeader = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(), biWidth = 80, biHeight = -40,
            biPlanes = 1, biBitCount = 32, biCompression = Native.BI_RGB
        }};
        var bitmap = Native.CreateDIBSection(dc, ref info, Native.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        var previous = Native.SelectObject(dc, bitmap);
        try
        {
            Assert.NotEqual(IntPtr.Zero, bits);
            var pattern = new int[80 * 40];
            for (int y = 8; y < 32; y++) Array.Fill(pattern, 0x35c545, y * 80 + 24, 40);
            Marshal.Copy(pattern, 0, bits, pattern.Length);
            using var reader = new GdiFrameReader();
            foreach (var size in new[] { (20, 12), (40, 24), (10, 6), (20, 12) })
            {
                var frame = reader.CopyRegion(dc, new PixelRect(24, 8, 40, 24), size.Item1, size.Item2);
                Assert.NotNull(frame);
                try
                {
                    Assert.Equal(size, (frame!.Width, frame.Height));
                    var pixels = MemoryMarshal.Cast<byte, uint>(frame.Buffer.AsSpan(0, frame.Stride * frame.Height));
                    foreach (var color in pixels) Assert.Equal(0xff35c545u, color);
                }
                finally { frame!.Release(); }
            }
        }
        finally
        {
            Native.SelectObject(dc, previous);
            Native.DeleteObject(bitmap);
            Native.DeleteDC(dc);
        }
    }
}
