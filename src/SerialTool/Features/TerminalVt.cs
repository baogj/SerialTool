using System;
using System.Collections.Generic;
using System.Text;

namespace SerialTool.Features;

[Flags]
public enum TermAttr : byte
{
    None = 0,
    Bold = 1,
    Underline = 2,
    Reverse = 4,
    Blink = 8,
    Invisible = 16,
    Faint = 32,
    Italic = 64,
}

/// <summary>终端单元格。Fg/Bg 为 0xAARRGGBB，0 表示使用默认色。</summary>
public struct TermCell
{
    public char Ch;
    public uint Fg, Bg;
    public TermAttr Attr;
}

/// <summary>VT100/VT102（及常用 ANSI/xterm 子集）屏幕缓冲与控制序列解释。不依赖 WPF。</summary>
public sealed class TerminalScreen
{
    public const uint DefaultFgSentinel = 0;
    public const uint DefaultBgSentinel = 0;

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int Cx { get; set; }
    public int Cy { get; set; }
    public bool WrapPending { get; set; }
    public bool AutoWrap { get; set; } = true;
    public bool OriginMode { get; set; }
    public bool CursorVisible { get; set; } = true;
    public bool AppCursorKeys { get; set; }
    public bool AppKeypad { get; set; }
    public bool InsertMode { get; set; }
    public bool ReverseVideo { get; set; }
    public int ScrollTop { get; private set; }
    public int ScrollBottom { get; private set; } // inclusive
    public string Title { get; set; } = "";
    public uint CurFg { get; set; }
    public uint CurBg { get; set; }
    public TermAttr CurAttr { get; set; }
    public bool LineDrawing { get; set; } // G0 special graphics
    public bool G1LineDrawing { get; set; }
    public bool UsingG1 { get; set; } // SI/SO
    public bool Dirty { get; set; }

    private TermCell[] _buf = Array.Empty<TermCell>();
    private TermCell[]? _alt;
    private bool _altActive;
    private int _savedX, _savedY;
    private uint _savedFg, _savedBg;
    private TermAttr _savedAttr;
    private bool _savedWrap;

    public event Action? Bell;
    /// <summary>终端要回发给主机的应答（DA / DSR 等）。</summary>
    public event Action<byte[]>? Reply;

    public TerminalScreen(int cols = 80, int rows = 24) => Resize(cols, rows, false);

    public TermCell this[int y, int x]
    {
        get => (uint)y < (uint)Rows && (uint)x < (uint)Cols ? _buf[y * Cols + x] : default;
        set { if ((uint)y < (uint)Rows && (uint)x < (uint)Cols) { _buf[y * Cols + x] = value; Dirty = true; } }
    }

    public void Resize(int cols, int rows, bool keep = true)
    {
        cols = Math.Clamp(cols, 2, 512);
        rows = Math.Clamp(rows, 2, 256);
        var next = new TermCell[cols * rows];
        if (keep && _buf.Length > 0)
        {
            int copyRows = Math.Min(rows, Rows), copyCols = Math.Min(cols, Cols);
            for (int y = 0; y < copyRows; y++)
                Array.Copy(_buf, y * Cols, next, y * cols, copyCols);
        }
        Cols = cols; Rows = rows; _buf = next;
        ScrollTop = 0; ScrollBottom = rows - 1;
        Cx = Math.Clamp(Cx, 0, cols - 1);
        Cy = Math.Clamp(Cy, 0, rows - 1);
        WrapPending = false;
        Dirty = true;
    }

    public void Reset()
    {
        _alt = null; _altActive = false;
        AutoWrap = true; OriginMode = false; CursorVisible = true;
        AppCursorKeys = false; AppKeypad = false; InsertMode = false; ReverseVideo = false;
        LineDrawing = G1LineDrawing = UsingG1 = false;
        CurFg = CurBg = 0; CurAttr = TermAttr.None; Title = "";
        ScrollTop = 0; ScrollBottom = Rows - 1;
        Cx = Cy = 0; WrapPending = false;
        ClearRect(0, 0, Cols, Rows);
        Dirty = true;
    }

    public void RingBell() => Bell?.Invoke();
    public void SendReply(string ascii) => Reply?.Invoke(Encoding.ASCII.GetBytes(ascii));

