using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SerialTool.Features;

namespace SerialTool;

/// <summary>经典 HEX+ASCII 分栏视图，支持双向选择映射与复制。</summary>
public sealed class HexDumpView : UserControl
{
    public const int CapBytes = 64 * 1024;
    private readonly TextBox _box;
    private readonly List<byte> _buf = new();
    private long _baseOffset;
    private bool _updating;

    public HexDumpView()
    {
        var root = new DockPanel();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 4, 8, 4) };
        DockPanel.SetDock(bar, Dock.Top);
        var copyHex = new Button { Content = "复制为 HEX", Style = TryStyle("PanelButton"), Margin = new Thickness(0, 0, 6, 0) };
        copyHex.Click += (_, _) => Copy(hex: true);
        var copyTxt = new Button { Content = "复制为文本", Style = TryStyle("PanelButton"), Margin = new Thickness(0, 0, 6, 0) };
        copyTxt.Click += (_, _) => Copy(hex: false);
        var hint = new TextBlock
        {
            Text = "偏移 | 十六进制 | ASCII（与调试区 HEX 显示开关无关）",
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7,
            Margin = new Thickness(8, 0, 0, 0),
        };
        bar.Children.Add(copyHex);
        bar.Children.Add(copyTxt);
        bar.Children.Add(hint);
        _box = new TextBox
        {
            IsReadOnly = true,
            IsReadOnlyCaretVisible = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas, Courier New, monospace"),
            FontSize = 13,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4, 8, 4),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsUndoEnabled = false,
            UndoLimit = 0,
        };
        _box.SetResourceReference(Control.BackgroundProperty, "RxBgBrush");
        _box.SetResourceReference(Control.ForegroundProperty, "RxFgBrush");
        _box.PreviewKeyDown += Box_PreviewKeyDown;
        root.Children.Add(bar);
        root.Children.Add(_box);
        Content = root;
    }

    private Style? TryStyle(string key) => TryFindResource(key) as Style;

    public IReadOnlyList<byte> Buffer => _buf;

    public void Clear()
    {
        _buf.Clear();
        _baseOffset = 0;
        _box.Text = "";
    }

    /// <summary>向可见窗口追加数据（超出上限时按 16 字节对齐丢弃旧数据）。</summary>
    public void Append(byte[] data)
    {
        if (data == null || data.Length == 0) return;
        int dropped = HexDump.AppendCapped(_buf, data, CapBytes);
        if (dropped > 0) _baseOffset += dropped;
        Refresh();
    }

    public void Refresh()
    {
        _updating = true;
        int caret = _box.CaretIndex;
        double voff = 0;
        try { voff = _box.VerticalOffset; } catch { /* ignore */ }
        _box.Text = HexDump.Format(_buf.ToArray(), 0, _buf.Count, _baseOffset);
        try
        {
            _box.CaretIndex = Math.Min(caret, _box.Text.Length);
            _box.ScrollToVerticalOffset(voff);
        }
        catch { /* ignore */ }
        _updating = false;
    }

    private void Box_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            Copy(hex: (Keyboard.Modifiers & ModifierKeys.Shift) == 0);
            e.Handled = true;
        }
    }

    private void Copy(bool hex)
    {
        var (start, len) = CurrentSelection();
        if (len <= 0)
        {
            start = 0; len = _buf.Count;
        }
        if (len <= 0) return;
        string text = hex ? HexDump.CopyHex(_buf.ToArray(), start, len) : HexDump.CopyAscii(_buf.ToArray(), start, len);
        try { Clipboard.SetText(text); } catch { /* ignore */ }
    }

    private (int start, int length) CurrentSelection()
    {
        int a = _box.SelectionStart;
        int b = a + Math.Max(0, _box.SelectionLength);
        if (b <= a) return (0, 0);
        LineCol(a, out int l1, out int c1);
        LineCol(Math.Max(a, b - 1), out int l2, out int c2);
        return HexDump.SelectionToBytes(l1, c1, l2, c2, _buf.Count);
    }

    private void LineCol(int index, out int line, out int col)
    {
        string t = _box.Text ?? "";
        index = Math.Clamp(index, 0, t.Length);
        line = 0; int start = 0;
        for (int i = 0; i < index; i++)
        {
            if (t[i] == '\n') { line++; start = i + 1; }
        }
        col = index - start;
        if (col > 0 && start < index && t[index - 1] == '\r') col--;
    }
}
