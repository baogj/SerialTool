using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SerialTool.Features;

namespace SerialTool;

/// <summary>VT/ANSI 终端视图：解释 TerminalScreen 并发送按键序列。纯 WPF，无额外 NuGet。</summary>
public sealed class TerminalView : FrameworkElement
{
    public const double DefaultFontSize = 13;
    public static readonly Color DefaultFg = Color.FromRgb(0xCC, 0xCC, 0xCC);
    public static readonly Color DefaultBg = Color.FromRgb(0x0C, 0x0C, 0x0C);

    public TerminalScreen Screen { get; }
    public VtParser Parser { get; }
    public bool LocalEcho { get; set; }
    public Encoding Encoding
    {
        get => Parser.Encoding;
        set => Parser.Encoding = value;
    }

    /// <summary>向连接发送原始按键/应答字节。</summary>
    public Action<byte[]>? SendBytes { get; set; }

    private readonly Typeface _typeface;
    private double _cellW = 8, _cellH = 16, _baseline = 13;
    private readonly DispatcherTimer _caret;
    private bool _caretOn = true;

    public TerminalView()
    {
        Screen = new TerminalScreen(80, 24);
        Parser = new VtParser(Screen);
        Screen.Reply += b => SendBytes?.Invoke(b);
        Focusable = true;
        SnapsToDevicePixels = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        _typeface = new Typeface(new FontFamily("Consolas, Cascadia Mono, Courier New, monospace"),
            FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        MeasureFont();
        SizeChanged += (_, _) => FitToSize();
        _caret = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _caret.Tick += (_, _) => { _caretOn = !_caretOn; if (Screen.CursorVisible) InvalidateVisual(); };
        Loaded += (_, _) => _caret.Start();
        Unloaded += (_, _) => _caret.Stop();
        ToolTip = "终端视图：方向键/功能键按 ANSI 序列发送。Ctrl+C 发送 ETX；复制请用右键或 Ctrl+Shift+C。";
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制屏幕文本" };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(Screen.GetText()); } catch { /* ignore */ }
        };
        menu.Items.Add(copy);
        ContextMenu = menu;
    }

    public void Feed(byte[] data)
    {
        if (data == null || data.Length == 0) return;
        Parser.Feed(data);
        if (Screen.Dirty) { Screen.Dirty = false; InvalidateVisual(); }
    }

    public void Reset()
    {
        Parser.Reset();
        InvalidateVisual();
    }

    public void SetEncoding(Encoding enc) => Encoding = enc;

    private void MeasureFont()
    {
        var ft = new FormattedText("M", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            _typeface, DefaultFontSize, Brushes.White, 1.0);
        _cellW = Math.Max(6, ft.WidthIncludingTrailingWhitespace);
        _cellH = Math.Max(12, Math.Ceiling(ft.Height + 1));
        _baseline = ft.Baseline;
    }

    private void FitToSize()
    {
        if (ActualWidth < 20 || ActualHeight < 20) return;
        int cols = Math.Max(40, (int)(ActualWidth / _cellW));
        int rows = Math.Max(10, (int)(ActualHeight / _cellH));
        if (cols != Screen.Cols || rows != Screen.Rows)
        {
            Screen.Resize(cols, rows, true);
            InvalidateVisual();
        }
    }

    protected override void OnGotFocus(RoutedEventArgs e)
    {
        base.OnGotFocus(e);
        _caretOn = true;
        InvalidateVisual();
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (string.IsNullOrEmpty(e.Text) || e.Text == "\r" || e.Text == "\n") return;
        if (e.Text.Length == 1 && char.IsControl(e.Text[0]) && e.Text[0] != '\t') return;
        var bytes = Encoding.GetBytes(e.Text);
        Transmit(bytes);
        e.Handled = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && shift && e.Key == Key.C)
        {
            try { Clipboard.SetText(Screen.GetText()); } catch { /* ignore */ }
            e.Handled = true;
            return;
        }