    public void SaveCursor()
    {
        _savedX = Cx; _savedY = Cy; _savedFg = CurFg; _savedBg = CurBg; _savedAttr = CurAttr; _savedWrap = WrapPending;
    }

    public void RestoreCursor()
    {
        Cx = Math.Clamp(_savedX, 0, Cols - 1);
        Cy = Math.Clamp(_savedY, 0, Rows - 1);
        CurFg = _savedFg; CurBg = _savedBg; CurAttr = _savedAttr; WrapPending = _savedWrap;
        Dirty = true;
    }

    public void SetScrollRegion(int top, int bottom)
    {
        if (top < 0) top = 0;
        if (bottom <= 0 || bottom >= Rows) bottom = Rows - 1;
        if (bottom <= top) return;
        ScrollTop = top; ScrollBottom = bottom;
        GoHome();
    }

    public int OriginRow => OriginMode ? ScrollTop : 0;

    public void GoHome()
    {
        Cx = 0; Cy = OriginRow; WrapPending = false; Dirty = true;
    }

    public void MoveTo(int row1, int col1) // 1-based CUP
    {
        int r = Math.Max(1, row1) - 1;
        int c = Math.Max(1, col1) - 1;
        if (OriginMode)
        {
            r += ScrollTop;
            Cy = Math.Clamp(r, ScrollTop, ScrollBottom);
        }
        else Cy = Math.Clamp(r, 0, Rows - 1);
        Cx = Math.Clamp(c, 0, Cols - 1);
        WrapPending = false;
        Dirty = true;
    }

    public void MoveRel(int dRow, int dCol)
    {
        if (WrapPending && dCol != 0) WrapPending = false;
        int y0 = OriginMode ? ScrollTop : 0;
        int y1 = OriginMode ? ScrollBottom : Rows - 1;
        Cy = Math.Clamp(Cy + dRow, y0, y1);
        Cx = Math.Clamp(Cx + dCol, 0, Cols - 1);
        WrapPending = false;
        Dirty = true;
    }

    public void CarriageReturn() { Cx = 0; WrapPending = false; Dirty = true; }

    public void LineFeed()
    {
        WrapPending = false;
        if (Cy == ScrollBottom) ScrollUp(1);
        else if (Cy < Rows - 1) Cy++;
        Dirty = true;
    }

    public void ReverseIndex()
    {
        WrapPending = false;
        if (Cy == ScrollTop) ScrollDown(1);
        else if (Cy > 0) Cy--;
        Dirty = true;
    }

    public void Tab()
    {
        if (WrapPending) { WrapPending = false; if (AutoWrap) { CarriageReturn(); LineFeed(); } }
        int n = 8 - (Cx % 8);
        Cx = Math.Min(Cols - 1, Cx + n);
        Dirty = true;
    }

    public void Backspace()
    {
        if (WrapPending) { WrapPending = false; return; }
        if (Cx > 0) Cx--;
        Dirty = true;
    }

    public void PutChar(char ch)
    {
        if (UsingG1 ? G1LineDrawing : LineDrawing) ch = MapLineDrawing(ch);
        if (WrapPending && AutoWrap) { CarriageReturn(); LineFeed(); }
        if (InsertMode) InsertChars(1);
        this[Cy, Cx] = new TermCell { Ch = ch, Fg = CurFg, Bg = CurBg, Attr = CurAttr };
        if (Cx >= Cols - 1) WrapPending = AutoWrap;
        else Cx++;
        Dirty = true;
    }

    public static char MapLineDrawing(char ch) => ch switch
    {
        'j' => '┘', 'k' => '┐', 'l' => '┌', 'm' => '└', 'n' => '┼',
        'q' => '─', 't' => '├', 'u' => '┤', 'v' => '┴', 'w' => '┬', 'x' => '│',
        '`' => '◆', 'a' => '▒', 'f' => '°', 'g' => '±', 'o' => '⎺', 'p' => '⎻',
        'r' => '⎼', 's' => '⎽', '~' => '·',
        _ => ch,
    };

    public void EraseInDisplay(int n)
    {
        switch (n)
        {
            case 0: EraseToEndOfLine(); ClearRect(0, Cy + 1, Cols, Rows - Cy - 1); break;
            case 1: ClearRect(0, 0, Cols, Cy); EraseFromStartOfLine(); break;
            default: ClearRect(0, 0, Cols, Rows); if (n == 3) { /* drop scrollback: none */ } break;
        }
    }

