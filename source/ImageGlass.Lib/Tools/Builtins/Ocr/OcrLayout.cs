using ImageGlass.Common.ServiceProviders;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;

namespace ImageGlass.Tools;

internal enum OcrFormat { Smart, Plain, Table, Markdown }

// Find long, continuous changes in brightness on the exact raster sent to OCR.
internal record OcrGrid(double[] Columns, double[] Rows)
{
    internal static OcrGrid Detect(SKImage image)
    {
        using var pixels = image.PeekPixels();
        if (pixels == null) return new([], []);
        var data = pixels.GetPixelSpan<SKColor>();
        int w = image.Width, h = image.Height, stride = pixels.RowBytes / 4;
        var columns = new int[w];
        var rows = new int[h];
        static int Light(SKColor c) => (c.Red + 2 * c.Green + c.Blue) / 4;
        for (int y = 1; y < h; y++)
        for (int x = 1; x < w; x++)
        {
            int i = y * stride + x;
            int v = Light(data[i]);
            if (Math.Abs(v - Light(data[i - 1])) >= 15) columns[x]++;
            if (Math.Abs(v - Light(data[i - stride])) >= 15) rows[y]++;
        }
        return new(Edges(columns, h), Edges(rows, w));
    }

    private static double[] Edges(int[] counts, int span)
    {
        var edges = new List<double>();
        for (int i = 1; i < counts.Length; i++)
        {
            if (counts[i] < span * .5) continue;
            int start = i;
            // Both sides of a thick rule register as edges.
            for (int j = i + 1; j < counts.Length && j <= start + 8; j++)
                if (counts[j] >= span * .5) i = j;
            if (start > 5 && i < counts.Length - 5) edges.Add((start + i) * .5 / counts.Length);
        }
        return edges.ToArray();
    }
}

internal sealed class OcrLayout
{
    private record Run(int Row, int Col, int Start, int End, double X, double Y);
    private readonly List<Run> _runs = [];
    internal List<OcrWord> Words { get; } = [];
    private readonly double _pitch;
    private readonly double _height;
    private readonly bool _table;

    internal OcrLayout(List<OcrWord> words, OcrGrid grid)
    {
        if (words.Count == 0) return;
        var chars = OcrSelection.Characters(words);
        _pitch = Math.Max(.0001, chars.Select(c => c.Bounds.Width).Order().ElementAt(chars.Count / 2));
        _height = Math.Max(.0001, chars.Select(c => c.Bounds.Height).Order().ElementAt(chars.Count / 2));
        // Outer borders should not create empty columns or rows.
        double[] Inside(double[] edges, Func<OcrWord, double> center)
        {
            var min = chars.Min(center);
            var max = chars.Max(center);
            return edges.Where(x => x > min && x < max).Take(128).ToArray();
        }
        var xs = Inside(grid.Columns, c => c.Bounds.Center.X);
        var ys = Inside(grid.Rows, c => c.Bounds.Center.Y);
        var ruled = xs.Length > 0 && ys.Length > 0;
        var parts = new List<List<OcrWord>>();
        foreach (var c in chars)
        {
            var prev = parts.Count == 0 ? default : parts[^1][^1];
            if (parts.Count == 0 || c.Line != prev.Line || c.Bounds.Left - prev.Bounds.Right > 3 * _pitch ||
                xs.Any(x => prev.Bounds.Center.X < x && x <= c.Bounds.Center.X))
                parts.Add([]);
            parts[^1].Add(c);
        }
        var blocks = parts.Select(p => new { Text = p, X = p[0].Bounds.Left, Y = p.Average(c => c.Bounds.Center.Y) })
            .OrderBy(p => p.Y).ToList();
        var bands = new List<double>();
        foreach (var b in blocks)
            if (bands.Count == 0 || b.Y - bands[^1] > _height * .55) bands.Add(b.Y);

        // Borderless tables need repeated, aligned starts on different visual rows.
        int Band(double y)
        {
            int index = bands.BinarySearch(y);
            return index >= 0 ? index : ~index - 1;
        }
        if (xs.Length == 0)
        {
            var starts = new List<double>();
            foreach (var b in blocks.OrderBy(p => p.X))
                if (starts.Count == 0 || b.X - starts[^1] > _pitch * 2) starts.Add(b.X);
            var aligned = starts.Take(128).Where(x => blocks.Where(b => Math.Abs(b.X - x) <= _pitch * 2)
                .Select(b => Band(b.Y)).Distinct().Take(2).Count() >= 2).ToList();
            if (aligned.Count >= 2 && blocks.GroupBy(b => Band(b.Y)).Count(g => g.Count() >= 2) >= 2)
                xs = aligned.Skip(1).Select(x => x - _pitch).ToArray();
        }
        _table = xs.Length > 0;
        int Cell(double[] edges, double v) => edges.Count(x => x < v);
        var ordered = blocks.Select(b => new
        {
            Block = b, Row = ruled ? Cell(ys, b.Y) : Band(b.Y),
            Col = Cell(xs, b.Text[0].Bounds.Center.X)
        }).OrderBy(t => t.Row).ThenBy(t => t.Col).ThenBy(t => Band(t.Block.Y)).ThenBy(t => t.Block.X);
        int line = -1;
        foreach (var item in ordered)
        {
            var b = item.Block;
            int start = Words.Count;
            bool continuation = _runs.Count > 0 && _runs[^1].Row == item.Row &&
                _runs[^1].Col == item.Col && Band(_runs[^1].Y) == Band(b.Y);
            if (!continuation) line++;
            foreach (var c in b.Text)
                Words.Add(c with { Line = line, SpaceBefore = c.SpaceBefore || (continuation && Words.Count == start) });
            _runs.Add(new(item.Row, item.Col, start, Words.Count, b.X, b.Y));
        }
    }

