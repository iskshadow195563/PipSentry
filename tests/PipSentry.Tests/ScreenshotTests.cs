using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PipSentry.Services;
using Xunit;

namespace PipSentry.Tests;

public class ScreenshotTests
{
    [Fact]
    public void ConcurrentShotsInOneSecondEachKeepTheirOwnPixels()
    {
        var directory = Directory.CreateTempSubdirectory("PipSentry-shot-");
        try
        {
            var timestamp = new DateTime(2026, 1, 1);
            Parallel.For(0, 4, i =>
            {
                var pixels = new byte[] { (byte)(i + 1), 20, 40, 255 };
                var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
                bitmap.Freeze();
                ScreenshotFile.Save(bitmap, directory.FullName, timestamp);
            });
            var blue = directory.GetFiles("*.png").Select(file =>
            {
                using var stream = file.OpenRead();
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                var pixels = new byte[4];
                frame.CopyPixels(pixels, 4, 0);
                return (int)pixels[0];
            }).OrderBy(x => x).ToArray();
            Assert.Equal(new[] { 1, 2, 3, 4 }, blue);
        }
        finally { directory.Delete(recursive: true); }
    }
}