    public void EraseInLine(int n)
    {
        switch (n)
        {
            case 0: EraseToEndOfLine(); break;
            case 1: EraseFromStartOfLine(); break;
            default: ClearRect(0, Cy, Cols, 1); break;
        }
    }

    public void EraseToEndOfLine() => ClearRect(Cx, Cy, Cols - Cx, 1);
    public void EraseFromStartOfLine() => ClearRect(0, Cy, Cx + 1, 1);
    public void EraseChars(int n) => ClearRect(Cx, Cy, Math.Min(n, Cols - Cx), 1);

    public void ClearRect(int x, int y, int w, int h)
    {
        var blank = Blank();
        for (int r = 0; r < h; r++)
        {
            int yy = y + r;
            if ((uint)yy >= (uint)Rows) continue;
            for (int c = 0; c < w; c++)
            {
                int xx = x + c;
                if ((uint)xx < (uint)Cols) _buf[yy * Cols + xx] = blank;
            }
        }
        Dirty = true;
    }

    public TermCell Blank() => new() { Ch = ' ', Fg = CurFg, Bg = CurBg, Attr = CurAttr };

    public void ScrollUp(int n)
    {
        n = Math.Max(1, n);
        int h = ScrollBottom - ScrollTop + 1;
        if (n >= h) { ClearRect(0, ScrollTop, Cols, h); return; }
        Array.Copy(_buf, (ScrollTop + n) * Cols, _buf, ScrollTop * Cols, (h - n) * Cols);
        ClearRect(0, ScrollBottom - n + 1, Cols, n);
    }

    public void ScrollDown(int n)
    {
        n = Math.Max(1, n);
        int h = ScrollBottom - ScrollTop + 1;
        if (n >= h) { ClearRect(0, ScrollTop, Cols, h); return; }
        Array.Copy(_buf, ScrollTop * Cols, _buf, (ScrollTop + n) * Cols, (h - n) * Cols);
        ClearRect(0, ScrollTop, Cols, n);
    }

    public void InsertLines(int n)
    {
        n = Math.Max(1, n);
        int oldTop = ScrollTop;
        ScrollTop = Cy;
        if (ScrollTop <= ScrollBottom) ScrollDown(n);
        ScrollTop = oldTop;
    }

    public void DeleteLines(int n)
    {
        n = Math.Max(1, n);
        int oldTop = ScrollTop;
        ScrollTop = Cy;
        if (ScrollTop <= ScrollBottom) ScrollUp(n);
        ScrollTop = oldTop;
    }

    public void InsertChars(int n)
    {
        n = Math.Clamp(n, 1, Cols - Cx);
        int row = Cy * Cols;
        Array.Copy(_buf, row + Cx, _buf, row + Cx + n, Cols - Cx - n);
        ClearRect(Cx, Cy, n, 1);
    }

    public void DeleteChars(int n)
    {
        n = Math.Clamp(n, 1, Cols - Cx);
        int row = Cy * Cols;
        Array.Copy(_buf, row + Cx + n, _buf, row + Cx, Cols - Cx - n);
        ClearRect(Cols - n, Cy, n, 1);
    }

    public void UseAltScreen(bool on)
    {
        if (on == _altActive) return;
        if (on)
        {
            _alt = (TermCell[])_buf.Clone();
            ClearRect(0, 0, Cols, Rows);
            Cx = Cy = 0; WrapPending = false;
            _altActive = true;
        }
        else
        {
            if (_alt != null && _alt.Length == _buf.Length) _buf = _alt;
            _alt = null; _altActive = false;
        }
        Dirty = true;
    }

    /// <summary>整屏文本（测试 / 复制），行尾空格去掉，行以 \\n 分隔。</summary>
    public string GetText()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < Rows; y++)
        {
            int end = Cols;
            while (end > 0 && (this[y, end - 1].Ch == ' ' || this[y, end - 1].Ch == 0)) end--;
            for (int x = 0; x < end; x++) sb.Append(this[y, x].Ch == 0 ? ' ' : this[y, x].Ch);
            if (y < Rows - 1) sb.Append('\n');
        }
        return sb.ToString();
    }
}

