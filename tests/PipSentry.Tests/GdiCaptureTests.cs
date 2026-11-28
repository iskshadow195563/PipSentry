using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PipSentry.Capture;
using PipSentry.Interop;
using Xunit;

namespace PipSentry.Tests;

public class GdiCaptureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeAndDownscaledReadbacksUseOnlyTheSelectedPixels(bool fastScale)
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
                var frame = reader.CopyRegion(dc, new PixelRect(24, 8, 40, 24), size.Item1, size.Item2, fastScale);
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

    [Fact]
    public void ScalingPrefersQualityAndRecoversAfterPressureOrAnFpsChange()
    {
        var budget = new GdiFrameReader.ScaleBudget();
        var crop = new PixelRect(20, 30, 800, 600);
        var output = (400, 300);
        long period = Stopwatch.Frequency / 30, now = Stopwatch.Frequency;
        void Measure(long cost)
        {
            budget.Observe(now, now + cost, 30);
            now += period;
        }
        Assert.False(budget.UseFast(crop, output, 30, now));
        Measure(period);
        Measure(period / 2);
        Measure(period);
        Measure(period);
        Assert.False(budget.UseFast(crop, output, 30, now));
        Measure(period);
        Assert.True(budget.UseFast(crop, output, 30, now));
        Assert.False(budget.UseFast(crop, output, 30, now + 2 * Stopwatch.Frequency));
        Assert.False(budget.UseFast(crop, output, 15, now));
    }
}
