using System;
using System.Runtime.InteropServices;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace PipSentry.Capture;

internal static class TextureReadback
{
    internal static Texture2D Create(Device device, int width, int height) => new(device, new Texture2DDescription
    {
        Width = width, Height = height, MipLevels = 1, ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Staging, CpuAccessFlags = CpuAccessFlags.Read
    });

    internal static void Read(DeviceContext context, Texture2D staging, byte[] pixels, int width, int height)
    {
        var mapped = context.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
        try
        {
            int stride = checked(width * 4);
            if (stride == mapped.RowPitch)
                Marshal.Copy(mapped.DataPointer, pixels, 0, checked(stride * height));
            else
                for (int y = 0; y < height; y++)
                    Marshal.Copy(mapped.DataPointer + y * mapped.RowPitch, pixels, y * stride, stride);
        }
        finally { context.UnmapSubresource(staging, 0); }
    }
}