/// <summary>把字节流（按指定编码）解析为对 <see cref="TerminalScreen"/> 的操作。</summary>
public sealed class VtParser
{
    private enum St { Ground, Esc, Csi, Osc, OscEsc, Charset, Dcs, DcsEsc }

    private readonly TerminalScreen _s;
    private St _st = St.Ground;
    private readonly List<int> _ps = new();
    private int _p;
    private bool _inNum, _priv;
    private readonly StringBuilder _osc = new();
    private char _csDest;
    private Decoder _dec;
    private Encoding _enc;
    private readonly char[] _chars = new char[8];

    public VtParser(TerminalScreen screen, Encoding? encoding = null)
    {
        _s = screen;
        _enc = encoding ?? new UTF8Encoding(false);
        _dec = _enc.GetDecoder();
    }

    public Encoding Encoding
    {
        get => _enc;
        set { _enc = value ?? new UTF8Encoding(false); _dec = _enc.GetDecoder(); }
    }

    public void Reset()
    {
        _st = St.Ground; _ps.Clear(); _p = 0; _inNum = _priv = false; _osc.Clear();
        _dec = _enc.GetDecoder();
        _s.Reset();
    }

    public void Feed(byte[] data) => Feed(data, 0, data.Length);

    public void Feed(byte[] data, int offset, int count)
    {
        int end = offset + count;
        for (int i = offset; i < end; i++)
        {
            byte b = data[i];
            // C1 8-bit controls
            if (b == 0x9B) { EnterCsi(); continue; }
            if (b == 0x9D) { _st = St.Osc; _osc.Clear(); continue; }

            switch (_st)
            {
                case St.Ground:
                    if (b == 0x1B) { _st = St.Esc; break; }
                    if (b < 0x20) { C0(b); break; }
                    if (b == 0x7F) { _s.Backspace(); break; } // DEL often acts as BS in consoles
                    // decode one or more chars starting at this byte
                    i = DecodeAndPut(data, i, end) - 1;
                    break;
                case St.Esc:
                    Esc(b);
                    break;
                case St.Csi:
                    Csi(b);
                    break;
                case St.Osc:
                    if (b == 0x07) { FinishOsc(); _st = St.Ground; }
                    else if (b == 0x1B) _st = St.OscEsc;
                    else if (b == 0x9C) { FinishOsc(); _st = St.Ground; }
                    else _osc.Append((char)b);
                    break;
                case St.OscEsc:
                    if (b == '\\') { FinishOsc(); _st = St.Ground; }
                    else { _osc.Append('\x1b').Append((char)b); _st = St.Osc; }
                    break;
                case St.Charset:
                    if (_csDest == '(') _s.LineDrawing = b == '0';
                    else if (_csDest == ')') _s.G1LineDrawing = b == '0';
                    _st = St.Ground;
                    break;
                case St.Dcs:
                    if (b == 0x1B) _st = St.DcsEsc;
                    else if (b == 0x9C || b == 0x07) _st = St.Ground;
                    break;
                case St.DcsEsc:
                    _st = b == '\\' ? St.Ground : St.Dcs;
                    break;
            }
        }
    }

    private int DecodeAndPut(byte[] data, int i, int end)
    {
        // 逐字节送入 Decoder，避免把同一字节喂两次；不完整的多字节序列留在 decoder 状态里。
        int cu = _dec.GetChars(data, i, 1, _chars, 0, flush: false);
        for (int k = 0; k < cu; k++) _s.PutChar(_chars[k]);
        return i + 1;
    }

    private void C0(byte b)
    {
        switch (b)
        {
            case 0x07: _s.RingBell(); break;
            case 0x08: _s.Backspace(); break;
            case 0x09: _s.Tab(); break;
            case 0x0A:
            case 0x0B:
            case 0x0C: _s.LineFeed(); break;
            case 0x0D: _s.CarriageReturn(); break;
            case 0x0E: _s.UsingG1 = true; break;
            case 0x0F: _s.UsingG1 = false; break;
        }
    }

