using System;
using SharpDX.Direct3D11;

namespace PipSentry.Capture;

/// <summary>A borrowed BGRA32 frame. GPU delivery is opt-in for the monitor.</summary>
public sealed class CapturedFrame
{
    private Action<byte[]>? _release;
    private Action<CapturedFrame>? _return;

    internal CapturedFrame()
    {
    }

    internal CapturedFrame(byte[] buffer, int width, int height, long timestamp, Action<byte[]> release)
    {
        Init(buffer, width, height, timestamp, release, null);
    }

    internal CapturedFrame(GpuFramePool owner, Texture2D texture, int width, int height)
    {
        Gpu = owner;
        Texture = texture;
        Width = width;
        Height = height;
    }

    internal GpuFramePool? Gpu { get; }
    internal Texture2D? Texture { get; }

    internal void BorrowTexture(long timestamp, Action<CapturedFrame> returnFrame)
    {
        Timestamp = timestamp;
        _return = returnFrame;
    }

    public byte[] Buffer { get; private set; } = Array.Empty<byte>();
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride => Width * 4;
    public long Timestamp { get; private set; }

    internal void Init(byte[] buffer, int width, int height, long timestamp, Action<byte[]> release, Action<CapturedFrame>? returnFrame)
    {
        Buffer = buffer;
        Width = width;
        Height = height;
        Timestamp = timestamp;
        _release = release;
        _return = returnFrame;
    }

    public void Release()
    {
        var release = _release;
        _release = null;
        var returnFrame = _return;
        _return = null;
        release?.Invoke(Buffer);
        returnFrame?.Invoke(this);
    }
}