    internal (string Text, string? Html) Format(int start, int end, OcrFormat format)
    {
        if (start >= end) return ("", null);
        if (format == OcrFormat.Plain) return (OcrSelection.GetText(Words, start, end), null);
        var runs = _runs.Where(r => r.End > start && r.Start < end).ToList();
        string Value(Run r) => OcrSelection.GetText(Words, Math.Max(start, r.Start), Math.Min(end, r.End));
        if (!_table && format != OcrFormat.Table)
        {
            var lines = new List<string>();
            double top = runs[0].Y, left = runs.Min(r => r.X);
            foreach (var group in runs.GroupBy(r => r.Row))
            {
                var line = new StringBuilder();
                double right = left;
                if (group.First().Y - top > _height * 1.9) lines.Add("");
                foreach (var r in group)
                {
                    int gap = (int)Math.Round((r.X - right) / _pitch);
                    line.Append(' ', Math.Clamp(gap, line.Length == 0 ? 0 : 1, 100)).Append(Value(r));
                    right = Words[r.End - 1].Bounds.Right;
                }
                lines.Add(line.ToString());
                top = group.First().Y;
            }
            return (string.Join(Environment.NewLine, lines), null);
        }

        int leftCol = runs.Min(r => r.Col), rightCol = runs.Max(r => r.Col);
        if (start == 0 && end == Words.Count) leftCol = 0;
        if (format == OcrFormat.Smart && runs.Count == 1) return (Value(runs[0]), null);
        var rows = new List<string[]>();
        int previous = runs[0].Row - 1;
        foreach (var group in runs.GroupBy(r => r.Row))
        {
            for (int missing = previous + 1; missing < group.Key; missing++)
                rows.Add(Enumerable.Repeat("", rightCol - leftCol + 1).ToArray());
            previous = group.Key;
            var row = new string[rightCol - leftCol + 1];
            Array.Fill(row, "");
            foreach (var cell in group.GroupBy(r => r.Col))
            {
                var value = new StringBuilder();
                double last = -1;
                foreach (var r in cell)
                {
                    if (last >= 0) value.Append(r.Y - last > .55 * _height ? "\n" : " ");
                    value.Append(Value(r));
                    last = r.Y;
                }
                row[cell.Key - leftCol] = value.ToString();
            }
            rows.Add(row);
        }
        if (format == OcrFormat.Markdown)
        {
            var md = rows.Select(row => "| " + string.Join(" | ", row.Select(v =>
                v.Replace("\\", "\\\\").Replace("|", "\\|").Replace("\n", "<br>"))) + " |").ToList();
            md.Insert(1, "| " + string.Join(" | ", rows[0].Select(_ => "---")) + " |");
            return (string.Join(Environment.NewLine, md), null);
        }
        var html = new StringBuilder("<table border=\"1\" style=\"border-collapse:collapse\">");
        foreach (var row in rows)
        {
            html.Append("<tr>");
            foreach (var v in row)
                html.Append("<td>").Append(WebUtility.HtmlEncode(v).Replace("\n", "<br style=\"mso-data-placement:same-cell\">")).Append("</td>");
            html.Append("</tr>");
        }
        var tsv = string.Join(Environment.NewLine, rows.Select(row =>
            string.Join("\t", row.Select(v => v.Replace("\n", " ")))));
        return (tsv, html.Append("</table>").ToString());
    }

    internal static byte[] HtmlBytes(string fragment, bool windows)
    {
        const string before = "<html><head><meta charset=\"utf-8\"></head><body><!--StartFragment-->";
        const string after = "<!--EndFragment--></body></html>";
        string header = "";
        if (windows)
        {
            const string template = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
            int start = string.Format(template, 0, 0, 0, 0).Length;
            int end = start + before.Length + Encoding.UTF8.GetByteCount(fragment);
            header = string.Format(template, start, end + after.Length, start + before.Length, end);
        }
        return Encoding.UTF8.GetBytes(header + before + fragment + after);
    }
}