    private void Esc(byte b)
    {
        switch (b)
        {
            case (byte)'[': EnterCsi(); return;
            case (byte)']': _st = St.Osc; _osc.Clear(); return;
            case (byte)'P': _st = St.Dcs; return;
            case (byte)'(':
            case (byte)')': _csDest = (char)b; _st = St.Charset; return;
            case (byte)'7': _s.SaveCursor(); break;
            case (byte)'8': _s.RestoreCursor(); break;
            case (byte)'c': _s.Reset(); _dec = _enc.GetDecoder(); break;
            case (byte)'D': _s.LineFeed(); break;
            case (byte)'E': _s.CarriageReturn(); _s.LineFeed(); break;
            case (byte)'M': _s.ReverseIndex(); break;
            case (byte)'=': _s.AppKeypad = true; break;
            case (byte)'>': _s.AppKeypad = false; break;
            case 0x1B: return; // double ESC stays in ESC
        }
        _st = St.Ground;
    }

    private void EnterCsi()
    {
        _st = St.Csi; _ps.Clear(); _p = 0; _inNum = false; _priv = false;
    }

    private void Csi(byte b)
    {
        if (b >= '0' && b <= '9') { _inNum = true; _p = checkedSafe(_p * 10 + (b - '0')); return; }
        if (b == ';') { _ps.Add(_inNum ? _p : 0); _p = 0; _inNum = false; return; }
        if (b == '?' || b == '>') { _priv = true; return; }
        if (b < 0x40)
        {
            // intermediate bytes: ignore except we just skip
            if (b >= 0x20 && b < 0x30) return;
            return;
        }
        if (_inNum || _ps.Count > 0 || _p != 0) _ps.Add(_inNum ? _p : _p);
        ExecCsi((char)b);
        _st = St.Ground;
    }

    private static int checkedSafe(int v) => v > 9999 ? 9999 : v;

    private int P(int i, int def = 0) => i < _ps.Count && _ps[i] != 0 ? _ps[i] : (_ps.Count > i && _ps[i] == 0 ? def : def);
    private int Pn(int i, int def = 1)
    {
        if (i >= _ps.Count) return def;
        return _ps[i] == 0 ? def : _ps[i];
    }

    private void ExecCsi(char cmd)
    {
        if (_priv) { ExecPriv(cmd); return; }
        switch (cmd)
        {
            case 'A': _s.MoveRel(-Pn(0), 0); break;
            case 'B': _s.MoveRel(Pn(0), 0); break;
            case 'C': _s.MoveRel(0, Pn(0)); break;
            case 'D': _s.MoveRel(0, -Pn(0)); break;
            case 'E': _s.MoveRel(Pn(0), 0); _s.Cx = 0; _s.WrapPending = false; break;
            case 'F': _s.MoveRel(-Pn(0), 0); _s.Cx = 0; _s.WrapPending = false; break;
            case 'G':
            case '`': _s.Cx = Math.Clamp(Pn(0) - 1, 0, _s.Cols - 1); _s.WrapPending = false; _s.Dirty = true; break;
            case 'd':
            {
                int r = Pn(0) - 1;
                if (_s.OriginMode) r += _s.ScrollTop;
                _s.Cy = Math.Clamp(r, _s.OriginMode ? _s.ScrollTop : 0, _s.OriginMode ? _s.ScrollBottom : _s.Rows - 1);
                _s.WrapPending = false; _s.Dirty = true;
                break;
            }
            case 'H':
            case 'f': _s.MoveTo(Pn(0), Pn(1, 1)); break;
            case 'J': _s.EraseInDisplay(P(0, 0)); break;
            case 'K': _s.EraseInLine(P(0, 0)); break;
            case 'L': _s.InsertLines(Pn(0)); break;
            case 'M': _s.DeleteLines(Pn(0)); break;
            case 'P': _s.DeleteChars(Pn(0)); break;
            case '@': _s.InsertChars(Pn(0)); break;
            case 'X': _s.EraseChars(Pn(0)); break;
            case 'S': _s.ScrollUp(Pn(0)); break;
            case 'T': _s.ScrollDown(Pn(0)); break;
            case 'r':
                if (_ps.Count == 0) _s.SetScrollRegion(0, _s.Rows - 1);
                else _s.SetScrollRegion(Pn(0) - 1, P(1, _s.Rows) - 1);
                break;
            case 'm': Sgr(); break;
            case 's': _s.SaveCursor(); break;
            case 'u': _s.RestoreCursor(); break;
            case 'n':
                if (P(0, 0) == 5) _s.SendReply("\x1b[0n");
                else if (P(0, 0) == 6) _s.SendReply($"\x1b[{_s.Cy - (_s.OriginMode ? _s.ScrollTop : 0) + 1};{_s.Cx + 1}R");
                break;
            case 'c': _s.SendReply("\x1b[?1;2c"); break; // VT100 with AVO
            case 'h': if (P(0, 0) == 4) _s.InsertMode = true; break;
            case 'l': if (P(0, 0) == 4) _s.InsertMode = false; break;
        }
    }

