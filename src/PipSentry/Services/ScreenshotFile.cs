using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace PipSentry.Services;

internal static class ScreenshotFile
{
    public static string Save(BitmapSource image, string directory, DateTime timestamp)
    {
        Directory.CreateDirectory(directory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        var stem = $"PipSentry_{timestamp:yyyyMMdd_HHmmss}";
        for (int index = 0; ; index++)
        {
            var filename = index == 0 ? stem + ".png" : $"{stem}_{index}.png";
            var path = Path.Combine(directory, filename);
            FileStream output;
            try { output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183) { continue; }
            try
            {
                using (output) encoder.Save(output);
                return path;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }
    }
}
