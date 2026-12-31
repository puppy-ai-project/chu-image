using ImageGlass.Common.ServiceProviders;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using OcrEngine = Windows.Media.Ocr.OcrEngine;
using Windows.Storage.Streams;

namespace ImageGlass.Win32.Common.ServiceProviders;

internal sealed class Win32OcrProvider : IOcrProvider
{
    public async Task<List<OcrWord>> RecognizeAsync(byte[] png)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new NotSupportedException("Install an OCR language pack");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        var result = await engine.RecognizeAsync(bitmap);
        var words = new List<OcrWord>();
        int index = 0;
        foreach (var line in result.Lines)
        {
            int end = 0;
            foreach (var word in line.Words)
            {
                var b = word.BoundingRect;
                var start = line.Text.IndexOf(word.Text, end, StringComparison.Ordinal);
                words.Add(new(word.Text, new(b.X / bitmap.PixelWidth, b.Y / bitmap.PixelHeight,
                    b.Width / bitmap.PixelWidth, b.Height / bitmap.PixelHeight), index, start > end));
                if (start >= 0) end = start + word.Text.Length;
            }
            index++;
        }
        return words;
    }
}