    private void ExecPriv(char cmd)
    {
        bool set = cmd == 'h';
        if (cmd != 'h' && cmd != 'l') return;
        foreach (var raw in (_ps.Count == 0 ? new[] { 0 } : (IEnumerable<int>)_ps))
        {
            switch (raw)
            {
                case 1: _s.AppCursorKeys = set; break;
                case 6: _s.OriginMode = set; if (set) _s.GoHome(); break;
                case 7: _s.AutoWrap = set; break;
                case 25: _s.CursorVisible = set; _s.Dirty = true; break;
                case 1047:
                case 1049:
                    if (set) { if (raw == 1049) _s.SaveCursor(); _s.UseAltScreen(true); }
                    else { _s.UseAltScreen(false); if (raw == 1049) _s.RestoreCursor(); }
                    break;
                case 47: _s.UseAltScreen(set); break;
            }
        }
    }

    private void Sgr()
    {
        if (_ps.Count == 0) { ResetAttr(); return; }
        for (int i = 0; i < _ps.Count; i++)
        {
            int p = _ps[i];
            switch (p)
            {
                case 0: ResetAttr(); break;
                case 1: _s.CurAttr |= TermAttr.Bold; break;
                case 2: _s.CurAttr |= TermAttr.Faint; break;
                case 3: _s.CurAttr |= TermAttr.Italic; break;
                case 4: _s.CurAttr |= TermAttr.Underline; break;
                case 5: case 6: _s.CurAttr |= TermAttr.Blink; break;
                case 7: _s.CurAttr |= TermAttr.Reverse; break;
                case 8: _s.CurAttr |= TermAttr.Invisible; break;
                case 22: _s.CurAttr &= ~(TermAttr.Bold | TermAttr.Faint); break;
                case 23: _s.CurAttr &= ~TermAttr.Italic; break;
                case 24: _s.CurAttr &= ~TermAttr.Underline; break;
                case 25: _s.CurAttr &= ~TermAttr.Blink; break;
                case 27: _s.CurAttr &= ~TermAttr.Reverse; break;
                case 28: _s.CurAttr &= ~TermAttr.Invisible; break;
                case 39: _s.CurFg = 0; break;
                case 49: _s.CurBg = 0; break;
                case 38:
                case 48:
                    i += ParseExtColor(p == 38, i);
                    break;
                default:
                    if (p >= 30 && p <= 37) _s.CurFg = AnsiPalette(p - 30, false);
                    else if (p >= 40 && p <= 47) _s.CurBg = AnsiPalette(p - 40, false);
                    else if (p >= 90 && p <= 97) _s.CurFg = AnsiPalette(p - 90, true);
                    else if (p >= 100 && p <= 107) _s.CurBg = AnsiPalette(p - 100, true);
                    break;
            }
        }
    }

    private int ParseExtColor(bool fg, int i)
    {
        if (i + 1 >= _ps.Count) return 0;
        int mode = _ps[i + 1];
        if (mode == 5 && i + 2 < _ps.Count)
        {
            uint c = IndexedColor(_ps[i + 2]);
            if (fg) _s.CurFg = c; else _s.CurBg = c;
            return 2;
        }
        if (mode == 2 && i + 4 < _ps.Count)
        {
            uint c = 0xFF000000u | ((uint)_ps[i + 2] << 16) | ((uint)_ps[i + 3] << 8) | (uint)_ps[i + 4];
            if (fg) _s.CurFg = c; else _s.CurBg = c;
            return 4;
        }
        return 1;
    }

    private void ResetAttr() { _s.CurAttr = TermAttr.None; _s.CurFg = 0; _s.CurBg = 0; }

