/*
ImageGlass - A Fast, Seamless Photo Viewer
Copyright (C) 2010 - 2026 DUONG DIEU PHAP
Project homepage: https://imageglass.org

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ImageGlass.Common;
using ImageGlass.Common.Localization;
using ImageGlass.Common.ServiceProviders;
using ImageGlass.Common.Types;
using ImageGlass.UI;
using ImageGlass.UI.Viewer;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

namespace ImageGlass.Tools;

/// <summary>
/// 现代化文字识别（OCR）底部工作台控件：
/// 支持画布字符级直接划选（I-Beam 光标 + 逐字拖选 + 双击选行）、柔和圆角文字标注、
/// 文本输出格式切换、下方预览区直接划选复制、失败重试与复制成功视觉反馈。
/// </summary>
public sealed partial class OcrTool : PhControl, IToolControl
{
    public const string Id = "Tool_Ocr";
    public string ToolId => Id;
    public string ToolName => Core.Lang[LangId.Menu_MnuOcr];
    public bool HasSettingsUI => false;
    public object? Settings => null;
    public ViewerControl Viewer { get; set; } = null!;
    public bool CanRetry { get; private set; }

    // 画布选中高亮画刷（未选中时不叠加任何装饰，保持图片原貌）
    private static readonly IBrush SelectedFill = new SolidColorBrush(Color.FromArgb(92, 56, 189, 248));
    private static readonly IPen SelectedBorder = new Pen(new SolidColorBrush(Color.FromArgb(215, 96, 165, 250)), 1.25);
    private static readonly Cursor TextCursor = new(StandardCursorType.Ibeam);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1800) };

    private SKImageRef? _source;
    private List<OcrWord> _words = [];
    private string _allRecognizedText = string.Empty;
    private int _lineCount;
    private int _anchorIndex = -1;
    private int _focusIndex = -1;
    private bool _dragging;
    private bool _busy;
    private bool _initialized;
    private bool _previewExpanded = true;
    private bool _showingCopiedToast;
    private int _formatIndex; // 0: 原文换行, 1: 合并为单行

    private bool HasWordSelection => _anchorIndex >= 0 && _focusIndex >= 0 && _words.Count > 0;
    private int SelectionStart => Math.Min(_anchorIndex, _focusIndex);
    private int SelectionEndExclusive => Math.Max(_anchorIndex, _focusIndex) + 1;

    private static bool IsZh =>
        Core.Lang.FilePath.Contains("Chinese", StringComparison.OrdinalIgnoreCase);

    private static string T(string zh, string en) => IsZh ? zh : en;


    public OcrTool()
    {
        InitializeComponent();
        PopulateFormatOptions();

        _timer.Tick += (_, _) => Refresh();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _showingCopiedToast = false;
            UpdateStatusVisuals();
        };

        AttachedToVisualTree += (_, _) =>
        {
            ApplyLocalizedTexts();
            PART_PreviewTextBox.PropertyChanged += PreviewTextBox_PropertyChanged;
            Viewer.TextTool = this;
            Viewer.DrawOcr += Draw;
            _timer.Start();
            Refresh();
        };

        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            _toastTimer.Stop();
            _showingCopiedToast = false;
            _initialized = false;
            _dragging = false;
            _anchorIndex = _focusIndex = -1;
            CanRetry = false;
            PART_PreviewTextBox.PropertyChanged -= PreviewTextBox_PropertyChanged;
            Viewer.DrawOcr -= Draw;
            if (ReferenceEquals(Viewer.TextTool, this))
            {
                Viewer.TextTool = null;
            }
            Viewer.ClearValue(CursorProperty);
            _source = null;
            _words.Clear();
            _allRecognizedText = string.Empty;
            _lineCount = 0;
            Viewer.InvalidateVisual();
        };
    }


    protected override void OnIgLanguageChanged()
    {
        base.OnIgLanguageChanged();
        ApplyLocalizedTexts();
        UpdateStatusVisuals();
    }


    private void PopulateFormatOptions()
    {
        var prev = _formatIndex;
        PART_Format.Items.Clear();
        PART_Format.Items.Add(T("保留换行", "Keep lines"));
        PART_Format.Items.Add(T("合并单行", "Single line"));
        PART_Format.SelectedIndex = Math.Clamp(prev, 0, 1);
    }


    private void ApplyLocalizedTexts()
    {
        PART_Title.Text = Core.Lang[LangId.Menu_MnuOcr];
        PART_BtnRetry.Content = T("重试", "Retry");
        PART_ShortcutHint.Text = T("可在图片上直接划选文字或双击选行 · Esc 关闭", "Drag over text or double-click a line · Esc to close");
        PopulateFormatOptions();

        var mod = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl+";
        ToolTip.SetTip(PART_BtnCopy, $"{T("复制文字", Core.Lang[LangId._Copy])} ({mod}C)");
        ToolTip.SetTip(PART_BtnRescan, T("重新识别当前图片", "Re-recognize text"));
        ToolTip.SetTip(PART_BtnTogglePreview, _previewExpanded
            ? T("收起识别文本预览", "Collapse text preview")
            : T("展开识别文本预览", "Expand text preview"));

        UpdateSelectAllButtonVisual();
        UpdateCopyButtonLabel();
    }


    public void Retry() => Refresh(force: true);


    private async void Refresh(bool force = false)
    {
        if (_busy) return;
        var source = Viewer.OcrSource;
        if (!force && _initialized && source == _source) return;

        _initialized = true;
        _source = source;
        _words = [];
        _allRecognizedText = string.Empty;
        _lineCount = 0;
        _anchorIndex = _focusIndex = -1;
        _dragging = false;
        _showingCopiedToast = false;
        CanRetry = false;
        PART_BtnRetry.IsVisible = false;
        _toastTimer.Stop();

        Viewer.ClearValue(CursorProperty);
        Viewer.InvalidateVisual();

        if (source == null)
        {
            SetBusyState(false);
            ApplyEmptyOrErrorState(Core.Lang[LangId.Ocr_NoImage], isWarning: true);
            return;
        }

        _busy = true;
        SetBusyState(true);
        try
        {
            using var lease = Viewer.AcquireOcrImage(source);
            if (lease == null)
            {
                _source = null;
                return;
            }

            var rawWords = await Task.Run(() => RecognizeTiledAsync(lease.Image, (done, total) =>
            {
                if (total <= 1) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_busy || source != _source) return;
                    SetBadgeStyle("IgIconCyanSoftBrush", "IgIconCyanBrush", T($"分段识别 {done}/{total}", $"Scanning {done}/{total}"));
                });
            }));
            if (!_timer.IsEnabled || source != Viewer.OcrSource || source != _source) return;

            _words = OcrSelection.Characters(rawWords);
            _allRecognizedText = FormatOcrText(OcrSelection.GetText(_words, 0, _words.Count));
            _lineCount = CountLines(_words);

            // 先退出 _busy 状态再刷新 UI，避免 UpdateStatusVisuals() 因 _busy == true 提前返回
            _busy = false;
            PART_BusyProgress.IsVisible = false;
            PART_BtnRescan.IsEnabled = true;

            Viewer.InvalidateVisual();
            UpdateStatusVisuals();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            CanRetry = true;
            PART_BtnRetry.IsVisible = true;
            ApplyEmptyOrErrorState(Core.Lang[LangId.Ocr_Failed], isError: true);
        }
        finally
        {
            _busy = false;
            PART_BusyProgress.IsVisible = false;
            PART_BtnRescan.IsEnabled = true;
        }
    }


    #region Direct Canvas Text Selection (ViewerControl.TextTool)

    internal bool Press(PointerPressedEventArgs e)
    {
        if (_source != Viewer.OcrSource || _words.Count == 0) return false;
        if (!e.GetCurrentPoint(Viewer).Properties.IsLeftButtonPressed) return false;

        var srcPos = Viewer.PointClientToSource(e.GetPosition(Viewer));
        var hit = HitTestWord(srcPos);
        if (hit < 0)
        {
            // 点击空白处时清除已有选区，返回 false 让画布继续响应平移拖拽
            if (HasWordSelection)
            {
                _anchorIndex = _focusIndex = -1;
                UpdateStatusVisuals();
                Viewer.InvalidateVisual();
            }
            return false;
        }

        if (e.ClickCount >= 2)
        {
            // 双击直接选中当前整行文字
            var targetLine = _words[hit].Line;
            var start = hit;
            var end = hit;
            while (start > 0 && _words[start - 1].Line == targetLine) start--;
            while (end < _words.Count - 1 && _words[end + 1].Line == targetLine) end++;
            _anchorIndex = start;
            _focusIndex = end;
            _dragging = false;
        }
        else
        {
            _anchorIndex = _focusIndex = hit;
            _dragging = true;
        }

        UpdateStatusVisuals();
        Viewer.InvalidateVisual();
        return true;
    }


    internal bool Move(PointerEventArgs e)
    {
        if (_source != Viewer.OcrSource || _words.Count == 0) return false;

        var srcPos = Viewer.PointClientToSource(e.GetPosition(Viewer));
        if (!_dragging)
        {
            if (HitTestWord(srcPos) >= 0)
            {
                Viewer.Cursor = TextCursor;
            }
            else
            {
                Viewer.ClearValue(CursorProperty);
            }
            return false;
        }

        var nearest = FindNearestWord(srcPos);
        if (nearest >= 0 && nearest != _focusIndex)
        {
            _focusIndex = nearest;
            UpdateStatusVisuals();
            Viewer.InvalidateVisual();
        }
        return true;
    }


    internal bool Release(PointerReleasedEventArgs e)
    {
        if (!_dragging) return false;
        _dragging = false;
        UpdateStatusVisuals();
        Viewer.InvalidateVisual();
        return true;
    }


    public void SelectAll()
    {
        if (_words.Count == 0) return;
        _anchorIndex = 0;
        _focusIndex = _words.Count - 1;
        _dragging = false;
        UpdateStatusVisuals();
        Viewer.InvalidateVisual();
    }


    private int HitTestWord(Point srcPos)
    {
        // 轻微扩大命中区域便于精准点中细小文字
        var pad = Math.Max(2.0, 4.0 / Math.Max(0.1, Viewer.ZoomFactor));
        for (var i = 0; i < _words.Count; i++)
        {
            if (BoundsOf(_words[i]).Inflate(pad).Contains(srcPos))
            {
                return i;
            }
        }
        return -1;
    }


    private int FindNearestWord(Point srcPos)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _words.Count; i++)
        {
            var r = BoundsOf(_words[i]);
            if (r.Contains(srcPos)) return i;

            var dx = srcPos.X < r.Left ? r.Left - srcPos.X : (srcPos.X > r.Right ? srcPos.X - r.Right : 0);
            var dy = srcPos.Y < r.Top ? r.Top - srcPos.Y : (srcPos.Y > r.Bottom ? srcPos.Y - r.Bottom : 0);
            // 垂直跨行权重略高，避免拖选同行文字时误跳到上下行
            var dist = dx * dx + (dy * dy * 4.0);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }
        return best;
    }


    private bool IsWordSelected(int index)
        => HasWordSelection && index >= SelectionStart && index < SelectionEndExclusive;


    private string GetSelectedWordsText()
    {
        if (!HasWordSelection) return string.Empty;
        return FormatOcrText(OcrSelection.GetText(_words, SelectionStart, SelectionEndExclusive));
    }


    private string FormatOcrText(string raw)
    {
        if (_formatIndex != 1 || string.IsNullOrEmpty(raw)) return raw;

        // 合并为单行：将换行折叠为空格
        var sb = new StringBuilder(raw.Length);
        var prevSpace = false;
        foreach (var ch in raw)
        {
            if (ch is '\r' or '\n')
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = ch == ' ';
            }
        }
        return sb.ToString().Trim();
    }

    #endregion // Direct Canvas Text Selection


    private void SetBusyState(bool busy)
    {
        PART_BusyProgress.IsVisible = busy;
        PART_BtnRescan.IsEnabled = !busy;
        PART_BtnCopy.IsEnabled = false;
        PART_BtnSelectAll.IsEnabled = false;
        PART_Format.IsEnabled = !busy;
        PART_SelectionBadge.IsVisible = false;

        if (busy)
        {
            PART_BtnTogglePreview.IsVisible = false;
            PART_PreviewPanel.IsVisible = false;
            SetBadgeStyle("IgIconCyanSoftBrush", "IgIconCyanBrush", T("正在扫描", "Scanning"));
            PART_HintText.Text = Core.Lang[LangId.Ocr_Busy];
        }
    }


    private void ApplyEmptyOrErrorState(string message, bool isWarning = false, bool isError = false)
    {
        PART_BtnCopy.IsEnabled = false;
        PART_BtnSelectAll.IsEnabled = false;
        PART_Format.IsEnabled = false;
        PART_BtnTogglePreview.IsVisible = false;
        PART_PreviewPanel.IsVisible = false;
        PART_SelectionBadge.IsVisible = false;

        if (isError)
        {
            SetBadgeStyle("IgIconRoseSoftBrush", "IgIconRoseBrush", T("识别失败", "Failed"));
        }
        else if (isWarning)
        {
            SetBadgeStyle("IgIconAmberSoftBrush", "IgIconAmberBrush", T("等待图片", "Waiting"));
        }
        else
        {
            SetBadgeStyle("IgIconAmberSoftBrush", "IgIconAmberBrush", T("无文字", "No text"));
        }

        PART_HintText.Text = message;
    }


    private void UpdateStatusVisuals()
    {
        if (_busy) return;
        if (_source == null)
        {
            ApplyEmptyOrErrorState(Core.Lang[LangId.Ocr_NoImage], isWarning: true);
            return;
        }

        if (_words.Count == 0)
        {
            ApplyEmptyOrErrorState(Core.Lang[LangId.Ocr_Empty]);
            return;
        }

        _allRecognizedText = FormatOcrText(OcrSelection.GetText(_words, 0, _words.Count));
        var selectedText = GetSelectedWordsText();
        var hasSelectedWords = selectedText.Length > 0;

        PART_Format.IsEnabled = true;
        PART_BtnSelectAll.IsEnabled = true;
        PART_BtnCopy.IsEnabled = true;
        PART_BtnTogglePreview.IsVisible = true;
        PART_PreviewPanel.IsVisible = _previewExpanded;

        // 顶部状态胶囊
        if (_showingCopiedToast)
        {
            SetBadgeStyle("IgIconEmeraldSoftBrush", "IgIconEmeraldBrush", T("已复制到剪贴板", "Copied"));
        }
        else
        {
            var totalChars = CountNonWhitespace(_allRecognizedText);
            SetBadgeStyle(
                "IgIconEmeraldSoftBrush",
                "IgIconEmeraldBrush",
                T($"已识别 {_lineCount} 行 · {totalChars} 字", $"{_lineCount} lines · {totalChars} chars"));
        }

        // 选中字数高亮胶囊
        if (hasSelectedWords)
        {
            var selChars = CountNonWhitespace(selectedText);
            PART_SelectionBadge.IsVisible = true;
            PART_SelectionBadgeText.Text = T($"已选中 {selChars} 字", $"{selChars} selected");
        }
        else
        {
            PART_SelectionBadge.IsVisible = false;
        }

        // 副提示语
        PART_HintText.Text = Core.Lang[LangId.Ocr_Hint];

        // 同步下方文本预览框：有画布选中时展示选中文本，否则展示全部识别文本
        if (hasSelectedWords)
        {
            PART_PreviewModePill.Background = ResolveBrush("IgIconBlueSoftBrush", "#2260A5FA");
            PART_PreviewModeText.Foreground = ResolveBrush("IgIconBlueBrush", "#60A5FA");
            PART_PreviewModeText.Text = T("已选内容", "Selected text");
            PART_PreviewMetaText.Text = T($"共 {CountNonWhitespace(selectedText)} 字", $"{CountNonWhitespace(selectedText)} chars");
            PART_PreviewTextBox.Text = selectedText;
        }
        else
        {
            PART_PreviewModePill.Background = ResolveBrush("IgIconCyanSoftBrush", "#2238BDF8");
            PART_PreviewModeText.Foreground = ResolveBrush("IgIconCyanBrush", "#38BDF8");
            PART_PreviewModeText.Text = T("全部识别结果", "Recognized text");
            PART_PreviewMetaText.Text = T($"{_lineCount} 行 · {CountNonWhitespace(_allRecognizedText)} 字", $"{_lineCount} lines · {CountNonWhitespace(_allRecognizedText)} chars");
            PART_PreviewTextBox.Text = _allRecognizedText;
        }

        UpdateSelectAllButtonVisual();
        UpdateCopyButtonLabel();
    }


    private void UpdateSelectAllButtonVisual()
    {
        var mod = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl+";
        PART_TxtSelectAll.Text = HasWordSelection
            ? T("取消选择", "Clear")
            : T("全选", "Select all");
        ToolTip.SetTip(PART_BtnSelectAll, HasWordSelection
            ? T("清除当前文字选区", "Clear text selection")
            : $"{T("选中全部文字", "Select all text")} ({mod}A)");
    }


    private void UpdateCopyButtonLabel()
    {
        var hasSelection = HasWordSelection || !string.IsNullOrEmpty(PART_PreviewTextBox.SelectedText);
        PART_TxtCopy.Text = hasSelection
            ? T("复制选中", Core.Lang[LangId._Copy])
            : T("复制全部", "Copy all");
    }


    private void SetBadgeStyle(string bgKey, string fgKey, string text)
    {
        var bg = ResolveBrush(bgKey, "#2238BDF8");
        var fg = ResolveBrush(fgKey, "#38BDF8");
        PART_StatusBadge.Background = bg;
        PART_StatusDot.Fill = fg;
        PART_StatusBadgeText.Foreground = fg;
        PART_StatusBadgeText.Text = text;
    }


    private IBrush ResolveBrush(string key, string fallbackHex)
    {
        if (this.TryFindResource(key, ActualThemeVariant, out var res) && res is IBrush brush)
        {
            return brush;
        }
        return Brush.Parse(fallbackHex);
    }


    private static int CountLines(List<OcrWord> words)
    {
        if (words.Count == 0) return 0;
        var lines = new HashSet<int>();
        foreach (var w in words) lines.Add(w.Line);
        return lines.Count;
    }


    private static int CountNonWhitespace(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch)) count++;
        }
        return count;
    }


    private const int MAX_TILE_DIM = 3200;
    private const int TILE_OVERLAP = 160;

    /// <summary>
    /// 自适应分段识别：普通尺寸直接整图识别；超长图/超宽图（如网页长截图）按 3200px 切片并带 160px 重叠区
    /// 逐段 1:1 原分辨率识别，再按行中心点归属去重并还原到整图归一化坐标。
    /// </summary>
    private static async Task<List<OcrWord>> RecognizeTiledAsync(SKImage image, Action<int, int>? onProgress)
    {
        var imgW = image.Width;
        var imgH = image.Height;
        if (imgW <= 0 || imgH <= 0) return [];

        if (imgW <= MAX_TILE_DIM && imgH <= MAX_TILE_DIM)
        {
            return await Core.OcrProvider!.RecognizeAsync(EncodeTile(image, 0, 0, imgW, imgH));
        }

        var xs = BuildTileStarts(imgW);
        var ys = BuildTileStarts(imgH);
        var totalTiles = xs.Count * ys.Count;
        var merged = new List<OcrWord>();
        var nextLineId = 0;
        var doneTiles = 0;

        for (var yi = 0; yi < ys.Count; yi++)
        {
            var ty = ys[yi];
            var th = Math.Min(MAX_TILE_DIM, imgH - ty);
            var keepTop = yi == 0 ? 0.0 : ty + TILE_OVERLAP * 0.5;
            var keepBottom = yi == ys.Count - 1 ? imgH : ty + th - TILE_OVERLAP * 0.5;

            for (var xi = 0; xi < xs.Count; xi++)
            {
                var tx = xs[xi];
                var tw = Math.Min(MAX_TILE_DIM, imgW - tx);
                var keepLeft = xi == 0 ? 0.0 : tx + TILE_OVERLAP * 0.5;
                var keepRight = xi == xs.Count - 1 ? imgW : tx + tw - TILE_OVERLAP * 0.5;

                onProgress?.Invoke(doneTiles + 1, totalTiles);
                var png = EncodeTile(image, tx, ty, tw, th);
                var tileWords = await Core.OcrProvider!.RecognizeAsync(png);
                doneTiles++;

                if (tileWords.Count == 0) continue;

                // 按切片内行号分组，根据整行中心点判断是否落入本段有效归属区，避免切缝处文字重复或截断
                var lineGroups = new Dictionary<int, List<OcrWord>>();
                var lineOrder = new List<int>();
                foreach (var w in tileWords)
                {
                    if (!lineGroups.TryGetValue(w.Line, out var list))
                    {
                        list = [];
                        lineGroups[w.Line] = list;
                        lineOrder.Add(w.Line);
                    }
                    list.Add(w);
                }

                foreach (var lineId in lineOrder)
                {
                    var lineWords = lineGroups[lineId];
                    double minX = double.MaxValue, minY = double.MaxValue;
                    double maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var w in lineWords)
                    {
                        var wx = tx + w.Bounds.X * tw;
                        var wy = ty + w.Bounds.Y * th;
                        var wr = wx + w.Bounds.Width * tw;
                        var wb = wy + w.Bounds.Height * th;
                        if (wx < minX) minX = wx;
                        if (wy < minY) minY = wy;
                        if (wr > maxX) maxX = wr;
                        if (wb > maxY) maxY = wb;
                    }

                    var centerX = (minX + maxX) * 0.5;
                    var centerY = (minY + maxY) * 0.5;
                    if (centerY < keepTop || centerY >= keepBottom || centerX < keepLeft || centerX >= keepRight)
                    {
                        continue;
                    }

                    var mappedLine = nextLineId++;
                    foreach (var w in lineWords)
                    {
                        var b = w.Bounds;
                        var fullBounds = new Rect(
                            (tx + b.X * tw) / imgW,
                            (ty + b.Y * th) / imgH,
                            (b.Width * tw) / imgW,
                            (b.Height * th) / imgH);
                        merged.Add(new OcrWord(w.Text, fullBounds, mappedLine, w.SpaceBefore));
                    }
                }
            }
        }

        return merged;
    }


    private static List<int> BuildTileStarts(int totalLength)
    {
        var starts = new List<int> { 0 };
        if (totalLength <= MAX_TILE_DIM) return starts;

        var step = MAX_TILE_DIM - TILE_OVERLAP;
        var pos = step;
        while (pos < totalLength)
        {
            if (pos + MAX_TILE_DIM >= totalLength)
            {
                var last = Math.Max(0, totalLength - MAX_TILE_DIM);
                if (last > starts[^1]) starts.Add(last);
                break;
            }
            starts.Add(pos);
            pos += step;
        }
        return starts;
    }


    private static byte[] EncodeTile(SKImage image, int x, int y, int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(
            Math.Max(1, width),
            Math.Max(1, height),
            SKColorType.Bgra8888,
            SKAlphaType.Opaque));
        surface.Canvas.Clear(SKColors.White);
        var srcRect = SKRect.Create(x, y, width, height);
        var dstRect = SKRect.Create(0, 0, width, height);
        surface.Canvas.DrawImage(image, srcRect, dstRect, new SKSamplingOptions(SKFilterMode.Linear));
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }


    private Rect BoundsOf(OcrWord word)
    {
        var b = word.Bounds;
        var size = Viewer.BitmapSize;
        var rect = new Rect(b.X * size.Width, b.Y * size.Height, b.Width * size.Width, b.Height * size.Height);
        if (Viewer.DisplayRotation == 0) return rect;
        var center = new Vector(size.Width / 2, size.Height / 2);
        var transform = Matrix.CreateTranslation(-center) *
            Matrix.CreateRotation(Viewer.DisplayRotation * Math.PI / 180) * Matrix.CreateTranslation(center);
        return rect.TransformToAABB(transform);
    }


    private void Draw(DrawingContext context)
    {
        if (_source != Viewer.OcrSource || _words.Count == 0 || !HasWordSelection) return;

        // 仅绘制当前已选中的文字，按行合并为连续平滑高亮胶囊；未选中区域保持图片原貌
        var i = SelectionStart;
        var end = Math.Min(SelectionEndExclusive, _words.Count);
        while (i < end)
        {
            var line = _words[i].Line;
            var unionRect = Viewer.RectSourceToClient(BoundsOf(_words[i]));
            var j = i + 1;

            while (j < end && _words[j].Line == line)
            {
                var nextRect = Viewer.RectSourceToClient(BoundsOf(_words[j]));
                var maxGap = Math.Max(unionRect.Height * 1.8, 24.0);
                if (nextRect.Left - unionRect.Right > maxGap) break;

                unionRect = unionRect.Union(nextRect);
                j++;
            }

            if (unionRect.Width > 0 && unionRect.Height > 0)
            {
                var padded = unionRect.Inflate(new Thickness(2, 1.5));
                var radius = Math.Min(4.5, Math.Min(padded.Width, padded.Height) * 0.28);
                context.DrawRectangle(SelectedFill, SelectedBorder, new RoundedRect(padded, radius));
            }

            i = j;
        }
    }


    private void PreviewTextBox_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
        {
            if (!_busy && _words.Count > 0)
            {
                UpdateCopyButtonLabel();
            }
        }
    }


    public async Task CopyAsync(bool all = false)
    {
        if (_source != Viewer.OcrSource || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        string text;
        if (all)
        {
            text = _allRecognizedText;
        }
        else if (HasWordSelection)
        {
            text = GetSelectedWordsText();
        }
        else if (!string.IsNullOrEmpty(PART_PreviewTextBox.SelectedText))
        {
            text = PART_PreviewTextBox.SelectedText;
        }
        else
        {
            // 未框选且未在预览框划选时，直接复制全部识别内容
            text = _allRecognizedText;
        }

        if (text.Length == 0) return;

        try
        {
            await clipboard.SetTextAsync(text);
            ShowCopiedFeedback();
        }
        catch (Exception)
        {
            SetBadgeStyle("IgIconRoseSoftBrush", "IgIconRoseBrush", Core.Lang[LangId.Ocr_CopyFailed]);
            PART_HintText.Text = Core.Lang[LangId.Ocr_CopyFailed];
        }
    }


    private void ShowCopiedFeedback()
    {
        _showingCopiedToast = true;
        _toastTimer.Stop();
        _toastTimer.Start();
        UpdateStatusVisuals();
    }


    #region UI Event Handlers

    private async void CopySelected_Click(object? sender, RoutedEventArgs e)
        => await CopyAsync(all: false);

    private void SelectAll_Click(object? sender, RoutedEventArgs e)
    {
        if (_words.Count == 0) return;

        if (HasWordSelection)
        {
            _anchorIndex = _focusIndex = -1;
            UpdateStatusVisuals();
            Viewer.InvalidateVisual();
        }
        else
        {
            SelectAll();
        }
    }

    private void Rescan_Click(object? sender, RoutedEventArgs e)
        => Refresh(force: true);

    private void Format_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PART_Format.SelectedIndex < 0) return;
        _formatIndex = PART_Format.SelectedIndex;
        if (_words.Count > 0 && !_busy)
        {
            UpdateStatusVisuals();
        }
    }

    private void TogglePreview_Click(object? sender, RoutedEventArgs e)
    {
        _previewExpanded = !_previewExpanded;
        PART_PreviewPanel.IsVisible = _previewExpanded && _words.Count > 0;
        PART_TogglePreviewIcon.RenderTransform = _previewExpanded
            ? null
            : new RotateTransform(180);
        ToolTip.SetTip(PART_BtnTogglePreview, _previewExpanded
            ? T("收起识别文本预览", "Collapse text preview")
            : T("展开识别文本预览", "Expand text preview"));
    }

    #endregion // UI Event Handlers
}
