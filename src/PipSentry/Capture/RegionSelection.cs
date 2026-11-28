using PipSentry.Interop;

namespace PipSentry.Capture;

/// <summary>A crop in pixels of the frame on which the user selected it.</summary>
public readonly record struct RegionSelection(PixelRect? Region, int SourceWidth = 0, int SourceHeight = 0)
{
    public RegionSelection WithSourceSizeIfMissing(int width, int height) =>
        Region.HasValue && (SourceWidth <= 0 || SourceHeight <= 0) && width > 0 && height > 0
            ? new RegionSelection(Region, width, height)
            : this;

    public PixelRect? Resolve(int width, int height)
    {
        if (Region is not { IsEmpty: false } rect) return null;
        if (width <= 0 || height <= 0) return rect;
        return RegionMath.Scale(rect, SourceWidth, SourceHeight, width, height).Clamp(width, height);
    }
}
