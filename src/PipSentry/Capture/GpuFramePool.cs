using System;
using System.Collections.Generic;
using System.Diagnostics;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace PipSentry.Capture;

/// <summary>Owns copies of WGC surfaces so the capture frame can immediately return to the WinRT pool.</summary>
internal sealed class GpuFramePool : IDisposable
{
    private readonly Stack<CapturedFrame> _free = new();
    private readonly Action<CapturedFrame> _giveBack;
    private Texture2D? _samples;
    private readonly byte[] _samplePixels = new byte[6 * 4 * 4];
    private int _width, _height;
    private bool _disposed;
    internal Device Device { get; }
    internal object Gate { get; }

    internal GpuFramePool(Device device, object gate)
    {
        Device = device;
        Gate = gate;
        _giveBack = Return;
    }

    // Called under the capture device's immediate-context lock.
    internal CapturedFrame Copy(Texture2D source, PixelRect crop)
    {
        if ((_width, _height) != (crop.Width, crop.Height))
        {
            Clear();
            (_width, _height) = (crop.Width, crop.Height);
        }
        if (!_free.TryPop(out var frame))
        {
            var texture = new Texture2D(Device, new Texture2DDescription
            {
                Width = _width, Height = _height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default
            });
            frame = new CapturedFrame(this, texture, _width, _height);
        }
        frame.BorrowTexture(Stopwatch.GetTimestamp(), _giveBack);
        try
        {
            var region = new ResourceRegion(crop.X, crop.Y, 0, crop.Right, crop.Bottom, 1);
            Device.ImmediateContext.CopySubresourceRegion(source, 0, region, frame.Texture, 0);
            return frame;
        }
        catch
        {
            frame.Release();
            throw;
        }
    }

    internal byte[] ReadBlankSamples(CapturedFrame frame)
    {
        lock (Gate)
        {
            _samples ??= TextureReadback.Create(Device, 6, 4);
            var context = Device.ImmediateContext;
            for (int row = 0; row < 4; row++)
            {
                int y = frame.Height * (row + 1) / 5;
                for (int col = 0; col < 6; col++)
                {
                    int x = frame.Width * (col + 1) / 7;
                    var pixel = new ResourceRegion(x, y, 0, x + 1, y + 1, 1);
                    context.CopySubresourceRegion(frame.Texture, 0, pixel, _samples, 0, col, row);
                }
            }
            TextureReadback.Read(context, _samples, _samplePixels, 6, 4);
            return _samplePixels;
        }
    }

    private void Return(CapturedFrame frame)
    {
        lock (Gate)
        {
            if (!_disposed && frame.Width == _width && frame.Height == _height && _free.Count < 3)
                _free.Push(frame);
            else
                frame.Texture!.Dispose();
        }
    }

    private void Clear()
    {
        while (_free.TryPop(out var frame)) frame.Texture!.Dispose();
    }

    public void Dispose()
    {
        lock (Gate)
        {
            _disposed = true;
            Clear();
            _samples?.Dispose();
        }
    }
}