        string? name = e.Key switch
        {
            Key.Enter or Key.Return => "Enter",
            Key.Tab => "Tab",
            Key.Escape => "Escape",
            Key.Back => "Backspace",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Home => "Home",
            Key.End => "End",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.F1 => "F1", Key.F2 => "F2", Key.F3 => "F3", Key.F4 => "F4",
            Key.F5 => "F5", Key.F6 => "F6", Key.F7 => "F7", Key.F8 => "F8",
            Key.F9 => "F9", Key.F10 => "F10", Key.F11 => "F11", Key.F12 => "F12",
            _ => null,
        };
        if (name != null)
        {
            var seq = VtKeyMap.Special(name, ctrl, alt, shift, Screen.AppCursorKeys, Screen.AppKeypad);
            if (seq != null) { Transmit(seq); e.Handled = true; }
            return;
        }

        if (ctrl && !alt)
        {
            var key = e.Key;
            if (key >= Key.A && key <= Key.Z)
            {
                var seq = VtKeyMap.CtrlChar((char)('A' + (key - Key.A)));
                if (seq != null) { Transmit(seq); e.Handled = true; }
            }
        }
    }

    private void Transmit(byte[] data)
    {
        if (data == null || data.Length == 0) return;
        if (LocalEcho) Feed(data);
        SendBytes?.Invoke(data);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(new SolidColorBrush(DefaultBg), null, new Rect(RenderSize));
        var defFg = DefaultFg;
        var defBg = DefaultBg;
        int rows = Screen.Rows, cols = Screen.Cols;
        for (int y = 0; y < rows; y++)
        {
            int x = 0;
            while (x < cols)
            {
                var cell = Screen[y, x];
                uint fg = cell.Fg, bg = cell.Bg;
                var attr = cell.Attr;
                if ((attr & TermAttr.Reverse) != 0 || Screen.ReverseVideo)
                    (fg, bg) = (bg, fg);
                int x2 = x + 1;
                while (x2 < cols)
                {
                    var n = Screen[y, x2];
                    var na = n.Attr;
                    uint nfg = n.Fg, nbg = n.Bg;
                    if ((na & TermAttr.Reverse) != 0 || Screen.ReverseVideo)
                        (nfg, nbg) = (nbg, nfg);
                    if (nfg != fg || nbg != bg || na != attr) break;
                    x2++;
                }
                var bgc = ToColor(bg, defBg);
                if (bgc != defBg || (attr & TermAttr.Reverse) != 0)
                    dc.DrawRectangle(new SolidColorBrush(bgc), null,
                        new Rect(x * _cellW, y * _cellH, (x2 - x) * _cellW, _cellH));
                var sb = new StringBuilder(x2 - x);
                for (int i = x; i < x2; i++)
                {
                    char ch = Screen[y, i].Ch;
                    if (ch == 0 || ch == ' ' || (attr & TermAttr.Invisible) != 0) sb.Append(' ');
                    else sb.Append(ch);
                }
                string text = sb.ToString().TrimEnd();
                if (text.Length > 0)
                {
                    var brush = new SolidColorBrush(ToColor(fg, defFg));
                    var weight = (attr & TermAttr.Bold) != 0 ? FontWeights.Bold : FontWeights.Normal;
                    var tf = weight == FontWeights.Bold
                        ? new Typeface(_typeface.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal)
                        : _typeface;
                    var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        tf, DefaultFontSize, brush, 1.0);
                    dc.DrawText(ft, new Point(x * _cellW, y * _cellH + (_cellH - ft.Height) / 2));
                    if ((attr & TermAttr.Underline) != 0)
                    {
                        double uy = y * _cellH + _baseline + 1;
                        dc.DrawLine(new Pen(brush, 1), new Point(x * _cellW, uy), new Point((x + text.Length) * _cellW, uy));
                    }
                }
                x = x2;
            }
        }
        if (Screen.CursorVisible && (_caretOn || !IsFocused))
        {
            double cx = Screen.Cx * _cellW, cy = Screen.Cy * _cellH;
            var caret = new SolidColorBrush(Color.FromArgb(IsFocused && _caretOn ? (byte)200 : (byte)80, 0xCC, 0xCC, 0xCC));
            dc.DrawRectangle(caret, null, new Rect(cx, cy, Math.Max(2, _cellW * 0.7), _cellH));
        }
    }

    private static Color ToColor(uint c, Color fallback)
    {
        if (c == 0) return fallback;
        byte a = (byte)((c >> 24) & 0xFF);
        if (a == 0) a = 255;
        return Color.FromArgb(a, (byte)((c >> 16) & 0xFF), (byte)((c >> 8) & 0xFF), (byte)(c & 0xFF));
    }
}
