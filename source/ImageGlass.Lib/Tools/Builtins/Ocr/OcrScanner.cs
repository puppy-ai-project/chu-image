using ImageGlass.Common.ServiceProviders;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ImageGlass.Tools;

internal static class OcrScanner
{
    internal static async Task<OcrLayout> ScanAsync(SKImage image, IOcrProvider provider, CancellationToken token)
    {
        bool vertical = image.Height >= image.Width;
        int length = Math.Max(image.Width, image.Height);
        int breadth = Math.Min(image.Width, image.Height);
        // Keep long screenshots legible without allocating a full-resolution copy.
        int count = length > 3000 && length > breadth * 1.8
            ? Math.Clamp((int)Math.Ceiling(length / Math.Max(2000d, breadth)), 2, 32) : 1;
        var full = SKRect.Create(image.Width, image.Height);
        OcrGrid grid;
        using (var overview = Raster(image, full, 4096))
        {
            grid = OcrGrid.Detect(overview);
            if (count == 1)
                return new(await provider.RecognizeAsync(Encode(overview)), grid);
        }

        var words = new List<OcrWord>();
        int nextLine = 0;
        for (int n = 0; n < count; n++)
        {
            token.ThrowIfCancellationRequested();
            double start = (double)n / count, end = (double)(n + 1) / count;
            double lo = Math.Max(0, start - .06 / count), hi = Math.Min(1, end + .06 / count);
            var region = vertical
                ? new SKRect(0, (float)(lo * length), breadth, (float)(hi * length))
                : new SKRect((float)(lo * length), 0, (float)(hi * length), breadth);
            using var tile = Raster(image, region, 2400);
            var result = await provider.RecognizeAsync(Encode(tile));
            int previous = -1;
            bool keep = false;
            foreach (var word in result)
            {
                var b = word.Bounds;
                // Assign overlapping lines to one tile. Horizontal splits use each
                // word's center because the seam may cut through a line of text.
                if (!vertical || word.Line != previous)
                {
                    double center = lo + (vertical ? b.Center.Y : b.Center.X) * (hi - lo);
                    keep = center >= start && center < end;
                }
                if (previous != word.Line) nextLine++;
                previous = word.Line;
                if (!keep) continue;
                words.Add(word with
                {
                    Line = nextLine,
                    Bounds = vertical
                        ? new(b.X, lo + b.Y * (hi - lo), b.Width, b.Height * (hi - lo))
                        : new(lo + b.X * (hi - lo), b.Y, b.Width * (hi - lo), b.Height)
                });
            }
        }
        token.ThrowIfCancellationRequested();
        return new(words, grid);
    }

    private static SKImage Raster(SKImage image, SKRect region, int limit)
    {
        double scale = Math.Min(1, limit / Math.Max(region.Width, region.Height));
        int w = Math.Max(1, (int)(region.Width * scale)), h = Math.Max(1, (int)(region.Height * scale));
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.DrawImage(image, region, SKRect.Create(w, h), new SKSamplingOptions(SKFilterMode.Linear));
        return surface.Snapshot();
    }

    private static byte[] Encode(SKImage image)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
