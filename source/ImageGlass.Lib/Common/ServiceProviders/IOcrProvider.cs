using System;
using System.Text;
using System.Globalization;
using Avalonia;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ImageGlass.Common.ServiceProviders;

// Bounds are fractions of the processed image, measured from the top left.
public readonly record struct OcrWord(string Text, Rect Bounds, int Line, bool SpaceBefore);

public interface IOcrProvider
{
    Task<List<OcrWord>> RecognizeAsync(byte[] png);
}

internal static class OcrSelection
{
    // Vision may return identical word bounds for every Latin character.
    // Windows returns whole words. Split both into grapheme-sized hit targets.
    internal static List<OcrWord> Characters(List<OcrWord> words)
    {
        var result = new List<OcrWord>();
        for (int i = 0; i < words.Count;)
        {
            var word = words[i++];
            var text = new StringBuilder(word.Text);
            while (i < words.Count && words[i].Line == word.Line &&
                words[i].Bounds == word.Bounds && !words[i].SpaceBefore)
                text.Append(words[i++].Text);

            var value = text.ToString();
            var offsets = StringInfo.ParseCombiningCharacters(value);
            var b = word.Bounds;
            for (int j = 0; j < offsets.Length; j++)
            {
                int end = j + 1 < offsets.Length ? offsets[j + 1] : value.Length;
                double width = b.Width / offsets.Length;
                result.Add(new(value[offsets[j]..end], new(b.X + j * width, b.Y, width, b.Height),
                    word.Line, j == 0 && word.SpaceBefore));
            }
        }
        return result;
    }

    internal static string GetText(List<OcrWord> words, int start, int end)
    {
        var text = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            var word = words[i];
            if (i > start && words[i - 1].Line != word.Line) text.AppendLine();
            else if (i > start && word.SpaceBefore) text.Append(' ');
            text.Append(word.Text);
        }
        return text.ToString();
    }
}