    public static uint AnsiPalette(int idx, bool bright)
    {
        // standard VGA-ish
        uint[] dim = { 0xFF000000, 0xFFBB0000, 0xFF00BB00, 0xFFBBBB00, 0xFF0000BB, 0xFFBB00BB, 0xFF00BBBB, 0xFFBBBBBB };
        uint[] lite = { 0xFF555555, 0xFFFF5555, 0xFF55FF55, 0xFFFFFF55, 0xFF5555FF, 0xFFFF55FF, 0xFF55FFFF, 0xFFFFFFFF };
        idx = Math.Clamp(idx, 0, 7);
        return bright ? lite[idx] : dim[idx];
    }

    public static uint IndexedColor(int n)
    {
        n = Math.Clamp(n, 0, 255);
        if (n < 8) return AnsiPalette(n, false);
        if (n < 16) return AnsiPalette(n - 8, true);
        if (n < 232)
        {
            n -= 16;
            int r = n / 36, g = (n / 6) % 6, b = n % 6;
            static uint L(int v) => v == 0 ? 0u : (uint)(55 + v * 40);
            return 0xFF000000u | (L(r) << 16) | (L(g) << 8) | L(b);
        }
        uint g6 = (uint)(8 + (n - 232) * 10);
        return 0xFF000000u | (g6 << 16) | (g6 << 8) | g6;
    }

    private void FinishOsc()
    {
        string t = _osc.ToString();
        _osc.Clear();
        int semi = t.IndexOf(';');
        if (semi < 0) return;
        string code = t.Substring(0, semi);
        string val = t.Substring(semi + 1);
        if (code is "0" or "2" or "1") _s.Title = val;
    }
}

/// <summary>把按键翻译成要发到主机的 ANSI 序列（不依赖 WPF 键值，使用通用名字）。</summary>
public static class VtKeyMap
{
    /// <summary>
    /// 翻译特殊键。name 为 Enter/Backspace/Tab/Escape/Up/Down/Left/Right/Home/End/Insert/Delete/PageUp/PageDown/F1..F12。
    /// ctrl/alt/shift 为修饰键。返回 null 表示应由输入法/字符通道处理。
    /// </summary>
    public static byte[]? Special(string name, bool ctrl, bool alt, bool shift, bool appCursor, bool appKeypad)
    {
        string? s = name switch
        {
            "Enter" => "\r",
            "Tab" => shift ? "\x1b[Z" : "\t",
            "Escape" => "\x1b",
            "Backspace" => ctrl ? "\x08" : "\x7f",
            "Up" => appCursor ? "\x1bOA" : "\x1b[A",
            "Down" => appCursor ? "\x1bOB" : "\x1b[B",
            "Right" => appCursor ? "\x1bOC" : "\x1b[C",
            "Left" => appCursor ? "\x1bOD" : "\x1b[D",
            "Home" => appCursor ? "\x1bOH" : "\x1b[H",
            "End" => appCursor ? "\x1bOF" : "\x1b[F",
            "Insert" => "\x1b[2~",
            "Delete" => "\x1b[3~",
            "PageUp" => "\x1b[5~",
            "PageDown" => "\x1b[6~",
            "F1" => "\x1bOP",
            "F2" => "\x1bOQ",
            "F3" => "\x1bOR",
            "F4" => "\x1bOS",
            "F5" => "\x1b[15~",
            "F6" => "\x1b[17~",
            "F7" => "\x1b[18~",
            "F8" => "\x1b[19~",
            "F9" => "\x1b[20~",
            "F10" => "\x1b[21~",
            "F11" => "\x1b[23~",
            "F12" => "\x1b[24~",
            _ => null,
        };
        if (s == null) return null;
        return Encoding.ASCII.GetBytes(s);
    }

    /// <summary>Ctrl+字母 → 0x01..0x1A；Ctrl+[ ] 等常见控制符。</summary>
    public static byte[]? CtrlChar(char ch)
    {
        if (ch >= 'a' && ch <= 'z') return new[] { (byte)(ch - 'a' + 1) };
        if (ch >= 'A' && ch <= 'Z') return new[] { (byte)(ch - 'A' + 1) };
        return ch switch
        {
            '@' => new byte[] { 0x00 },
            '[' => new byte[] { 0x1B },
            '\\' => new byte[] { 0x1C },
            ']' => new byte[] { 0x1D },
            '^' or '6' => new byte[] { 0x1E },
            '_' or '-' or '/' => new byte[] { 0x1F },
            '?' => new byte[] { 0x7F },
            _ => null,
        };
    }
}
